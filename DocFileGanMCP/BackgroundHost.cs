using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using DocFileKuu.Integration;
using DocFileKuuMCP.Ai;
using DocFileKuuMCP.Configuration;
using DocFileKuuMCP.Platform;
using DocFileKuuMCP.Services;

namespace DocFileKuuMCP;

internal sealed class BackgroundHost : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly RuntimeOptions options;
    private readonly Action shutdown;
    private readonly string instance = Guid.NewGuid().ToString("N");
    private readonly DocFileKuuLauncher launcher;
    private readonly SemaphoreSlim clients = new(16, 16);
    private readonly HashSet<Task> connections = new();
    private readonly IPlatformServices platform = new WindowsPlatformServices();
    private readonly AppSettingsStore settings;
    private readonly IAiProvider aiProvider;
    private readonly VaultManager vaultManager;

    private bool stopping;
    private int guiPid;

    public BackgroundHost(RuntimeOptions options, Action shutdown)
    {
        this.options = options;
        this.shutdown = shutdown;
        launcher = new DocFileKuuLauncher(options);
        settings = new AppSettingsStore(platform, options);
        aiProvider = new GeminiAiProvider(settings);
        vaultManager = new VaultManager(platform, settings, aiProvider, NotifyStagingPopupAsync);
    }

    public VaultManager Vault => vaultManager;

    private async Task NotifyStagingPopupAsync(CancellationToken ct)
    {
        if (stopping) return;
        if (string.Equals(Environment.GetEnvironmentVariable("DOCFILEKUU_SUPPRESS_AUTO_POPUP"), "1", StringComparison.Ordinal))
            return;
        var reply = await launcher.OpenAsync(ct, newWindow: false, focusStaging: true);
        guiPid = reply.ProcessId;
    }

    public HostReply Status(bool success = true, string code = "OK", string? message = null, string? payloadJson = null) =>
        new(success, code, message ?? UiText.Get("HostReady"), Environment.ProcessId,
            IsGuiAlive() ? guiPid : 0, instance, stopping ? "Stopping" : "Ready", Environment.ProcessPath!,
            options.ResourcePath, UiText.Digest, AutoStartEnabled, PayloadJson: payloadJson);

    private bool IsGuiAlive()
    {
        if (guiPid == 0) return false;
        try { using var process = Process.GetProcessById(guiPid); return !process.HasExited; }
        catch (ArgumentException) { return false; }
    }

    private const string AutoStartValueName = "DocFileKuu";
    private const string LegacyAutoStartValueName = "DocFileGAN";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public bool AutoStartEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
            var current = key?.GetValue(AutoStartValueName) as string;
            if (!string.IsNullOrEmpty(current))
                return current.Contains(options.HostPath, StringComparison.OrdinalIgnoreCase);
            return key?.GetValue(LegacyAutoStartValueName) is string;
        }
    }

    private string AutoStartCommand
    {
        get
        {
            // Derive sibling GUI and RESX defaults when possible so HKCU Run stays well within the 260-char limit!
            var derived = RuntimeOptions.Parse(["--background"], host: true);
            var parts = new List<string> { options.HostPath, "--background" };
            if (!string.Equals(derived.AppPath, options.AppPath, StringComparison.OrdinalIgnoreCase))
            {
                parts.Add("--app-path");
                parts.Add(options.AppPath);
            }
            if (!string.Equals(derived.ResourcePath, options.ResourcePath, StringComparison.OrdinalIgnoreCase))
            {
                parts.Add("--ui-resource-path");
                parts.Add(options.ResourcePath);
            }
            return string.Join(" ", parts.Select(Quote));
        }
    }

    private static string Quote(string value)
    {
        if (value.Contains('"')) throw new ArgumentException("INVALID_PATH");
        return "\"" + value + "\"";
    }

    public void SetAutoStart(bool enable)
    {
        var command = AutoStartCommand;
        if (command.Length > 260) throw new InvalidOperationException(UiText.Get("AutoStartTooLong"));
        using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath);
        if (enable)
        {
            key.SetValue(AutoStartValueName, command);
            key.DeleteValue(LegacyAutoStartValueName, false);
        }
        else
        {
            key.DeleteValue(AutoStartValueName, false);
            key.DeleteValue(LegacyAutoStartValueName, false);
        }
    }

    public async Task<HostReply> OpenAsync(CancellationToken token, bool newWindow = false, bool focusStaging = false)
    {
        if (stopping) return Status(false, "STOPPING", UiText.Get("HostStopped"));
        var reply = await launcher.OpenAsync(token, newWindow, focusStaging);
        guiPid = reply.ProcessId;
        return Status(true, "OK", reply.Message);
    }

    public void Stop()
    {
        stopping = true;
        vaultManager.Dispose();
        shutdown();
    }

    private HostReply RegisterGui(int pid)
    {
        using var process = Process.GetProcessById(pid);
        if (!string.Equals(process.MainModule?.FileName, options.AppPath, StringComparison.OrdinalIgnoreCase))
            return Status(false, "INVALID_GUI", UiText.Get("ProtocolError"));
        guiPid = pid;
        return Status();
    }

    public async Task RunAsync(CancellationToken token)
    {
        vaultManager.Start(token);
        try
        {
            while (!token.IsCancellationRequested)
            {
                await clients.WaitAsync(token);
                NamedPipeServerStream? pipe = null;
                try
                {
                    pipe = new NamedPipeServerStream(HostProtocol.PipeFor(options.ScopeKey), PipeDirection.InOut, 16,
                        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await pipe.WaitForConnectionAsync(token);
                    var task = HandleAsync(pipe, token);
                    lock (connections) connections.Add(task);
                    _ = task.ContinueWith(t => { lock (connections) connections.Remove(t); clients.Release(); },
                        CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    pipe = null;
                }
                finally { if (pipe != null) { pipe.Dispose(); clients.Release(); } }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        Task[] remaining; lock (connections) remaining = connections.ToArray();
        await Task.WhenAll(remaining);
    }

    private async Task HandleAsync(NamedPipeServerStream pipe, CancellationToken token)
    {
        using (pipe)
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(85));
            try
            {
                using var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, true) { AutoFlush = true };
                HostRequest? request = null;
                HostReply reply;
                try
                {
                    request = JsonSerializer.Deserialize<HostRequest>(await HostProtocol.ReadLineAsync(reader, deadline.Token), JsonOpts);
                    if (request == null || string.IsNullOrWhiteSpace(request.RequestId)) throw new JsonException();
                    reply = request.ProtocolVersion != 1
                        ? Status(false, "VERSION", UiText.Get("ProtocolError"))
                        : await DispatchOperationAsync(request, deadline.Token);
                }
                catch (AiOperationException aiEx)
                {
                    reply = Status(false, aiEx.Code, aiEx.Message);
                }
                catch (TimeoutException)
                {
                    reply = Status(false, "GUI_TIMEOUT", UiText.Get("RequestFailed"));
                }
                catch (Exception e) when (e is JsonException or InvalidDataException or FileNotFoundException or DirectoryNotFoundException or InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception or IOException)
                {
                    var code = e is FileNotFoundException ? "EXE_MISSING" :
                        e is InvalidOperationException && !string.IsNullOrWhiteSpace(e.Message) && e.Message.All(c => char.IsUpper(c) || c == '_') ? e.Message :
                        "INVALID_REQUEST";
                    reply = Status(false, code, e is InvalidOperationException ? e.Message : UiText.Get("RequestFailed"));
                }
                reply = reply with { RequestId = request?.RequestId ?? "" };
                await writer.WriteLineAsync(JsonSerializer.Serialize(reply).AsMemory(), deadline.Token);
                if (request?.ProtocolVersion == 1 && request.Operation == "StopHost") Stop();
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine("HOST_CONNECTION: " + e.GetType().Name);
            }
        }
    }

    private async Task<HostReply> DispatchOperationAsync(HostRequest request, CancellationToken ct)
    {
        switch (request.Operation)
        {
            case "GetStatus":
                return Status(payloadJson: JsonSerializer.Serialize(vaultManager.GetSnapshot(AutoStartEnabled)));
            case "GetSnapshot":
                return Status(payloadJson: JsonSerializer.Serialize(vaultManager.GetSnapshot(AutoStartEnabled)));
            case "RegisterGui":
                return RegisterGui(request.GuiPid);
            case "OpenGui":
                return await OpenAsync(ct);
            case "OpenStagingGui":
                return await OpenAsync(ct, focusStaging: true);
            case "NewGuiWindow":
                return await OpenAsync(ct, newWindow: true);
            case "StopHost":
                return Status(true, "STOPPING", UiText.Get("HostStopped"));
            case "OpenVaultFolder":
                vaultManager.OpenVaultFolder();
                return Status(true, "OK", UiText.Get("VaultFolderOpened"), JsonSerializer.Serialize(settings.ToDto(AutoStartEnabled)));
            case "OpenStagingFolder":
                vaultManager.OpenStagingFolder();
                return Status(true, "OK", UiText.Get("StagingFolderOpened"), JsonSerializer.Serialize(settings.ToDto(AutoStartEnabled)));
            case "UpdateSettings":
            {
                var input = DeserializePayload<UpdateSettingsInput>(request.PayloadJson);
                vaultManager.ApplySettingsUpdate(input, SetAutoStart);
                return Status(true, "OK", UiText.Get("SettingsSaved"), JsonSerializer.Serialize(settings.ToDto(AutoStartEnabled)));
            }
            case "ListStaging":
            {
                await vaultManager.ScanStagingNowAsync(ct);
                var items = vaultManager.Database.ListStagingItems();
                return Status(true, "OK", payloadJson: JsonSerializer.Serialize(items));
            }
            case "UpdateStagingDraft":
            {
                var input = DeserializePayload<UpdateStagingDraftInput>(request.PayloadJson);
                var updated = vaultManager.Database.UpdateStagingDraft(input)
                    ?? throw new InvalidOperationException("STAGING_NOT_FOUND");
                return Status(true, "OK", payloadJson: JsonSerializer.Serialize(updated));
            }
            case "RetryStagingAnalysis":
            {
                var ids = string.IsNullOrWhiteSpace(request.PayloadJson)
                    ? null
                    : JsonSerializer.Deserialize<List<string>>(request.PayloadJson, JsonOpts);
                var count = await vaultManager.RetryStagingAnalysisAsync(ids, ct);
                return Status(true, "OK", payloadJson: JsonSerializer.Serialize(new { AnalyzedCount = count, Items = vaultManager.Database.ListStagingItems() }));
            }
            case "CommitStaging":
            {
                var input = string.IsNullOrWhiteSpace(request.PayloadJson)
                    ? new CommitStagingInput()
                    : DeserializePayload<CommitStagingInput>(request.PayloadJson);
                var res = await vaultManager.CommitStagingAsync(input, ct);
                return Status(true, "OK", payloadJson: JsonSerializer.Serialize(res));
            }
            case "SearchDocuments":
            {
                var input = string.IsNullOrWhiteSpace(request.PayloadJson)
                    ? new SearchQueryInput()
                    : DeserializePayload<SearchQueryInput>(request.PayloadJson);
                var res = await vaultManager.SearchAsync(input, ct);
                return Status(true, "OK", payloadJson: JsonSerializer.Serialize(res));
            }
            case "GetDocumentDetail":
            {
                var docId = DeserializePayload<string>(request.PayloadJson);
                var detail = vaultManager.Database.GetDocumentDetailById(docId)
                    ?? throw new InvalidOperationException("DOCUMENT_NOT_FOUND");
                return Status(true, "OK", payloadJson: JsonSerializer.Serialize(detail));
            }
            case "OpenForEdit":
            {
                var input = DeserializePayload<OpenForEditInput>(request.PayloadJson);
                var res = vaultManager.OpenDocumentForEdit(input);
                return Status(true, "OK", payloadJson: JsonSerializer.Serialize(res));
            }
            case "RestoreOrPreviewVersion":
            {
                var input = DeserializePayload<RestoreVersionInput>(request.PayloadJson);
                var card = vaultManager.RestoreOrPreviewVersion(input);
                return Status(true, "OK", payloadJson: JsonSerializer.Serialize(card));
            }
            case "UpdateDocumentMetadata":
            {
                var input = DeserializePayload<UpdateDocumentMetadataInput>(request.PayloadJson);
                var card = vaultManager.Database.UpdateDocumentMetadataByHuman(input)
                    ?? throw new InvalidOperationException("DOCUMENT_NOT_FOUND");
                return Status(true, "OK", payloadJson: JsonSerializer.Serialize(card));
            }
            case "ManageAttachment":
            {
                var input = DeserializePayload<ManageAttachmentInput>(request.PayloadJson);
                await vaultManager.ManageAttachmentAsync(input, ct);
                return Status(true, "OK");
            }
            case "ManageGroup":
            {
                var input = DeserializePayload<ManageGroupInput>(request.PayloadJson);
                vaultManager.Database.ManageDocumentGroup(input);
                return Status(true, "OK");
            }
            default:
                return Status(false, "UNKNOWN_OPERATION", UiText.Get("ProtocolError"));
        }
    }

    private static T DeserializePayload<T>(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
            throw new JsonException("Missing payload.");
        return JsonSerializer.Deserialize<T>(payloadJson, JsonOpts)
            ?? throw new JsonException("Invalid payload.");
    }

    public void Dispose()
    {
        vaultManager.Dispose();
        clients.Dispose();
    }
}

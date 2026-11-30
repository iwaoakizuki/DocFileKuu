using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Diagnostics;
using Microsoft.Win32;
using DocFileKuu.Integration;

namespace DocFileKuuMCP;

internal sealed class BackgroundHost(RuntimeOptions options, Action shutdown)
{
    private readonly string instance = Guid.NewGuid().ToString("N");
    private readonly DocFileKuuLauncher launcher = new(options);
    private readonly SemaphoreSlim clients = new(8, 8);
    private readonly HashSet<Task> connections = new();
    private bool stopping;
    private int guiPid;
    public HostReply Status(bool success = true, string code = "OK", string? message = null) =>
        new(success, code, message ?? UiText.Get("HostReady"), Environment.ProcessId,
            IsGuiAlive() ? guiPid : 0, instance, stopping ? "Stopping" : "Ready", Environment.ProcessPath!,
            options.ResourcePath, UiText.Digest, AutoStartEnabled);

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
                return string.Equals(current, AutoStartCommand, StringComparison.Ordinal);
            return key?.GetValue(LegacyAutoStartValueName) is string;
        }
    }
    private string AutoStartCommand => string.Join(" ", new[] { options.HostPath, "--background",
        "--app-path", options.AppPath, "--ui-resource-path", options.ResourcePath }.Select(Quote));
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

    public async Task<HostReply> OpenAsync(CancellationToken token, bool newWindow = false)
    {
        if (stopping) return Status(false, "STOPPING", UiText.Get("HostStopped"));
        var reply = await launcher.OpenAsync(token, newWindow);
        guiPid = reply.ProcessId;
        return Status(true, "OK", reply.Message);
    }

    public void Stop() { stopping = true; shutdown(); }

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
        try
        {
            while (!token.IsCancellationRequested)
            {
                await clients.WaitAsync(token);
                NamedPipeServerStream? pipe = null;
                try
                {
                    pipe = new NamedPipeServerStream(HostProtocol.Pipe, PipeDirection.InOut, 8,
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
            deadline.CancelAfter(TimeSpan.FromSeconds(22));
            try
            {
                using var reader = new StreamReader(pipe, Encoding.UTF8, false, 1024, true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, true) { AutoFlush = true };
                HostRequest? request = null;
                HostReply reply;
                try
                {
                    request = JsonSerializer.Deserialize<HostRequest>(await HostProtocol.ReadLineAsync(reader, deadline.Token));
                    if (request == null || string.IsNullOrWhiteSpace(request.RequestId)) throw new JsonException();
                    reply = request.ProtocolVersion != 1 ? Status(false, "VERSION", UiText.Get("ProtocolError")) :
                        request.Operation switch {
                            "GetStatus" => Status(),
                            "RegisterGui" => RegisterGui(request.GuiPid),
                            "OpenGui" => await OpenAsync(deadline.Token),
                            "NewGuiWindow" => await OpenAsync(deadline.Token, newWindow: true),
                            "StopHost" => Status(true, "STOPPING", UiText.Get("HostStopped")),
                            _ => Status(false, "UNKNOWN_OPERATION", UiText.Get("ProtocolError"))
                        };
                }
                catch (TimeoutException)
                { reply = Status(false, "GUI_TIMEOUT", UiText.Get("RequestFailed")); }
                catch (Exception e) when (e is JsonException or InvalidDataException or FileNotFoundException or InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception)
                { reply = Status(false, e is FileNotFoundException ? "EXE_MISSING" : "INVALID_REQUEST", UiText.Get("RequestFailed")); }
                reply = reply with { RequestId = request?.RequestId ?? "" };
                await writer.WriteLineAsync(JsonSerializer.Serialize(reply).AsMemory(), deadline.Token);
                if (request?.ProtocolVersion == 1 && request.Operation == "StopHost") Stop();
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or UnauthorizedAccessException)
            { Console.Error.WriteLine("HOST_CONNECTION: " + e.GetType().Name); }
        }
    }
}


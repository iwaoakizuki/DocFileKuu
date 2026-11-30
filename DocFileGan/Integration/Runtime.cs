using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace DocFileKuu.Integration;

internal sealed record RuntimeOptions(string AppPath, string HostPath, string ResourcePath)
{
    public static RuntimeOptions Parse(string[] args, bool host)
    {
        var values = new Dictionary<string, string>();
        var modes = 0;
        foreach (var mode in args.Where(x => x is "--background" or "--stdio")) modes++;
        if (modes > 1) throw new ArgumentException("INVALID_MODE");
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] is "--background" or "--stdio") continue;
            if (args[i] is not ("--app-path" or "--host-path" or "--ui-resource-path") ||
                i + 1 >= args.Length || args[i + 1].StartsWith("--"))
                throw new ArgumentException("INVALID_ARGUMENT");
            if (!values.TryAdd(args[i], args[++i])) throw new ArgumentException("DUPLICATE_ARGUMENT");
        }
        var app = values.GetValueOrDefault("--app-path") ?? (host ? FindSibling("DocFileKuu") : Environment.ProcessPath!);
        var server = values.GetValueOrDefault("--host-path") ?? (host ? Environment.ProcessPath! : FindSibling("DocFileKuuMCP"));
        var resource = values.GetValueOrDefault("--ui-resource-path") ?? Path.Combine(Path.GetDirectoryName(app)!, "DocFileKuu.UI.resx");
        if (new[] { app, server, resource }.Any(p => !Path.IsPathFullyQualified(p)))
            throw new ArgumentException("ABSOLUTE_PATH_REQUIRED");
        return new(Path.GetFullPath(app), Path.GetFullPath(server), Path.GetFullPath(resource));
    }

    private static string FindSibling(string project)
    {
        var installed = Path.Combine(AppContext.BaseDirectory, project + ".exe");
        if (File.Exists(installed)) return installed;
        // Only the known two-project build layout; never search the machine.
        var framework = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar));
        var configuration = framework.Parent!;
        var root = configuration.Parent?.Parent?.Parent;
        return Path.GetFullPath(Path.Combine(root?.FullName ?? AppContext.BaseDirectory,
            project, "bin", configuration.Name, framework.Name, project + ".exe"));
    }

    public ProcessStartInfo StartInfo(string executable, params string[] extra)
    {
        if (!File.Exists(executable)) throw new FileNotFoundException(UiText.Get("ExecutableMissing"), executable);
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(executable)! };
        foreach (var arg in extra) info.ArgumentList.Add(arg);
        info.ArgumentList.Add("--app-path"); info.ArgumentList.Add(AppPath);
        info.ArgumentList.Add("--host-path"); info.ArgumentList.Add(HostPath);
        info.ArgumentList.Add("--ui-resource-path"); info.ArgumentList.Add(ResourcePath);
        return info;
    }
}

internal static class HostProtocol
{
    private static readonly string Key = Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(WindowsIdentity.GetCurrent().User!.Value)))[..24];
    public static string Pipe => $"DocFileKuu.Host.v1.{Process.GetCurrentProcess().SessionId}.{Key}";
    public static string Mutex => $"Local\\DocFileKuu.Host.{Key}";
    public const int Version = 1;
    public const int MaxMessage = 65536;

    public static async Task<string> ReadLineAsync(StreamReader reader, CancellationToken token)
    {
        var result = new StringBuilder();
        var buffer = new char[1];
        while (await reader.ReadAsync(buffer.AsMemory(), token) != 0)
        {
            if (buffer[0] == '\n') return result.ToString().TrimEnd('\r');
            if (result.Length >= MaxMessage) throw new InvalidDataException("MESSAGE_TOO_LARGE");
            result.Append(buffer[0]);
        }
        throw new EndOfStreamException();
    }
}

internal sealed record HostRequest(int ProtocolVersion, string RequestId, string Operation, int GuiPid = 0);
internal sealed record HostReply(bool Success, string Code, string Message, int HostPid, int GuiPid,
    string InstanceId, string State, string ExecutablePath, string ResourcePath, string ResourceDigest,
    bool AutoStart, int ProtocolVersion = 1, string Role = "background", string ImplementationVersion = "0.1.0",
    string RequestId = "");

internal sealed class HostClient(RuntimeOptions options)
{
    public async Task<HostReply> CallAsync(string operation, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(operation is "OpenGui" or "NewGuiWindow" ? 20 : 3));
        using var pipe = new NamedPipeClientStream(".", HostProtocol.Pipe, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(deadline.Token);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, true) { AutoFlush = true };
        using var reader = new StreamReader(pipe, Encoding.UTF8, false, 1024, true);
        var request = new HostRequest(HostProtocol.Version, Guid.NewGuid().ToString("N"), operation,
            operation == "RegisterGui" ? Environment.ProcessId : 0);
        await writer.WriteLineAsync(JsonSerializer.Serialize(request).AsMemory(), deadline.Token);
        HostReply reply;
        try { reply = JsonSerializer.Deserialize<HostReply>(await HostProtocol.ReadLineAsync(reader, deadline.Token))
            ?? throw new InvalidDataException("EMPTY_REPLY"); }
        catch (JsonException ex) { throw new InvalidDataException("INVALID_REPLY", ex); }
        if (reply.ProtocolVersion != HostProtocol.Version || reply.Role != "background" || reply.RequestId != request.RequestId)
            throw new InvalidDataException("INCOMPATIBLE_HOST");
        return reply;
    }

    public async Task EnsureStartedAsync(CancellationToken token)
    {
        try { await CallAsync("GetStatus", token); return; }
        catch (InvalidDataException) { throw; }
        catch (IOException) { }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        using var process = Process.Start(options.StartInfo(options.HostPath, "--background"));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        while (true)
        {
            deadline.Token.ThrowIfCancellationRequested();
            try { await CallAsync("GetStatus", deadline.Token); return; }
            catch (InvalidDataException) { throw; }
            catch (IOException) { }
            catch (OperationCanceledException) when (!deadline.IsCancellationRequested) { }
            await Task.Delay(100, deadline.Token);
        }
    }
}


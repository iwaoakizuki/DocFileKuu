using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using DocFileKuu.Integration;

namespace DocFileKuuMCP;

internal sealed class DocFileKuuLauncher(RuntimeOptions options)
{
    private readonly SemaphoreSlim launchGate = new(1, 1);

    public async Task<OpenReply> OpenAsync(CancellationToken cancellationToken, bool newWindow = false)
    {
        await launchGate.WaitAsync(cancellationToken);
        try
        {
            var request = newWindow ? LaunchProtocol.NewWindowRequest : LaunchProtocol.OpenRequest;
            var existing = await TrySendAsync(request, 350, cancellationToken);
            if (existing is not null) return existing;
            if (!Path.IsPathFullyQualified(options.AppPath) || !File.Exists(options.AppPath))
                throw new FileNotFoundException(UiText.Get("ExecutableMissing"), options.AppPath);
            using var process = Process.Start(options.StartInfo(options.AppPath));
            using var startupTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            startupTimeout.CancelAfter(TimeSpan.FromSeconds(15));
            try
            {
                while (true)
                {
                    var reply = await TrySendAsync(LaunchProtocol.OpenRequest, 500, startupTimeout.Token);
                    if (reply is not null)
                    {
                        // Normal startup opens the first window. A competing direct launch
                        // may have won the GUI mutex, in which case it must handle the new request.
                        if (!newWindow || reply.ProcessId == process?.Id) return reply;
                        var created = await TrySendAsync(request, 500, startupTimeout.Token);
                        if (created is not null) return created;
                    }
                    await Task.Delay(100, startupTimeout.Token);
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException(UiText.Get("StartupTimeout"));
            }
        }
        finally { launchGate.Release(); }
    }

    private static async Task<OpenReply?> TrySendAsync(string request, int connectTimeoutMs,
        CancellationToken cancellationToken)
    {
        using var pipe = new NamedPipeClientStream(".", LaunchProtocol.PipeName,
            PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(connectTimeoutMs, cancellationToken);
        }
        catch (TimeoutException) { return null; }

        // Once sent, a request may already have opened a window even if its reply is lost.
        // Retry connection attempts only, never replay a submitted request.
        using var responseDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        responseDeadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, true) { AutoFlush = true };
            using var reader = new StreamReader(pipe, Encoding.UTF8, false, 1024, true);
            await writer.WriteLineAsync(request.AsMemory(), responseDeadline.Token);
            var line = await HostProtocol.ReadLineAsync(reader, responseDeadline.Token);
            var reply = JsonSerializer.Deserialize<OpenReply>(line);
            if (reply is null || !reply.Success)
                throw new InvalidOperationException(reply?.Message ?? UiText.Get("ProtocolError"));
            return reply;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException();
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException(UiText.Get("RequestFailed"), ex);
        }
    }
}

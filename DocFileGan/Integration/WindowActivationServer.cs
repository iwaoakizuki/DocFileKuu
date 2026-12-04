using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace DocFileKuu.Integration;

internal sealed class WindowActivationServer(string scopeKey = "")
{
    public async Task RunAsync(Func<string, CancellationToken, Task<bool>> showWindow, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                using var pipe = new NamedPipeServerStream(LaunchProtocol.PipeNameFor(scopeKey),
                    PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                using var reader = new StreamReader(pipe, Encoding.UTF8, false, 1024, true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, true) { AutoFlush = true };
                var request = await HostProtocol.ReadLineAsync(reader, timeout.Token).ConfigureAwait(false);
                var valid = request is LaunchProtocol.OpenRequest or LaunchProtocol.NewWindowRequest or LaunchProtocol.OpenStagingRequest;
                var shown = valid && await showWindow(request, timeout.Token).ConfigureAwait(false);
                var reply = new OpenReply(shown, Environment.ProcessId,
                    UiText.Get(!valid ? "ProtocolError" : shown ? "Opened" : "RequestFailed"));
                await writer.WriteLineAsync(JsonSerializer.Serialize(reply).AsMemory(), timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (InvalidDataException) { }
        }
    }
}

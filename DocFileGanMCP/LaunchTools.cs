using System.ComponentModel;
using ModelContextProtocol.Server;
using DocFileKuu.Integration;
namespace DocFileKuuMCP;
[McpServerToolType]
internal sealed class LaunchTools(HostClient client)
{
    [McpServerTool(Name = "open_docfilegan")]
    [Description("Open or reactivate the DocFileKuu window. Document ingestion is not implemented.")]
    public Task<string> Open(CancellationToken cancellationToken) => ShowAsync("OpenGui", cancellationToken);

    [McpServerTool(Name = "new_docfilegan_window")]
    [Description("Open one new DocFileKuu window in the existing GUI process, or start the GUI with its first window.")]
    public Task<string> NewWindow(CancellationToken cancellationToken) =>
        ShowAsync("NewGuiWindow", cancellationToken);

    private async Task<string> ShowAsync(string operation, CancellationToken cancellationToken)
    {
        await client.EnsureStartedAsync(cancellationToken);
        var reply = await client.CallAsync(operation, cancellationToken);
        if (!reply.Success) throw new InvalidOperationException(reply.Code + ": " + reply.Message);
        return $"{reply.Message} (processId: {reply.GuiPid})";
    }
}

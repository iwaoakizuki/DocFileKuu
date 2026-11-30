using System.Windows;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using DocFileKuu.Integration;
using Forms = System.Windows.Forms;
namespace DocFileKuuMCP;
public partial class App : Application
{
    private Mutex? mutex;
    private readonly CancellationTokenSource stopping = new();
    private Forms.NotifyIcon? tray;
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            var options = RuntimeOptions.Parse(e.Args, true);
            UiText.Load(options.ResourcePath);
            if (e.Args.Contains("--background")) { StartBackground(options); return; }
            Console.InputEncoding = new UTF8Encoding(false);
            Console.OutputEncoding = new UTF8Encoding(false);
            await Task.Run(async () => {
                var builder = Host.CreateApplicationBuilder(Array.Empty<string>());
                builder.Logging.ClearProviders();
                builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
                builder.Services.AddSingleton(new HostClient(options));
                builder.Services.AddMcpServer().WithStdioServerTransport().WithTools<LaunchTools>();
                using var host = builder.Build();
                await host.RunAsync(stopping.Token);
            });
            Shutdown(0);
        }
        catch (Exception ex) { Console.Error.WriteLine("START_FAILED: " + ex); Shutdown(1); }
    }
    private void StartBackground(RuntimeOptions options)
    {
        mutex = new Mutex(true, HostProtocol.Mutex, out var first);
        if (!first) { mutex.Dispose(); mutex = null; Shutdown(); return; }
        var host = new BackgroundHost(options, () => Dispatcher.BeginInvoke(() => Shutdown()));
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add(UiText.Get("Open"), null, async (_, _) => await OpenAsync(host));
        menu.Items.Add(UiText.Get("Status"), null, (_, _) =>
            MessageBox.Show(System.Text.Json.JsonSerializer.Serialize(host.Status(), new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), UiText.Get("AppTitle")));
        var auto = new Forms.ToolStripMenuItem(UiText.Get("AutoStart")) { Checked = host.AutoStartEnabled };
        auto.Click += (_, _) => {
            try { host.SetAutoStart(!host.AutoStartEnabled); auto.Checked = host.AutoStartEnabled; }
            catch (Exception ex) { MessageBox.Show(UiText.Get("RequestFailed") + "\n" + ex.Message, UiText.Get("AppTitle")); }
        };
        menu.Opening += (_, _) => auto.Checked = host.AutoStartEnabled;
        menu.Items.Add(auto);
        menu.Items.Add(UiText.Get("StopHost"), null, (_, _) => host.Stop());
        tray = new Forms.NotifyIcon { Text = "DocFileKuu", Icon = System.Drawing.SystemIcons.Application, ContextMenuStrip = menu, Visible = true };
        tray.DoubleClick += async (_, _) => await OpenAsync(host);
        var task = Task.Run(() => host.RunAsync(stopping.Token));
        _ = task.ContinueWith(t => { Console.Error.WriteLine(t.Exception); Dispatcher.BeginInvoke(() => Shutdown(1)); },
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }
    private static async Task OpenAsync(BackgroundHost host)
    {
        try { await host.OpenAsync(CancellationToken.None); }
        catch (Exception ex) { MessageBox.Show(UiText.Get("RequestFailed") + "\n" + ex.Message, UiText.Get("AppTitle")); }
    }
    protected override void OnExit(ExitEventArgs e)
    {
        stopping.Cancel(); tray?.Dispose(); mutex?.ReleaseMutex(); mutex?.Dispose(); base.OnExit(e);
    }
}

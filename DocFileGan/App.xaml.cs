using System.Windows;
using DocFileKuu.Integration;
namespace DocFileKuu;
public partial class App : Application
{
    private Mutex? mutex;
    private readonly CancellationTokenSource stopping = new();
    internal static RuntimeOptions Options { get; private set; } = null!;
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var token = stopping.Token;
        try
        {
            Options = RuntimeOptions.Parse(e.Args, false); UiText.Load(Options.ResourcePath);
            mutex = new Mutex(true, LaunchProtocol.MutexName, out var first);
            if (!first)
            {
                mutex.Dispose(); mutex = null;
                var client = new HostClient(Options);
                await client.EnsureStartedAsync(token);
                await client.CallAsync("OpenGui", token);
                Shutdown(); return;
            }
            ShowNewWindow();
            var server = new WindowActivationServer();
            _ = server.RunAsync((request, cancellationToken) => Dispatcher.InvokeAsync(() =>
            {
                if (MainWindow is not Window window) return false;
                if (request == LaunchProtocol.NewWindowRequest)
                {
                    ShowNewWindow();
                }
                else
                {
                    if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
                    window.Activate();
                }
                return true;
            }, System.Windows.Threading.DispatcherPriority.Normal, cancellationToken).Task, token);

            var host = new HostClient(Options);
            await host.EnsureStartedAsync(token);
            await host.CallAsync("RegisterGui", token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { MessageBox.Show(UiText.Get("RequestFailed") + "\n" + ex.Message, UiText.Get("AppTitle")); Shutdown(1); }
    }

    internal void ShowNewWindow()
    {
        Dispatcher.VerifyAccess();
        var window = new MainWindow();
        window.Activated += TrackActiveWindow;
        window.Closed += ForgetWindow;
        window.Show();
        window.Activate();
        MainWindow ??= window;
    }

    private void TrackActiveWindow(object? sender, EventArgs e) => MainWindow = (Window)sender!;

    private void ForgetWindow(object? sender, EventArgs e)
    {
        var window = (Window)sender!;
        window.Activated -= TrackActiveWindow;
        window.Closed -= ForgetWindow;
        if (MainWindow == window)
            MainWindow = Windows.OfType<MainWindow>().FirstOrDefault(other => other != window);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        stopping.Cancel(); stopping.Dispose(); mutex?.ReleaseMutex(); mutex?.Dispose(); base.OnExit(e);
    }
}

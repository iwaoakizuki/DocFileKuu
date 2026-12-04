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
            Options = RuntimeOptions.Parse(e.Args, false);
            UiText.Load(Options.ResourcePath);
            mutex = new Mutex(true, LaunchProtocol.MutexNameFor(Options.ScopeKey), out var first);
            if (!first)
            {
                mutex.Dispose();
                mutex = null;
                var client = new HostClient(Options);
                await client.EnsureStartedAsync(token);
                await client.CallAsync("OpenGui", token);
                Shutdown();
                return;
            }

            ShowNewWindow(focusStaging: false);
            var server = new WindowActivationServer(Options.ScopeKey);
            _ = server.RunAsync((request, cancellationToken) => Dispatcher.InvokeAsync(() =>
            {
                if (MainWindow is not MainWindow activeMain)
                {
                    ShowNewWindow(focusStaging: request == LaunchProtocol.OpenStagingRequest);
                    return true;
                }

                if (request == LaunchProtocol.NewWindowRequest)
                {
                    ShowNewWindow(focusStaging: false);
                }
                else
                {
                    if (activeMain.WindowState == WindowState.Minimized)
                        activeMain.WindowState = WindowState.Normal;
                    if (request == LaunchProtocol.OpenStagingRequest)
                        activeMain.FocusStagingTab();
                    activeMain.Activate();
                }
                return true;
            }, System.Windows.Threading.DispatcherPriority.Normal, cancellationToken).Task, token);

            var host = new HostClient(Options);
            await host.EnsureStartedAsync(token);
            await host.CallAsync("RegisterGui", token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            MessageBox.Show(UiText.Get("RequestFailed") + "\n" + ex.Message, UiText.Get("AppTitle"));
            Shutdown(1);
        }
    }

    internal MainWindow ShowNewWindow(bool focusStaging = false)
    {
        Dispatcher.VerifyAccess();
        var window = new MainWindow();
        window.Activated += TrackActiveWindow;
        window.Closed += ForgetWindow;
        window.Show();
        if (focusStaging) window.FocusStagingTab();
        window.Activate();
        MainWindow ??= window;
        return window;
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
        stopping.Cancel();
        stopping.Dispose();
        try { mutex?.ReleaseMutex(); } catch (ApplicationException) { }
        mutex?.Dispose();
        base.OnExit(e);
    }
}

using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using DocFileKuu.Integration;
namespace DocFileKuu;
public partial class MainWindow : Window
{
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly CancellationTokenSource closed = new();
    private readonly CancellationToken lifetime;
    private bool refreshing;
    public MainWindow()
    {
        lifetime = closed.Token;
        InitializeComponent();
        Title = Heading.Text = UiText.Get("AppTitle");
        ScopeLabel.Text = UiText.Get("NotImplemented");
        Reconnect.Content = UiText.Get("Reconnect");
        NewWindowButton.Content = UiText.Get("NewWindow");
        timer.Tick += RefreshOnTick;
        Loaded += StartStatusUpdates;
    }

    private void NewWindow_Executed(object sender, ExecutedRoutedEventArgs e) =>
        ((App)Application.Current).ShowNewWindow();

    private async void StartStatusUpdates(object sender, RoutedEventArgs e)
    {
        Loaded -= StartStatusUpdates;
        timer.Start();
        await RefreshAsync();
    }

    private async void RefreshOnTick(object? sender, EventArgs e) => await RefreshAsync();

    protected override void OnClosed(EventArgs e)
    {
        Loaded -= StartStatusUpdates;
        timer.Stop();
        timer.Tick -= RefreshOnTick;
        closed.Cancel();
        closed.Dispose();
        base.OnClosed(e);
    }

    private async void Reconnect_Click(object sender, RoutedEventArgs e)
    {
        Reconnect.IsEnabled = false;
        try
        {
            var host = new HostClient(App.Options);
            await host.EnsureStartedAsync(lifetime);
            await host.CallAsync("RegisterGui", lifetime);
        }
        catch (Exception ex)
        {
            if (!lifetime.IsCancellationRequested)
                StateLabel.Text = UiText.Get("RequestFailed") + "\n" + ex.Message;
        }
        finally { if (!lifetime.IsCancellationRequested) Reconnect.IsEnabled = true; }
        await RefreshAsync();
    }
    private async Task RefreshAsync()
    {
        if (refreshing || lifetime.IsCancellationRequested) return;
        refreshing = true;
        try
        {
            var reply = await new HostClient(App.Options).CallAsync("GetStatus", lifetime);
            if (lifetime.IsCancellationRequested) return;
            StateLabel.Text = reply.Success ? UiText.Get("HostReady") : reply.Message;
            Details.Text = $"background PID: {reply.HostPid}\nGUI PID: {Environment.ProcessId}\n{reply.ExecutablePath}\n{reply.ResourcePath}\n{reply.State}";
        }
        catch (Exception ex) when (ex is System.IO.IOException or OperationCanceledException)
        { if (!lifetime.IsCancellationRequested) { StateLabel.Text = UiText.Get("HostStopped"); Details.Text = ""; } }
        finally { refreshing = false; }
    }
}

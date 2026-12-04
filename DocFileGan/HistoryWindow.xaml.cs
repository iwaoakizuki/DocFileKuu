using System.Windows;
using DocFileKuu.Integration;

namespace DocFileKuu;

internal sealed record VersionRowVm(int VersionNo, string HeaderLine, string SubLine);

public partial class HistoryWindow : Window
{
    private readonly HostClient hostClient;
    private readonly string documentId;

    internal HistoryWindow(HostClient hostClient, DocumentDetailDto detail)
    {
        this.hostClient = hostClient;
        documentId = detail.Card.Id;
        InitializeComponent();

        Title = UiText.Get("HistoryWindowTitle");
        HistoryHeading.Text = string.Format(UiText.Get("HistoryHeadingFormat"), detail.Card.Heading);
        PreviewCopyBtn.Content = UiText.Get("PreviewVersionCopyButton");
        RestoreVersionBtn.Content = UiText.Get("RestoreVersionButton");
        CloseBtn.Content = UiText.Get("CloseButton");

        VersionListBox.ItemsSource = detail.Versions
            .Select(v => new VersionRowVm(
                v.VersionNo,
                $"v{v.VersionNo}  —  {FormatLocalDate(v.SavedAt)}  ({v.FileSize:N0} B)",
                $"{v.OriginalFileName}  |  {v.Note}"))
            .ToList();
        if (VersionListBox.Items.Count > 0)
            VersionListBox.SelectedIndex = 0;
    }

    private static string FormatLocalDate(string iso) =>
        DateTimeOffset.TryParse(iso, out var dto) ? dto.ToLocalTime().ToString("yyyy/MM/dd HH:mm") : iso;

    private async void PreviewCopyBtn_Click(object sender, RoutedEventArgs e)
    {
        if (VersionListBox.SelectedItem is not VersionRowVm row) return;
        StatusText.Text = "";
        try
        {
            var (reply, _) = await hostClient.CallWithPayloadAsync<RestoreVersionInput, DocumentCardDto>(
                "RestoreOrPreviewVersion",
                new RestoreVersionInput(documentId, row.VersionNo, OpenCopyOnly: true, LaunchExternalApp: true),
                CancellationToken.None);
            if (!reply.Success) StatusText.Text = reply.Message;
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
        }
    }

    private async void RestoreVersionBtn_Click(object sender, RoutedEventArgs e)
    {
        if (VersionListBox.SelectedItem is not VersionRowVm row) return;
        StatusText.Text = "";
        RestoreVersionBtn.IsEnabled = false;
        try
        {
            var (reply, _) = await hostClient.CallWithPayloadAsync<RestoreVersionInput, DocumentCardDto>(
                "RestoreOrPreviewVersion",
                new RestoreVersionInput(documentId, row.VersionNo, OpenCopyOnly: false, LaunchExternalApp: false),
                CancellationToken.None);
            if (!reply.Success)
            {
                StatusText.Text = reply.Message;
                return;
            }
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
        }
        finally
        {
            RestoreVersionBtn.IsEnabled = true;
        }
    }

    private void CloseBtn_Click(object sender, RoutedEventArgs e) => Close();
}

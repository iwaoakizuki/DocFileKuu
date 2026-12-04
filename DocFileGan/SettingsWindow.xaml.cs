using System.Windows;
using Microsoft.Win32;
using DocFileKuu.Integration;

namespace DocFileKuu;

public partial class SettingsWindow : Window
{
    private readonly HostClient hostClient;
    private string? importKeyFilePath;

    internal SettingsWindow(HostClient hostClient, VaultSettingsDto current)
    {
        this.hostClient = hostClient;
        InitializeComponent();

        Title = TitleHeading.Text = UiText.Get("SettingsTitle");
        VaultPathLabel.Text = UiText.Get("VaultPathLabel");
        OpenVaultBtn.Content = UiText.Get("OpenVaultFolder");
        StagingPathLabel.Text = UiText.Get("StagingPathLabel");
        GeminiModelLabel.Text = UiText.Get("GeminiModelLabel");
        ApiKeyStatusLabel.Text = UiText.Get(current.ApiKeyConfigured ? "ApiKeyConfiguredLabel" : "ApiKeyUnconfiguredLabel");
        ImportKeyFileBtn.Content = UiText.Get("ImportApiKeyFile");
        ClearKeyCheck.Content = UiText.Get("ClearApiKeyLabel");
        AutoStartCheck.Content = UiText.Get("AutoStart");
        SaveBtn.Content = UiText.Get("SaveButton");
        CancelBtn.Content = UiText.Get("CancelButton");

        VaultPathBox.Text = current.VaultPath;
        StagingPathBox.Text = current.StagingPath;
        GeminiModelBox.Text = current.GeminiModel;
        AutoStartCheck.IsChecked = current.AutoStartEnabled;
    }

    private async void OpenVaultBtn_Click(object sender, RoutedEventArgs e)
    {
        try { await hostClient.CallAsync("OpenVaultFolder", CancellationToken.None); }
        catch (Exception ex) { SettingsStatusMessage.Text = ex.Message; }
    }

    private void ImportKeyFileBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Filter = "Text files (*.txt)|*.txt|All files (*.*)|*.*",
            CheckFileExists = true
        };
        if (dlg.ShowDialog(this) == true)
        {
            importKeyFilePath = dlg.FileName;
            ApiKeyStatusLabel.Text = string.Format(UiText.Get("ApiKeyFileSelectedFormat"), System.IO.Path.GetFileName(importKeyFilePath));
            ClearKeyCheck.IsChecked = false;
        }
    }

    private async void SaveBtn_Click(object sender, RoutedEventArgs e)
    {
        SaveBtn.IsEnabled = false;
        SettingsStatusMessage.Text = "";
        try
        {
            var typedPassword = string.IsNullOrWhiteSpace(ApiKeyBox.Password) ? null : ApiKeyBox.Password;
            var input = new UpdateSettingsInput(
                VaultPath: VaultPathBox.Text.Trim(),
                GeminiModel: GeminiModelBox.Text.Trim(),
                NewApiKey: typedPassword,
                ImportApiKeyFromPath: typedPassword is null ? importKeyFilePath : null,
                ClearApiKey: ClearKeyCheck.IsChecked == true,
                AutoStartEnabled: AutoStartCheck.IsChecked == true);

            var (reply, _) = await hostClient.CallWithPayloadAsync<UpdateSettingsInput, VaultSettingsDto>(
                "UpdateSettings", input, CancellationToken.None);

            if (!reply.Success)
            {
                SettingsStatusMessage.Text = reply.Message;
                return;
            }

            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            SettingsStatusMessage.Text = ex.Message;
        }
        finally
        {
            SaveBtn.IsEnabled = true;
        }
    }

    private void CancelBtn_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}

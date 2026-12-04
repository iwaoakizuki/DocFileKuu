using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace DocFileKuuMCP.Platform;

internal sealed class WindowsPlatformServices : IPlatformServices
{
    private static readonly byte[] DpapiEntropy = Encoding.UTF8.GetBytes("DocFileKuu.Settings.ApiKey.v1");
    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public string GetDefaultVaultPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "DocFileKuu");

    public string GetDefaultStagingPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "DocFileKuu");

    public string GetDefaultDataDirectory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DocFileKuu");

    public byte[] ProtectSecret(byte[] plainBytes) =>
        ProtectedData.Protect(plainBytes, DpapiEntropy, DataProtectionScope.CurrentUser);

    public byte[] UnprotectSecret(byte[] encryptedBytes) =>
        ProtectedData.Unprotect(encryptedBytes, DpapiEntropy, DataProtectionScope.CurrentUser);

    public string GetAssociatedApplicationName(string extension)
    {
        if (string.IsNullOrWhiteSpace(extension)) return "";
        var ext = extension.StartsWith('.') ? extension : "." + extension;
        try
        {
            uint length = 0;
            _ = AssocQueryString(0, 4 /* ASSOCSTR_FRIENDLYAPPNAME */, ext, null, null, ref length);
            if (length > 1 && length < 512)
            {
                var sb = new StringBuilder((int)length);
                if (AssocQueryString(0, 4, ext, null, sb, ref length) == 0)
                    return sb.ToString();
            }
        }
        catch
        {
            // Ignore shell lookup errors and return empty fallback.
        }
        return "";
    }

    public void OpenFolderInFileManager(string folderPath)
    {
        var fullPath = Path.GetFullPath(folderPath);
        Directory.CreateDirectory(fullPath);
        using var process = Process.Start(new ProcessStartInfo("explorer.exe")
        {
            UseShellExecute = false,
            ArgumentList = { fullPath }
        });
    }

    public void OpenFileInExternalApp(string filePath, string? specificAppPath = null)
    {
        var fullFile = Path.GetFullPath(filePath);
        if (!File.Exists(fullFile))
            throw new FileNotFoundException("Target file does not exist.", fullFile);

        if (!string.IsNullOrWhiteSpace(specificAppPath))
        {
            var appFull = Path.GetFullPath(specificAppPath);
            if (!File.Exists(appFull))
                throw new FileNotFoundException("Specified application does not exist.", appFull);
            using var custom = Process.Start(new ProcessStartInfo(appFull)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(fullFile)!,
                ArgumentList = { fullFile }
            });
            return;
        }

        using var shell = Process.Start(new ProcessStartInfo(fullFile)
        {
            UseShellExecute = true,
            WorkingDirectory = Path.GetDirectoryName(fullFile)!
        });
    }

    public bool IsFileReadyForRead(string filePath)
    {
        try
        {
            if (!File.Exists(filePath)) return false;
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public bool TryDeleteFileSafely(string filePath, string expectedSha256)
    {
        try
        {
            if (!File.Exists(filePath)) return true;
            // Verify the file is not held open by an external editor and its content matches what was committed.
            using (var checkStream = new FileStream(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var actualHash = Convert.ToHexString(SHA256.HashData(checkStream));
                if (!string.Equals(actualHash, expectedSha256, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            File.Delete(filePath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public string SanitizeFileNameBase(string proposedBaseName, string fallbackBaseName)
    {
        var raw = string.IsNullOrWhiteSpace(proposedBaseName) ? fallbackBaseName : proposedBaseName.Trim();
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (char.IsControl(ch) || invalid.Contains(ch)) sb.Append('_');
            else sb.Append(ch);
        }
        var cleaned = sb.ToString().Trim().TrimEnd('.', ' ');
        if (string.IsNullOrWhiteSpace(cleaned)) cleaned = fallbackBaseName;
        if (cleaned.Length > 100) cleaned = cleaned[..100].TrimEnd('.', ' ');
        if (ReservedWindowsNames.Contains(cleaned)) cleaned = "_" + cleaned;
        return string.IsNullOrWhiteSpace(cleaned) ? "document" : cleaned;
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true, EntryPoint = "AssocQueryStringW")]
    private static extern int AssocQueryString(
        int flags,
        int str,
        string pszAssoc,
        string? pszExtra,
        StringBuilder? pszOut,
        ref uint pcchOut);
}

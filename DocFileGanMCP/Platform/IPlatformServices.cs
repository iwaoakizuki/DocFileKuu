namespace DocFileKuuMCP.Platform;

internal interface IPlatformServices
{
    string GetDefaultVaultPath();
    string GetDefaultStagingPath();
    string GetDefaultDataDirectory();
    byte[] ProtectSecret(byte[] plainBytes);
    byte[] UnprotectSecret(byte[] encryptedBytes);
    string GetAssociatedApplicationName(string extension);
    void OpenFolderInFileManager(string folderPath);
    void OpenFileInExternalApp(string filePath, string? specificAppPath = null);
    bool IsFileReadyForRead(string filePath);
    bool TryDeleteFileSafely(string filePath, string expectedSha256);
    string SanitizeFileNameBase(string proposedBaseName, string fallbackBaseName);
}

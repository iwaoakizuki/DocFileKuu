using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DocFileKuu.Integration;
using DocFileKuuMCP.Platform;

namespace DocFileKuuMCP.Configuration;

internal sealed class StoredSettingsFile
{
    public string? VaultPath { get; set; }
    public string? StagingPath { get; set; }
    public string AiProvider { get; set; } = "gemini";
    public string GeminiModel { get; set; } = "gemini-flash-latest";
    public string? EncryptedApiKeyBase64 { get; set; }
}

internal sealed class AppSettingsStore
{
    private readonly IPlatformServices platform;
    private readonly RuntimeOptions runtimeOptions;
    private readonly object sync = new();
    private StoredSettingsFile cached;

    public string DataDirectory { get; }
    public string SettingsFilePath { get; }

    public AppSettingsStore(IPlatformServices platform, RuntimeOptions runtimeOptions)
    {
        this.platform = platform;
        this.runtimeOptions = runtimeOptions;
        DataDirectory = !string.IsNullOrWhiteSpace(runtimeOptions.DataDirectory)
            ? Path.GetFullPath(runtimeOptions.DataDirectory)
            : platform.GetDefaultDataDirectory();
        Directory.CreateDirectory(DataDirectory);
        SettingsFilePath = Path.Combine(DataDirectory, "settings.json");
        cached = LoadInternal();
    }

    public string VaultPath
    {
        get
        {
            lock (sync)
            {
                if (!string.IsNullOrWhiteSpace(runtimeOptions.VaultPath))
                    return Path.GetFullPath(runtimeOptions.VaultPath);
                if (!string.IsNullOrWhiteSpace(cached.VaultPath) && Path.IsPathFullyQualified(cached.VaultPath))
                    return Path.GetFullPath(cached.VaultPath);
                return platform.GetDefaultVaultPath();
            }
        }
    }

    public string StagingPath
    {
        get
        {
            lock (sync)
            {
                if (!string.IsNullOrWhiteSpace(runtimeOptions.StagingPath))
                    return Path.GetFullPath(runtimeOptions.StagingPath);
                if (!string.IsNullOrWhiteSpace(cached.StagingPath) && Path.IsPathFullyQualified(cached.StagingPath))
                    return Path.GetFullPath(cached.StagingPath);
                return platform.GetDefaultStagingPath();
            }
        }
    }

    public string AiProvider
    {
        get { lock (sync) return string.IsNullOrWhiteSpace(cached.AiProvider) ? "gemini" : cached.AiProvider; }
    }

    public string GeminiModel
    {
        get { lock (sync) return string.IsNullOrWhiteSpace(cached.GeminiModel) ? "gemini-flash-latest" : cached.GeminiModel; }
    }

    public bool HasApiKey
    {
        get { return !string.IsNullOrWhiteSpace(GetDecryptedApiKey()); }
    }

    public string? GetDecryptedApiKey()
    {
        lock (sync)
        {
            if (string.IsNullOrWhiteSpace(cached.EncryptedApiKeyBase64)) return null;
            try
            {
                var enc = Convert.FromBase64String(cached.EncryptedApiKeyBase64);
                var plain = platform.UnprotectSecret(enc);
                var key = Encoding.UTF8.GetString(plain).Trim();
                return string.IsNullOrWhiteSpace(key) ? null : key;
            }
            catch (Exception ex) when (ex is FormatException or CryptographicException)
            {
                return null;
            }
        }
    }

    public VaultSettingsDto ToDto(bool autoStartEnabled) =>
        new(
            VaultPath: VaultPath,
            StagingPath: StagingPath,
            DataDirectory: DataDirectory,
            AiProvider: AiProvider,
            GeminiModel: GeminiModel,
            ApiKeyConfigured: HasApiKey,
            AutoStartEnabled: autoStartEnabled);

    public void Update(UpdateSettingsInput input)
    {
        lock (sync)
        {
            if (!string.IsNullOrWhiteSpace(input.VaultPath))
            {
                if (!Path.IsPathFullyQualified(input.VaultPath))
                    throw new ArgumentException("INVALID_VAULT_PATH");
                cached.VaultPath = Path.GetFullPath(input.VaultPath);
            }
            if (!string.IsNullOrWhiteSpace(input.GeminiModel))
            {
                cached.GeminiModel = input.GeminiModel.Trim();
            }
            if (input.ClearApiKey)
            {
                cached.EncryptedApiKeyBase64 = null;
            }
            else if (!string.IsNullOrWhiteSpace(input.ImportApiKeyFromPath))
            {
                var fullKeyFile = Path.GetFullPath(input.ImportApiKeyFromPath);
                if (!File.Exists(fullKeyFile))
                    throw new FileNotFoundException("API_KEY_FILE_NOT_FOUND");
                var rawKey = File.ReadAllText(fullKeyFile, Encoding.UTF8).Trim();
                if (string.IsNullOrWhiteSpace(rawKey))
                    throw new InvalidOperationException("EMPTY_API_KEY");
                StoreEncryptedKeyLocked(rawKey);
            }
            else if (input.NewApiKey is not null)
            {
                var trimmed = input.NewApiKey.Trim();
                if (string.IsNullOrWhiteSpace(trimmed))
                    cached.EncryptedApiKeyBase64 = null;
                else
                    StoreEncryptedKeyLocked(trimmed);
            }
            SaveInternalLocked();
        }
    }

    private void StoreEncryptedKeyLocked(string plainKey)
    {
        var bytes = Encoding.UTF8.GetBytes(plainKey);
        try
        {
            var protectedBytes = platform.ProtectSecret(bytes);
            cached.EncryptedApiKeyBase64 = Convert.ToBase64String(protectedBytes);
        }
        finally
        {
            Array.Clear(bytes, 0, bytes.Length);
        }
    }

    private StoredSettingsFile LoadInternal()
    {
        try
        {
            if (!File.Exists(SettingsFilePath)) return new StoredSettingsFile();
            var json = File.ReadAllText(SettingsFilePath, Encoding.UTF8);
            return JsonSerializer.Deserialize<StoredSettingsFile>(json) ?? new StoredSettingsFile();
        }
        catch
        {
            return new StoredSettingsFile();
        }
    }

    private void SaveInternalLocked()
    {
        Directory.CreateDirectory(DataDirectory);
        var tempPath = SettingsFilePath + ".tmp";
        var json = JsonSerializer.Serialize(cached, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(tempPath, json, new UTF8Encoding(false));
        File.Move(tempPath, SettingsFilePath, overwrite: true);
    }
}

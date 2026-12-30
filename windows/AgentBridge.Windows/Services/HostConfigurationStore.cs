using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

namespace AgentBridge.Windows.Services;

public sealed record HostConfiguration(
    string RelayUrl,
    string HostToken,
    string? WorkspacePath);

public sealed class HostConfigurationStore
{
    private static readonly JsonSerializerOptions JsonOptions =
        new(JsonSerializerDefaults.Web);

    private readonly string _configurationPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AgentBridge",
        "host-configuration.bin");

    public HostConfiguration? Load()
    {
        if (!File.Exists(_configurationPath))
        {
            return null;
        }

        var protectedBytes = File.ReadAllBytes(_configurationPath);
        var configurationBytes = ProtectedData.Unprotect(
            protectedBytes,
            optionalEntropy: null,
            DataProtectionScope.CurrentUser);
        try
        {
            var configuration = JsonSerializer.Deserialize<HostConfiguration>(
                configurationBytes,
                JsonOptions);
            if (configuration is null ||
                string.IsNullOrWhiteSpace(configuration.HostToken) ||
                string.IsNullOrWhiteSpace(configuration.RelayUrl))
            {
                throw new InvalidDataException("Saved relay configuration is incomplete.");
            }

            return configuration with
            {
                RelayUrl = RelayHostClient.NormalizeRelayUrl(configuration.RelayUrl)
            };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(configurationBytes);
        }
    }

    public void Save(HostConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (string.IsNullOrWhiteSpace(configuration.HostToken))
        {
            throw new ArgumentException("Host token cannot be blank.", nameof(configuration));
        }

        var normalized = configuration with
        {
            RelayUrl = RelayHostClient.NormalizeRelayUrl(configuration.RelayUrl)
        };
        var configurationBytes = JsonSerializer.SerializeToUtf8Bytes(
            normalized,
            JsonOptions);
        byte[] protectedBytes;
        try
        {
            protectedBytes = ProtectedData.Protect(
                configurationBytes,
                optionalEntropy: null,
                DataProtectionScope.CurrentUser);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(configurationBytes);
        }

        var directory = Path.GetDirectoryName(_configurationPath)
            ?? throw new InvalidOperationException("The configuration folder is unavailable.");
        Directory.CreateDirectory(directory);
        var temporaryPath = $"{_configurationPath}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(temporaryPath, protectedBytes);
            File.Move(temporaryPath, _configurationPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }
}

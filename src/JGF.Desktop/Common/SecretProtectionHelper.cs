using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace JGF.Desktop.Common;

/// <summary>
/// Protects local connection credentials and automatic backup passphrases at rest using Windows DPAPI.
/// Also handles optional machine-bound licensing lookup from ProgramData.
/// </summary>
public static class SecretProtectionHelper
{
    private static string VaultPath => Path.Combine(App.ProgramDataDirectory, "vault.dat");

    private class VaultPayload
    {
        public string? EncryptedConnectionString { get; set; }
        public string? AutoBackupPassphrase { get; set; }
    }

    public static string ProtectText(string plainText)
    {
        var bytes = Encoding.UTF8.GetBytes(plainText);
        var protectedBytes = ProtectedData.Protect(bytes, null, DataProtectionScope.LocalMachine);
        return Convert.ToBase64String(protectedBytes);
    }

    public static string? UnprotectText(string? cipherBase64)
    {
        if (string.IsNullOrWhiteSpace(cipherBase64)) return null;
        try
        {
            var protectedBytes = Convert.FromBase64String(cipherBase64);
            var bytes = ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.LocalMachine);
            return Encoding.UTF8.GetString(bytes);
        }
        catch
        {
            return null;
        }
    }

    public static void SaveProtectedConnectionString(string connectionString)
    {
        try
        {
            Directory.CreateDirectory(App.ProgramDataDirectory);
            var payload = LoadVaultPayload();
            payload.EncryptedConnectionString = ProtectText(connectionString);
            File.WriteAllText(VaultPath, JsonSerializer.Serialize(payload));
        }
        catch
        {
            // Non-fatal; appsettings.json remains available
        }
    }

    public static string? TryLoadProtectedConnectionString()
    {
        var payload = LoadVaultPayload();
        return UnprotectText(payload.EncryptedConnectionString);
    }

    /// <summary>
    /// Returns a machine-protected passphrase for unattended scheduled & on-close backups.
    /// Generates and DPAPI-encrypts a strong random key on first use rather than hardcoding one in source.
    /// </summary>
    public static string GetOrCreateAutoBackupPassphrase()
    {
        var payload = LoadVaultPayload();
        var existing = UnprotectText(payload.AutoBackupPassphrase);
        if (!string.IsNullOrWhiteSpace(existing))
            return existing;

        var randomKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        try
        {
            Directory.CreateDirectory(App.ProgramDataDirectory);
            payload.AutoBackupPassphrase = ProtectText(randomKey);
            File.WriteAllText(VaultPath, JsonSerializer.Serialize(payload));
        }
        catch { }

        return randomKey;
    }

    public static string GetCurrentMachineFingerprint()
    {
        string machineGuid = string.Empty;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            machineGuid = key?.GetValue("MachineGuid")?.ToString() ?? string.Empty;
        }
        catch { }

        return JGF.Application.Security.LicenseVerifier.ComputeMachineFingerprint(Environment.MachineName, machineGuid);
    }

    private static VaultPayload LoadVaultPayload()
    {
        try
        {
            if (File.Exists(VaultPath))
            {
                var json = File.ReadAllText(VaultPath);
                return JsonSerializer.Deserialize<VaultPayload>(json) ?? new VaultPayload();
            }
        }
        catch { }
        return new VaultPayload();
    }
}

using System.Security.Cryptography;
using System.Text;

namespace JGF.Application.Security;

/// <summary>
/// Configurable machine-binding license verifier.
/// Activated only when configuration "Licensing:Enabled" is true.
/// </summary>
public static class LicenseVerifier
{
    public static string ComputeMachineFingerprint(string machineName, string osMachineGuid)
    {
        var raw = $"{machineName.Trim().ToUpperInvariant()}|{osMachineGuid.Trim().ToUpperInvariant()}|JGF-GOLD";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash)[..16];
    }

    public static string ComputeExpectedKey(string machineFingerprint, string issuerSalt = "JGF-LIN-RELEASE-2026")
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(issuerSalt));
        var mac = hmac.ComputeHash(Encoding.UTF8.GetBytes(machineFingerprint.Trim().ToUpperInvariant()));
        var hex = Convert.ToHexString(mac)[..16];
        return $"{hex[..4]}-{hex[4..8]}-{hex[8..12]}-{hex[12..16]}";
    }

    public static bool VerifyLicenseKey(string machineFingerprint, string? providedKey, string issuerSalt = "JGF-LIN-RELEASE-2026")
    {
        if (string.IsNullOrWhiteSpace(machineFingerprint) || string.IsNullOrWhiteSpace(providedKey))
            return false;

        var expected = ComputeExpectedKey(machineFingerprint, issuerSalt);
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(expected),
            Encoding.UTF8.GetBytes(providedKey.Trim().ToUpperInvariant()));
    }
}

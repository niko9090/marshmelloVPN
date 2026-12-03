using System.Security.Cryptography;
using System.Text;

namespace MarshmelloVpn.Core;

/// <summary>
/// Chiavi per il server (contratto: docs/sync-server-api.md del repository RdpManager). Dalla password dell'account si
/// ricavano due chiavi indipendenti: il «segreto di accesso» (l'unica cosa che va al server) e una chiave di cifratura
/// che resta sul PC. Il client VPN usa solo il segreto di accesso; la derivazione deve restare identica a quella del server.
/// </summary>
public static class SyncCrypto
{
    public const int Iterations = 600_000;

    public static string NormalizeUser(string username) => username.Trim().ToLowerInvariant();

    public static byte[] Salt(string username) =>
        SHA256.HashData(Encoding.UTF8.GetBytes("rdpm-sync/v1/salt/" + NormalizeUser(username)));

    private static byte[] Sub(byte[] master, string info) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, master, 32, info: Encoding.ASCII.GetBytes(info));

    /// <summary>Deriva entrambe le chiavi con un solo PBKDF2 (circa mezzo secondo con le iterazioni vere).</summary>
    public static (string AuthSecret, byte[] EncryptionKey) Derive(string username, string password, int iterations = Iterations)
    {
        var master = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), Salt(username), iterations, HashAlgorithmName.SHA256, 32);
        try
        {
            return (Convert.ToBase64String(Sub(master, "rdpm-sync/v1/auth")), Sub(master, "rdpm-sync/v1/enc"));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(master);
        }
    }
}

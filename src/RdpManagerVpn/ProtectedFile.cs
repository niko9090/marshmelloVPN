using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace RdpManagerVpn;

/// <summary>
/// File del servizio che gli utenti non devono poter cambiare, nella cartella dei dati dove invece possono modificare
/// (impostazioni.json, nomi.txt…). Il servizio li scrive con permessi propri (solo SYSTEM e amministratori, e in più la
/// lettura per gli utenti se serve all'icona); l'icona si fida di un file solo se lo possono scrivere soltanto SYSTEM e
/// amministratori, proprietario compreso (chi crea un file ne può sempre cambiare i permessi).
/// </summary>
internal static class ProtectedFile
{
    // scrivere, aggiungere, cambiare attributi, cancellare, cambiare permessi o proprietario, e i diritti generici
    private const int WriteRights = 0x2 | 0x4 | 0x10 | 0x40 | 0x100 | 0x10000 | 0x40000 | 0x80000 | 0x40000000 | 0x10000000;

    /// <summary>
    /// Scrive <paramref name="text"/> in un file temporaneo accanto (nome unico), nato già con i permessi giusti e scritto
    /// fino al disco, e poi lo mette al posto di <paramref name="path"/> in un colpo solo: un arresto a metà, anche di
    /// corrente, lascia il file di prima, mai mezzo file o nessun file.
    /// Permessi: SYSTEM, amministratori e chi scrive (nel servizio è SYSTEM) tutto; con <paramref name="usersCanRead"/> gli
    /// utenti leggono. Nessun permesso ereditato dalla cartella.
    /// </summary>
    public static void WriteAtomic(string path, string text, bool usersCanRead)
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(true, false);
        var full = new List<SecurityIdentifier>
        {
            new(WellKnownSidType.LocalSystemSid, null), new(WellKnownSidType.BuiltinAdministratorsSid, null),
        };
        using (var me = WindowsIdentity.GetCurrent())
            if (me.User is { } user && !full.Contains(user))
                full.Add(user);
        foreach (var sid in full)
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
        if (usersCanRead)
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                FileSystemRights.Read, AccessControlType.Allow));

        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileInfo(tmp).Create(FileMode.CreateNew, FileSystemRights.WriteData, FileShare.None, 4096,
                       FileOptions.None, security))
            {
                stream.Write(new UTF8Encoding(false).GetBytes(text));
                stream.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>
    /// Vero se il file lo possono cambiare solo SYSTEM e amministratori: proprietario uno dei due, e nessun permesso di
    /// scrittura, cancellazione o cambio dei permessi per altri.
    /// </summary>
    public static bool IsAdminOnly(FileSystemSecurity security)
    {
        if (security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || !IsAdmin(owner))
            return false;
        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow || ((int)rule.FileSystemRights & WriteRights) == 0)
                continue;
            if (rule.IdentityReference is not SecurityIdentifier sid || !IsAdmin(sid))
                return false;
        }
        return true;
    }

    private static bool IsAdmin(SecurityIdentifier sid)
        => sid.IsWellKnown(WellKnownSidType.LocalSystemSid) || sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid);

    /// <summary>
    /// Il testo del file se lo possono cambiare solo SYSTEM e amministratori (<see cref="IsAdminOnly"/>), letto dallo stesso
    /// handle su cui si controllano i permessi; null se manca, è troppo grande, non si legge o non è protetto.
    /// </summary>
    public static string? ReadTrusted(string path, int maxBytes)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > maxBytes || !IsAdminOnly(stream.GetAccessControl()))
                return null;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                                       or System.Security.SecurityException or InvalidOperationException)
        {
            return null;
        }
    }
}

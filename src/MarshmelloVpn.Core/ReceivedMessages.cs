using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MarshmelloVpn.Core;

/// <summary>Un testo ricevuto da un altro dispositivo dell'account («Invia testo»).</summary>
public sealed record ReceivedMessage(DateTimeOffset When, string From, string Text);

/// <summary>
/// I testi ricevuti restano recuperabili («Messaggi ricevuti…» nel menu dell'icona) anche dopo aver chiuso la finestra:
/// gli ultimi <see cref="Max"/>, non più vecchi di <see cref="MaxAge"/>, in un file dell'utente cifrato con DPAPI (spesso
/// sono password o codici passati da un dispositivo all'altro: sul disco non devono stare in chiaro). Nessuna interfaccia.
/// </summary>
public sealed class ReceivedMessages
{
    public const int Max = 50;
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(30);

    private readonly string _path;
    private readonly Func<byte[], byte[]> _protect, _unprotect;

    /// <param name="protect">Solo le prove ne passano uno finto: quello vero è DPAPI dell'utente.</param>
    public ReceivedMessages(string path, Func<byte[], byte[]>? protect = null, Func<byte[], byte[]>? unprotect = null)
    {
        _path = path;
        _protect = protect ?? (b => ProtectedData.Protect(b, null, DataProtectionScope.CurrentUser));
        _unprotect = unprotect ?? (b => ProtectedData.Unprotect(b, null, DataProtectionScope.CurrentUser));
    }

    public static string DefaultPath => Path.Combine(AppPaths.DataFolder, "messaggi.dat");

    /// <summary>I messaggi salvati, dal più vecchio. File assente, rovinato o di un altro utente: nessuno (mai un'eccezione).</summary>
    public IReadOnlyList<ReceivedMessage> Load(DateTimeOffset? now = null)
    {
        try
        {
            if (!File.Exists(_path))
                return [];
            var json = Encoding.UTF8.GetString(_unprotect(File.ReadAllBytes(_path)));
            return Trim(JsonSerializer.Deserialize<List<ReceivedMessage>>(json) ?? [], now ?? DateTimeOffset.UtcNow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException
                                       or NotSupportedException or ArgumentException)
        {
            return [];
        }
    }

    /// <summary>
    /// Aggiunge un messaggio e riscrive il file. Restituisce l'elenco aggiornato: se il file non si riesce a scrivere il
    /// messaggio si vede lo stesso adesso, solo non si ritroverà dopo.
    /// </summary>
    public IReadOnlyList<ReceivedMessage> Add(ReceivedMessage message, DateTimeOffset? now = null)
    {
        var list = Load(now).ToList();
        list.Add(message);
        var kept = Trim(list, now ?? DateTimeOffset.UtcNow);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var tmp = _path + ".tmp";
            File.WriteAllBytes(tmp, _protect(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(kept))));
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
        }
        return kept;
    }

    /// <summary>«Svuota»: toglie tutti i messaggi salvati.</summary>
    public void Clear()
    {
        try
        {
            File.Delete(_path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    internal static IReadOnlyList<ReceivedMessage> Trim(IEnumerable<ReceivedMessage?> list, DateTimeOffset now) =>
        list.Where(m => m is { Text: not null, From: not null } && now - m.When <= MaxAge).Select(m => m!)
            .OrderBy(m => m.When).TakeLast(Max).ToArray();

    /// <summary>Intestazione di un messaggio: chi e quando (solo l'ora se è di oggi).</summary>
    public static string Header(ReceivedMessage m, DateTimeOffset now)
    {
        var when = m.When.ToLocalTime();
        var it = CultureInfo.GetCultureInfo("it-IT");
        return $"{m.From} · " + (when.Date == now.ToLocalTime().Date ? when.ToString("HH:mm", it) : when.ToString("dd/MM HH:mm", it));
    }

    /// <summary>Il testo della finestra, come una chat: per ogni messaggio chi e quando, poi il testo; l'ultimo in fondo.</summary>
    public static string Transcript(IEnumerable<ReceivedMessage> messages, DateTimeOffset now) =>
        string.Join("\n\n", messages.Select(m => Header(m, now) + "\n" + m.Text.TrimEnd()));

    public const string EmptyText = "Nessun messaggio ricevuto.";
}

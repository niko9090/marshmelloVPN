using System.Text;

namespace MarshmelloVpn.Core;

/// <summary>Un PC seguito che si è acceso (<see cref="Online"/>) o spento.</summary>
public sealed record PresenceChange(string Name, bool Online);

/// <summary>
/// «Avvisami quando si accende o si spegne»: confronta l'elenco dei PC con quello precedente e dice quali PC seguiti
/// sono cambiati. La prima occhiata non avvisa (non si sa com'era prima).
/// </summary>
public sealed class PresenceWatcher
{
    private Dictionary<string, bool>? _last;

    public IReadOnlyList<PresenceChange> Update(IEnumerable<(string Name, bool Online)> devices, IReadOnlySet<string> followed)
    {
        var now = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, online) in devices)
            now[name] = (now.TryGetValue(name, out var o) && o) || online;
        var before = _last;
        _last = now;
        if (before is null)
            return [];
        var changes = new List<PresenceChange>();
        foreach (var name in followed.Order(StringComparer.OrdinalIgnoreCase))
        {
            bool was = before.TryGetValue(name, out var w) && w;
            bool isOn = now.TryGetValue(name, out var n) && n;
            if (was != isOn)
                changes.Add(new PresenceChange(name, isOn));
        }
        return changes;
    }

    /// <summary>Titolo e testo del fumetto.</summary>
    public static (string Title, string Text) Balloon(IReadOnlyList<PresenceChange> changes)
    {
        if (changes.Count == 1)
            return changes[0].Online
                ? ($"{changes[0].Name} è in linea", "Si è appena collegato alla VPN.")
                : ($"{changes[0].Name} non è più in linea", "Si è scollegato dalla VPN (spento, senza rete o VPN chiusa).");
        var on = changes.Where(c => c.Online).Select(c => c.Name).ToList();
        var off = changes.Where(c => !c.Online).Select(c => c.Name).ToList();
        var parts = new List<string>();
        if (on.Count > 0)
            parts.Add("In linea: " + string.Join(", ", on));
        if (off.Count > 0)
            parts.Add("Non più in linea: " + string.Join(", ", off));
        return ($"{changes.Count} PC sono cambiati", string.Join(Environment.NewLine, parts));
    }
}

/// <summary>I PC per cui avvisare (un nome per riga in avvisi.txt, nella cartella dell'utente).</summary>
public sealed class FollowList
{
    public const string FileName = "avvisi.txt";
    private readonly string? _path;
    private readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);

    public FollowList(string? path = null)
    {
        _path = path;
        try
        {
            if (path is not null && File.Exists(path))
                foreach (var line in File.ReadAllLines(path, Encoding.UTF8))
                    if (line.Trim() is { Length: > 0 and <= 200 } name)
                        _names.Add(name);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public IReadOnlySet<string> Names => _names;

    public bool Contains(string name) => _names.Contains(name);

    /// <summary>Accende o spegne l'avviso per un PC e salva.</summary>
    public void Set(string name, bool follow)
    {
        if (follow ? !_names.Add(name) : !_names.Remove(name))
            return;
        if (_path is null)
            return;
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        File.WriteAllLines(_path, _names.Order(StringComparer.OrdinalIgnoreCase), Encoding.UTF8);
    }
}

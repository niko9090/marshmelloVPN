namespace RdpManagerVpn;

/// <summary>
/// L'orologio dei tempi interni (attese fra i tentativi, pause, tempi massimi): un'ora UTC che parte da quella di Windows
/// al primo uso e poi avanza col contatore del sistema (<see cref="Environment.TickCount64"/>, che conta anche sospensione
/// e ibernazione). Non torna mai indietro: se l'ora di Windows si sposta (sincronizzazione, batteria dell'orologio scarica,
/// cambio a mano) le attese durano quanto devono, invece di ore. Non va confrontata con ore che vengono da fuori
/// (l'handshake scritto dal driver, i file): per quelle vale <see cref="DateTime.UtcNow"/>.
/// </summary>
public static class SteadyClock
{
    private static readonly DateTime Origin = DateTime.UtcNow;
    private static readonly long OriginTicks = Environment.TickCount64;

    /// <summary>L'ora di adesso su questo orologio.</summary>
    public static DateTime UtcNow => Origin + TimeSpan.FromMilliseconds(Environment.TickCount64 - OriginTicks);

    /// <summary>
    /// Un orologio che segue <paramref name="wall"/> ma ne salta gli spostamenti all'indietro: avanza di quanto avanza
    /// l'altro, e resta fermo quando l'altro torna indietro. Per chi ha solo un orologio dato da fuori (le prove).
    /// </summary>
    public static Func<DateTime> Following(Func<DateTime> wall)
    {
        DateTime? last = null;
        var steady = DateTime.MinValue;
        var gate = new object();
        return () =>
        {
            var now = wall();
            lock (gate)
            {
                if (last is not { } before)
                    steady = now;
                else if (now > before)
                    steady += now - before;
                last = now;
                return steady;
            }
        };
    }
}

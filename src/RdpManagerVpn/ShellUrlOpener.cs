using System.Diagnostics;
using System.Security.Principal;
using MarshmelloVpn.Core;

namespace RdpManagerVpn;

/// <summary>
/// Apre un indirizzo nel browser predefinito dell'utente, con la shell (<see cref="ProcessStartInfo.UseShellExecute"/>).
/// Solo dalla plancia, nella sessione dell'utente: il servizio gira come SYSTEM in una sessione senza desktop e non deve
/// aprire niente, quindi lì si rifiuta.
/// </summary>
/// <param name="isSystem">Per le prove: se si gira come SYSTEM.</param>
/// <param name="start">Per le prove: al posto dell'avvio vero.</param>
internal sealed class ShellUrlOpener(Func<bool>? isSystem = null, Action<ProcessStartInfo>? start = null) : IUrlOpener
{
    public const string SystemText = "Il servizio non apre il browser: lo apre la plancia, nella sessione dell'utente.";

    public void Open(Uri url)
    {
        if (!url.IsAbsoluteUri || url.Scheme is not ("https" or "http"))
            throw new InvalidOperationException("Si aprono solo indirizzi web (http o https).");
        if ((isSystem ?? RunningAsSystem)())
            throw new InvalidOperationException(SystemText);
        var info = new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true };
        if (start is not null)
            start(info);
        else
            Process.Start(info)?.Dispose();
    }

    private static bool RunningAsSystem()
    {
        using var me = WindowsIdentity.GetCurrent();
        return me.IsSystem;
    }
}

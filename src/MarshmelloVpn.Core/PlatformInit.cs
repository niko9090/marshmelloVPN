using System.Runtime.CompilerServices;

namespace MarshmelloVpn.Core;

/// <summary>
/// Collega al nucleo la cifratura DPAPI di Windows (chiave privata del profilo, password e token dell'account).
/// Parte al caricamento della dll e, per sicurezza, da Program.Main e dai test.
/// </summary>
public static class PlatformInit
{
#pragma warning disable CA2255 // voluto: la cifratura deve essere pronta prima di qualsiasi uso del nucleo
    [ModuleInitializer]
#pragma warning restore CA2255
    public static void Register()
    {
        if (!SecretStore.IsConfigured)
            SecretStore.Current = new DpapiSecretStore();
    }
}

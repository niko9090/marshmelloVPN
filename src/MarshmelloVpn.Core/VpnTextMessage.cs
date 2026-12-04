using System.Text;

namespace MarshmelloVpn.Core;

/// <summary>
/// «Invia testo»: un testo breve (per esempio gli appunti) mandato a un altro PC dello stesso account. Viaggia come un
/// file del trasferimento file del server, con un nome che finisce in <see cref="Suffix"/>: marshmelloVPN e RdpManager
/// (dalla 1.22) lo mostrano con «Copia negli appunti»; le versioni vecchie lo propongono come un normale file di testo.
/// </summary>
public static class VpnTextMessage
{
    public const string Suffix = ".mvpn.txt";
    public const string FileName = "messaggio" + Suffix;
    public const int MaxBytes = 64 * 1024;

    public static bool IsTextMessage(IncomingFile file) =>
        file.FileName.EndsWith(Suffix, StringComparison.OrdinalIgnoreCase) && file.Size is >= 0 and <= MaxBytes;

    /// <summary>Il testo in UTF-8 (senza BOM); errore se è vuoto o troppo lungo.</summary>
    public static byte[] Encode(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new ArgumentException("Il testo è vuoto.", nameof(text));
        var bytes = new UTF8Encoding(false).GetBytes(text);
        if (bytes.Length > MaxBytes)
            throw new ArgumentException($"Il testo è troppo lungo (al massimo {MaxBytes / 1024} KB): mandalo come file.", nameof(text));
        return bytes;
    }

    public static string Decode(byte[] bytes) => new UTF8Encoding(false).GetString(bytes).TrimStart('﻿');

    public static string Title(IncomingFile file) => $"Testo da {file.From}";

    public static string SentText(string to) => $"Testo inviato a {to}: lo vedrà con «Copia negli appunti».";
}

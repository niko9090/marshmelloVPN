using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace RdpManagerVpn;

/// <summary>Faccia del marshmallow: dice a colpo d'occhio come sta la VPN.</summary>
public enum MarshmallowMood
{
    /// <summary>Collegata e funzionante.</summary>
    Felice,
    /// <summary>C'è un problema: server che non risponde, errore del servizio, servizio mancante.</summary>
    Triste,
    /// <summary>Spenta (per scelta).</summary>
    Addormentato,
    /// <summary>Si sta collegando o scollegando.</summary>
    InAttesa,
}

/// <summary>
/// L'icona di marshmelloVPN, disegnata dal codice a qualsiasi dimensione: un marshmallow (cilindro morbido) con la faccia
/// che cambia secondo lo stato e il colore da semaforo: verde quando va tutto bene, giallo mentre si collega, rosso quando
/// c'è un problema, grigio quando è spenta. Il marshmallow rosa (<c>brand</c>) è l'icona del programma e delle finestre
/// (app.ico, creata da <see cref="WriteIco"/>).
/// </summary>
public static class MarshmallowIcon
{
    private readonly record struct Palette(Color Top, Color Bottom, Color Outline);

    private static readonly Palette Brand = new(Color.FromArgb(255, 252, 253), Color.FromArgb(255, 214, 226), Color.FromArgb(196, 120, 146));

    // Colori pieni abbastanza da riconoscersi a 16 pixel nell'area di notifica, con la faccia sempre leggibile.
    private static Palette PaletteFor(MarshmallowMood mood, bool brand) => brand ? Brand : mood switch
    {
        MarshmallowMood.Felice => new(Color.FromArgb(222, 248, 226), Color.FromArgb(96, 200, 120), Color.FromArgb(38, 130, 66)),
        MarshmallowMood.InAttesa => new(Color.FromArgb(255, 249, 222), Color.FromArgb(250, 208, 92), Color.FromArgb(196, 142, 24)),
        MarshmallowMood.Triste => new(Color.FromArgb(255, 232, 230), Color.FromArgb(236, 112, 106), Color.FromArgb(176, 48, 48)),
        _ => new(Color.FromArgb(246, 246, 246), Color.FromArgb(204, 204, 204), Color.FromArgb(136, 136, 136)),
    };

    private static readonly Color Ink = Color.FromArgb(70, 44, 54);
    private static readonly Color Blush = Color.FromArgb(150, 255, 128, 160);

    /// <summary>Faccia per la scritta di stato dell'icona (<see cref="ClientStatusText.Describe"/>).</summary>
    public static MarshmallowMood MoodFor(string statusText) => statusText switch
    {
        "Connesso" => MarshmallowMood.Felice,
        "Non connesso" => MarshmallowMood.Addormentato,
        "Connessione in corso…" or "Disconnessione in corso…" => MarshmallowMood.InAttesa,
        _ => MarshmallowMood.Triste, // server che non risponde, errore del servizio, servizio non installato
    };

    /// <param name="brand">Il marshmallow rosa del programma (finestre, installer) invece del colore dello stato.</param>
    public static Bitmap Render(int size, MarshmallowMood mood, bool brand = false)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.Clear(Color.Transparent);
        Draw(g, size, mood, brand);
        return bmp;
    }

    public static Icon CreateIcon(int size, MarshmallowMood mood, bool brand = false)
    {
        using var bmp = Render(size, mood, brand);
        var handle = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(handle);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(handle);
        }
    }

    public static void Draw(Graphics g, float s, MarshmallowMood mood, bool brand = false)
    {
        var palette = PaletteFor(mood, brand);
        float stroke = Math.Max(1f, s / 22f);
        // corpo: cilindro morbido, un po' più largo che alto, con la base appoggiata in basso
        var body = new RectangleF(s * 0.10f, s * 0.14f, s * 0.80f, s * 0.76f);
        float radius = s * 0.26f;
        using (var path = RoundedRect(body, radius))
        using (var fill = new LinearGradientBrush(body, palette.Top, palette.Bottom, LinearGradientMode.Vertical))
        using (var pen = new Pen(palette.Outline, stroke))
        {
            g.FillPath(fill, path);
            g.DrawPath(pen, path);
        }
        // la faccia di sopra del cilindro (si vede solo dalle dimensioni medie in su)
        if (s >= 24)
        {
            var lid = new RectangleF(body.X + stroke, body.Y + stroke * 0.6f, body.Width - stroke * 2, s * 0.20f);
            using var lidFill = new SolidBrush(Color.FromArgb(130, 255, 255, 255));
            using var lidPen = new Pen(Color.FromArgb(110, palette.Outline), Math.Max(1f, stroke * 0.7f));
            g.FillEllipse(lidFill, lid);
            g.DrawArc(lidPen, lid, 10, 160);
        }

        // Nelle icone piccole (area di notifica a 16-24 pixel) occhi e bocca più grandi, se no felice e triste si confondono.
        bool small = s < 26;
        float eyeY = s * (small ? 0.50f : 0.56f), eyeDx = s * (small ? 0.17f : 0.15f), cx = s * 0.5f;
        float eyeR = small ? Math.Max(1.2f, s * 0.075f) : s * 0.052f;
        using var ink = new SolidBrush(Ink);
        using var inkPen = new Pen(Ink, small ? Math.Max(1.3f, s / 13f) : s / 20f) { StartCap = LineCap.Round, EndCap = LineCap.Round };

        // occhi
        if (mood == MarshmallowMood.Addormentato)
        {
            foreach (var x in new[] { cx - eyeDx, cx + eyeDx })
                g.DrawArc(inkPen, x - eyeR * 1.4f, eyeY - eyeR * 1.2f, eyeR * 2.8f, eyeR * 2.2f, 20, 140); // chiusi
        }
        else
        {
            foreach (var x in new[] { cx - eyeDx, cx + eyeDx })
            {
                g.FillEllipse(ink, x - eyeR, eyeY - eyeR, eyeR * 2, eyeR * 2);
                if (s >= 32) // luce negli occhi
                {
                    using var shine = new SolidBrush(Color.White);
                    float r = eyeR * 0.38f;
                    g.FillEllipse(shine, x - eyeR * 0.45f - r, eyeY - eyeR * 0.45f - r, r * 2, r * 2);
                }
            }
        }

        // guance rosa (felice e in attesa)
        if (mood is MarshmallowMood.Felice or MarshmallowMood.InAttesa && s >= 20)
        {
            using var blush = new SolidBrush(Blush);
            float bw = s * 0.11f, bh = s * 0.065f;
            g.FillEllipse(blush, cx - eyeDx - s * 0.11f - bw / 2, eyeY + s * 0.07f, bw, bh);
            g.FillEllipse(blush, cx + eyeDx + s * 0.11f - bw / 2, eyeY + s * 0.07f, bw, bh);
        }

        // bocca
        float mouthW = s * (small ? 0.40f : 0.17f), mouthY = s * (small ? 0.66f : 0.68f), mouthH = s * (small ? 0.24f : 0.11f);
        switch (mood)
        {
            case MarshmallowMood.Felice:
                g.DrawArc(inkPen, cx - mouthW / 2, mouthY - mouthH * 0.55f, mouthW, mouthH, 15, 150);
                break;
            case MarshmallowMood.Triste:
                g.DrawArc(inkPen, cx - mouthW / 2, mouthY + (small ? mouthH * 0.15f : s * 0.01f), mouthW, mouthH, 200, 140);
                if (s >= 24) // lacrima
                {
                    using var tear = new SolidBrush(Color.FromArgb(90, 160, 235));
                    float tx = cx + eyeDx + eyeR * 0.2f, ty = eyeY + eyeR * 1.3f, tw = s * 0.06f;
                    using var drop = new GraphicsPath();
                    drop.AddLine(tx, ty, tx - tw / 2, ty + tw * 1.1f);
                    drop.AddArc(tx - tw / 2, ty + tw * 0.7f, tw, tw, 180, -180);
                    drop.CloseFigure();
                    g.FillPath(tear, drop);
                }
                break;
            case MarshmallowMood.Addormentato:
                g.DrawLine(inkPen, cx - mouthW * 0.3f, mouthY + s * 0.02f, cx + mouthW * 0.3f, mouthY + s * 0.02f);
                break;
            case MarshmallowMood.InAttesa:
                float o = Math.Max(2f, s * 0.07f);
                g.DrawEllipse(inkPen, cx - o / 2, mouthY - o * 0.2f, o, o);
                break;
        }
    }

    private static GraphicsPath RoundedRect(RectangleF r, float radius)
    {
        float d = radius * 2;
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    /// <summary>
    /// Scrive un file .ico con più dimensioni (PNG dentro, come accettano Windows Vista e successivi): serve per rifare
    /// app.ico, l'icona del programma e dell'installer.
    /// </summary>
    public static void WriteIco(string path, MarshmallowMood mood, params int[] sizes)
    {
        var images = sizes.Select(size =>
        {
            using var bmp = Render(size, mood, brand: true);
            using var ms = new MemoryStream();
            bmp.Save(ms, ImageFormat.Png);
            return (size, data: ms.ToArray());
        }).ToList();
        using var fs = File.Create(path);
        using var w = new BinaryWriter(fs);
        w.Write((short)0);
        w.Write((short)1);
        w.Write((short)images.Count);
        int offset = 6 + 16 * images.Count;
        foreach (var (size, data) in images)
        {
            w.Write((byte)(size >= 256 ? 0 : size));
            w.Write((byte)(size >= 256 ? 0 : size));
            w.Write((byte)0);
            w.Write((byte)0);
            w.Write((short)1);
            w.Write((short)32);
            w.Write(data.Length);
            w.Write(offset);
            offset += data.Length;
        }
        foreach (var (_, data) in images)
            w.Write(data);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);
}

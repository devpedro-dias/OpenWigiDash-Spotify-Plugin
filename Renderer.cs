using System.Text;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using OpenWigi.Sdk;

namespace SpotifyWidget;

public enum Glyph
{
    Play, Pause, Next, Previous, Note, Speaker, SpeakerMuted,
    Heart, HeartFilled, Plus, Lyrics, Expand, Collapse, Close, ChevronLeft, ChevronRight,
    Shuffle, Repeat, RepeatOne, Queue, Devices, Computer, Phone, SpeakerBox, Tv, Qr,
}

/// <summary>Desenho dos widgets com System.Drawing, entregue ao host em BGRA.</summary>
public static partial class Renderer
{
    public static readonly Color Background = Color.FromArgb(18, 18, 18);
    public static readonly Color Card = Color.FromArgb(32, 32, 32);
    public static readonly Color Accent = Color.FromArgb(30, 215, 96);
    public static readonly Color Text = Color.White;
    public static readonly Color Muted = Color.FromArgb(179, 179, 179);
    public static readonly Color Dim = Color.FromArgb(105, 105, 105);
    public static readonly Color Track = Color.FromArgb(77, 77, 77);

    private const int ArtSide = 300;

    /// <summary>Corta a capa no meio em quadrado e reduz, para não guardar imagem grande.</summary>
    public static Bitmap CropArt(Bitmap source)
    {
        var side = Math.Min(source.Width, source.Height);
        var src = new Rectangle((source.Width - side) / 2, (source.Height - side) / 2, side, side);
        var target = new Bitmap(ArtSide, ArtSide, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(target);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.DrawImage(source, new Rectangle(0, 0, ArtSide, ArtSide), src, GraphicsUnit.Pixel);
        return target;
    }

    /// <summary>Cor de destaque da capa: média que favorece os pixels mais coloridos.</summary>
    public static Color TintOf(Bitmap art)
    {
        using var small = new Bitmap(16, 16, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(small))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBilinear;
            lock (art)
                g.DrawImage(art, new Rectangle(0, 0, 16, 16));
        }
        double r = 0, gr = 0, b = 0, total = 0;
        for (var y = 0; y < 16; y++)
            for (var x = 0; x < 16; x++)
            {
                var c = small.GetPixel(x, y);
                var weight = 0.05 + c.GetSaturation() * c.GetBrightness() * 2;
                r += c.R * weight;
                gr += c.G * weight;
                b += c.B * weight;
                total += weight;
            }
        return Color.FromArgb((int)(r / total), (int)(gr / total), (int)(b / total));
    }

    // ------------------------------------------------------------------ Tocando agora

    public static WidgetFrame RenderNowPlaying(PixelSize size, WidgetTheme theme, PlayerView view)
    {
        using var bmp = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb);
        using var g = Setup(bmp);
        var w = size.Width;
        var h = size.Height;
        g.Clear(Background);
        var np = view.Np;

        if (view.Overlay is { } overlay)
        {
            DrawList(g, theme, size, overlay, view.PressedRow, view.Pressed);
            DrawToast(g, theme, view.Toast, new RectangleF(0, h * 0.75f, w, h * 0.15f), Math.Min(h / 592f, w / 1016f) * 1.6f);
            return ToFrame(bmp);
        }

        if (!np.HasSession)
        {
            DrawEmpty(g, theme, w, h);
            DrawToast(g, theme, view.Toast, new RectangleF(0, h * 0.7f, w, h * 0.2f), Math.Max(0.6f, h / 290f));
            return ToFrame(bmp);
        }

        var layout = PlayerLayout.For(size);
        if (layout.Full)
            DrawPlayer(g, theme, w, h, view, layout);
        else
            DrawSquare(g, theme, w, h, np, view.Now);
        return ToFrame(bmp);
    }

    private static void DrawEmpty(Graphics g, WidgetTheme theme, int w, int h)
    {
        var icon = Math.Min(w, h) * 0.32f;
        var small = h < 100;
        var iconY = small ? (h - icon) / 2 : h * 0.18f;
        DrawGlyph(g, Glyph.Note, new RectangleF((w - icon) / 2, iconY, icon, icon), Muted);
        if (small)
            return;
        using var f1 = Font(theme, Math.Min(h * 0.11f, 40), bold: true);
        using var f2 = Font(theme, Math.Min(h * 0.085f, 28));
        var y = iconY + icon + h * 0.06f;
        DrawText(g, "Nada tocando", f1, Text, new RectangleF(6, y, w - 12, f1.Height + 2), center: true);
        DrawText(g, "Toque para abrir o Spotify", f2, Muted, new RectangleF(6, y + f1.Height, w - 12, f2.Height + 2), center: true);
    }

    /// <summary>Player no estilo do Phonebox, com curtir, playlist, letra e tela cheia no alto.</summary>
    private static void DrawPlayer(Graphics g, WidgetTheme theme, int w, int h, PlayerView view, PlayerLayout l)
    {
        var np = view.Np;
        var s = l.Scale;
        var tint = np.Tint ?? Color.FromArgb(120, 70, 160);
        var pressed = view.Pressed;

        using (var bg = new LinearGradientBrush(new Rectangle(0, 0, w, h), FromHsl(tint.GetHue(), Math.Min(0.55f, tint.GetSaturation()), 0.17f),
                   Color.FromArgb(16, 14, 18), 35f))
            g.FillRectangle(bg, 0, 0, w, h);

        var labelColor = FromHsl(tint.GetHue(), Math.Max(0.6f, tint.GetSaturation()), 0.7f);
        var big = l.Wide ? 1f : 1.15f;
        using var label = Font(theme, 11 * s * big, bold: true);
        var titleText = Fallback(np.Title, "Sem título");
        var subText = string.IsNullOrWhiteSpace(np.Album) || np.Album == np.Title ? np.Artist : $"{np.Artist} · {np.Album}";
        var lyricsOpen = view.ShowLyrics;

        // Cabeçalho: SPOTIFY (ou "TOCANDO EM <aparelho>", ou a música com a letra aberta) e os seis ícones.
        // No grande o "Tocando em" vai na linha dos tempos (tem espaço); no 4x2, no lugar do SPOTIFY.
        var headerText = view.RemoteDevice is { } remote && l.Wide ? "EM " + remote.ToUpperInvariant() : "SPOTIFY";
        var headerColor = view.RemoteDevice is not null && l.Wide ? Accent : labelColor;
        if (lyricsOpen && !l.Wide)
        {
            var area = l.Header with { X = l.Art.X, Width = l.Header.Right - l.Art.X };
            if (area.Width > 40 * s)
                DrawText(g, $"{titleText} — {np.Artist}", label, labelColor, area, vcenter: true);
        }
        else if (l.Header.Width > 40 * s)
            DrawText(g, headerText, label, headerColor, l.Header, vcenter: true);

        var apiColor = view.Connected ? Text : Dim;
        DrawIcon(g, view.Liked == true ? Glyph.HeartFilled : Glyph.Heart, l.Like, pressed == Hit.Like,
            view.Liked == true ? Accent : apiColor, s);
        DrawIcon(g, Glyph.Plus, l.Add, pressed == Hit.Add, apiColor, s);
        DrawIcon(g, Glyph.Lyrics, l.LyricsButton, pressed == Hit.Lyrics, lyricsOpen ? Accent : Text, s);
        DrawIcon(g, Glyph.Queue, l.Queue, pressed == Hit.Queue, apiColor, s);
        DrawIcon(g, Glyph.Devices, l.Devices, pressed == Hit.Devices, view.RemoteDevice is not null ? Accent : apiColor, s);
        DrawIcon(g, view.Fullscreen ? Glyph.Collapse : Glyph.Expand, l.Expand, pressed == Hit.Expand, Text, s);

        if (lyricsOpen && !l.Wide)
        {
            DrawLyrics(g, theme, l.LyricsArea, view, s * 1.15f);
        }
        else
        {
            DrawArt(g, np.Art, Rectangle.Round(l.Art), (int)(10 * s));
            if (lyricsOpen)
            {
                DrawLyrics(g, theme, l.LyricsArea, view, s);
            }
            else
            {
                using var title = Font(theme, 19 * s * big, bold: true);
                using var sub = Font(theme, 12.5f * s * big);
                var titleHeight = l.Wide ? title.Height : Math.Min(g.MeasureString(titleText, title, (int)l.Text.Width).Height, title.Height * 2);
                var block = titleHeight + sub.Height;
                var y = l.Wide ? l.Text.Y : l.Text.Y + Math.Max(0, (l.Text.Height - block) / 2);
                DrawText(g, titleText, title, Text, new RectangleF(l.Text.X, y, l.Text.Width, titleHeight + 1), wrap: !l.Wide);
                y += titleHeight;
                DrawText(g, subText, sub, Muted, new RectangleF(l.Text.X, y, l.Text.Width, sub.Height + 2));
            }
        }

        // Progresso com bolinha.
        if (np.Duration > TimeSpan.Zero)
        {
            var pos = np.PositionNow(view.Now);
            var frac = (float)Math.Clamp(pos / np.Duration, 0, 1);
            DrawSlider(g, l.Seek, frac, 6.5f * s, pressed == Hit.Seek);
            if (l.TimesBelow)
            {
                using var time = Font(theme, 11 * s);
                var ty = l.Seek.Bottom + 7 * s;
                DrawText(g, Clock(pos), time, Muted, new RectangleF(l.Seek.X, ty, 80 * s, time.Height + 2));
                var total = Clock(np.Duration);
                var tw = g.MeasureString(total, time).Width;
                DrawText(g, total, time, Muted, new RectangleF(l.Seek.Right - tw, ty, tw + 2, time.Height + 2));
                if (view.RemoteDevice is { } device)
                {
                    using var dev = Font(theme, 11.5f * s, bold: true);
                    var text = "Tocando em " + device;
                    var dw = Math.Min(g.MeasureString(text, dev).Width + 2, l.Seek.Width - 200 * s);
                    var di = dev.Height * 0.9f;
                    var dx = l.Seek.X + (l.Seek.Width - dw - di - 6 * s) / 2;
                    DrawGlyph(g, Glyph.Devices, new RectangleF(dx, ty + (dev.Height - di) / 2, di, di), Accent);
                    DrawText(g, text, dev, Accent, new RectangleF(dx + di + 6 * s, ty, dw, dev.Height + 2));
                }
            }
        }

        // Controles: aleatório e repetir ficam verdes (com o pontinho embaixo) quando ligados, como no Spotify.
        DrawToggle(g, view.Repeat == "track" ? Glyph.RepeatOne : Glyph.Repeat, l.Repeat, pressed == Hit.Repeat,
            view.Repeat is "context" or "track", view.Connected, s);
        DrawToggle(g, Glyph.Shuffle, l.Shuffle, pressed == Hit.Shuffle, view.Shuffle == true, view.Connected, s);
        DrawPressed(g, l.Prev, pressed == Hit.Prev, s);
        DrawGlyph(g, Glyph.Previous, l.Prev, Text);
        DrawPressed(g, l.Next, pressed == Hit.Next, s);
        DrawGlyph(g, Glyph.Next, l.Next, Text);
        using (var white = new SolidBrush(pressed == Hit.Play ? Color.FromArgb(200, 200, 200) : Color.FromArgb(242, 242, 242)))
            g.FillEllipse(white, l.Play);
        var inner = l.Play;
        inner.Inflate(-l.Play.Width * 0.32f, -l.Play.Height * 0.32f);
        if (!np.IsPlaying)
            inner.Offset(l.Play.Width * 0.03f, 0);
        DrawGlyph(g, np.IsPlaying ? Glyph.Pause : Glyph.Play, inner, Color.FromArgb(18, 18, 18));

        // Volume do Spotify no mixer do Windows.
        var volume = view.Volume;
        var hasVolume = volume.Level is not null;
        var volColor = hasVolume ? Text : Dim;
        DrawPressed(g, l.VolumeIcon, pressed == Hit.VolumeIcon, s);
        DrawGlyph(g, volume.Muted || volume.Level == 0 ? Glyph.SpeakerMuted : Glyph.Speaker, l.VolumeIcon, volColor);
        var level = volume.Muted ? 0f : volume.Level ?? 0f;
        if (hasVolume)
            DrawSlider(g, l.VolumeBar, level, 6.5f * s, pressed == Hit.VolumeBar);
        else
            using (var track = new SolidBrush(Color.FromArgb(50, 255, 255, 255)))
                FillRound(g, track, l.VolumeBar, l.VolumeBar.Height / 2);
        using var vol = Font(theme, 11.5f * s);
        var number = hasVolume ? ((int)Math.Round(level * 100)).ToString() : "–";
        DrawText(g, number, vol, hasVolume ? Muted : volColor, l.VolumeText, vcenter: true, right: true);

        var toastArea = l.Wide ? l.Text : RectangleF.FromLTRB(0, l.Art.Bottom - 40 * s, w, l.Seek.Top - 4 * s);
        DrawToast(g, theme, view.Toast, toastArea, s);
    }

    // ------------------------------------------------------------------ Letra

    private static void DrawLyrics(Graphics g, WidgetTheme theme, RectangleF area, PlayerView view, float s)
    {
        if (area.Height < 10 || area.Width < 20)
            return;
        var lyrics = view.Lyrics;
        using var current = Font(theme, 17 * s, bold: true);
        using var other = Font(theme, 15 * s);
        if (lyrics is null || lyrics.Loading || !lyrics.Found || lyrics.Lines.Count == 0)
        {
            var message = lyrics is null || lyrics.Loading ? "Buscando a letra..." :
                lyrics.Instrumental ? "♪  Instrumental" : "Letra não encontrada";
            DrawText(g, message, other, Muted, area, center: true, vcenter: true);
            return;
        }

        var lines = lyrics.Lines;
        var np = view.Np;
        var pos = np.PositionNow(view.Now);
        int index;
        if (lyrics.Synced)
        {
            index = -1;
            for (var i = 0; i < lines.Count; i++)
                if (lines[i].At is { } at && at <= pos + TimeSpan.FromMilliseconds(250))
                    index = i;
        }
        else
        {
            index = np.Duration > TimeSpan.Zero ? (int)(lines.Count * Math.Clamp(pos / np.Duration, 0, 0.999)) : 0;
        }

        var lineHeight = other.Height * 1.35f;
        var visible = Math.Max(1, (int)(area.Height / lineHeight));
        var focus = Math.Max(0, index);
        var first = Math.Clamp(focus - (visible - 1) / 2, 0, Math.Max(0, lines.Count - visible));
        var state = g.Save();
        g.SetClip(area);
        var y = area.Y + Math.Max(0, (area.Height - Math.Min(visible, lines.Count) * lineHeight) / 2);
        for (var i = first; i < Math.Min(lines.Count, first + visible); i++)
        {
            var text = string.IsNullOrWhiteSpace(lines[i].Text) ? "♪" : lines[i].Text;
            var isCurrent = i == index;
            var color = isCurrent ? Text : i < index ? Color.FromArgb(120, 255, 255, 255) : Color.FromArgb(160, 255, 255, 255);
            DrawText(g, text, isCurrent ? current : other, color, new RectangleF(area.X, y, area.Width, lineHeight), vcenter: true);
            y += lineHeight;
        }
        g.Restore(state);
    }

    /// <summary>Widget só de letra: fundo da cor da capa, música no alto (se couber) e a letra andando no meio.</summary>
    public static WidgetFrame RenderLyricsWidget(PixelSize size, WidgetTheme theme, NowPlaying np, DateTimeOffset now, LyricsResult? lyrics, bool fullscreen)
    {
        using var bmp = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb);
        using var g = Setup(bmp);
        var w = size.Width;
        var h = size.Height;
        var tint = np.Tint ?? Color.FromArgb(40, 40, 48);
        using (var bg = new LinearGradientBrush(new Rectangle(0, 0, w, h), Color.FromArgb(255, tint.R * 6 / 10, tint.G * 6 / 10, tint.B * 6 / 10),
                   Color.FromArgb(18, 18, 20), 90f))
            g.FillRectangle(bg, 0, 0, w, h);
        var s = Math.Clamp(Math.Min(w / 402f, h / 200f), 0.55f, 2.4f);
        if (!np.HasSession)
        {
            using var f = Font(theme, 15 * s);
            DrawGlyph(g, Glyph.Lyrics, new RectangleF(w / 2f - 16 * s, h / 2f - 34 * s, 32 * s, 32 * s), Muted);
            DrawText(g, "Nada tocando no Spotify", f, Muted, new RectangleF(0, h / 2f + 4 * s, w, f.Height * 1.4f), center: true);
            return ToFrame(bmp);
        }
        var pad = 12 * s;
        var top = pad;
        if (h >= 130 * Math.Max(1, s) && h > 120)
        {
            // Cabeçalho: capa pequena, música e artista
            var art = 34 * s;
            if (np.Art is { } image)
                DrawArt(g, image, new Rectangle((int)pad, (int)pad, (int)art, (int)art), (int)(5 * s));
            else
                DrawGlyph(g, Glyph.Note, new RectangleF(pad, pad, art, art), Muted);
            using var tf = Font(theme, 13 * s, bold: true);
            using var af = Font(theme, 11 * s);
            var tx = pad + art + 9 * s;
            DrawText(g, np.Title, tf, Text, new RectangleF(tx, pad + art / 2 - tf.Height + 1, w - tx - pad, tf.Height + 2));
            DrawText(g, np.Artist, af, Muted, new RectangleF(tx, pad + art / 2 + 1, w - tx - pad, af.Height + 2));
            top = pad + art + 8 * s;
        }
        var view = new PlayerView(np, now, default, Hit.None, true, lyrics, null, true, fullscreen, null, -1, null);
        DrawLyrics(g, theme, RectangleF.FromLTRB(pad, top, w - pad, h - pad * 0.6f), view, s * 1.15f);
        return ToFrame(bmp);
    }

    // ------------------------------------------------------------------ Listas (playlists, dispositivos, fila)

    private static void DrawList(Graphics g, WidgetTheme theme, PixelSize size, OverlayState overlay, int pressedRow, Hit pressed)
    {
        var l = ListLayout.For(size);
        var s = l.Scale;
        using (var bg = new LinearGradientBrush(new Rectangle(0, 0, size.Width, size.Height), Color.FromArgb(34, 30, 40), Color.FromArgb(14, 14, 16), 60f))
            g.FillRectangle(bg, 0, 0, size.Width, size.Height);

        using var titleFont = Font(theme, 22 * s, bold: true);
        using var subFont = Font(theme, 13 * s);
        DrawText(g, overlay.Title, titleFont, Text, l.Title with { Height = titleFont.Height + 2 });
        DrawText(g, overlay.Subtitle, subFont, Muted, new RectangleF(l.Title.X, l.Title.Y + titleFont.Height, l.Title.Width, subFont.Height + 2));
        DrawIcon(g, Glyph.Close, l.Close, pressed == Hit.ListClose, Text, s);

        using var rowFont = Font(theme, 16 * s, bold: true);
        using var countFont = Font(theme, 12.5f * s);
        var body = RectangleF.FromLTRB(l.Rows[0].X, l.Rows[0].Y, size.Width - l.Rows[0].X, l.Prev.Top);
        if (overlay.Error is { } error)
        {
            DrawText(g, error, rowFont, Muted, body, center: true, vcenter: true, wrap: true);
            return;
        }
        if (overlay.Items is not { } items)
        {
            DrawText(g, "Carregando...", rowFont, Muted, body, center: true, vcenter: true);
            return;
        }
        if (items.Count == 0)
        {
            var empty = overlay.Kind switch
            {
                OverlayKind.Devices => "Nenhum aparelho com o Spotify aberto agora.",
                OverlayKind.Queue => "A fila está vazia.",
                OverlayKind.Browse => "Nada para mostrar aqui.",
                _ => "Você não tem playlists onde dá para adicionar música.",
            };
            DrawText(g, empty, rowFont, Muted, body, center: true, vcenter: true, wrap: true);
            return;
        }

        var start = overlay.Page * l.PerPage;
        using var rowBrush = new SolidBrush(Color.FromArgb(40, 255, 255, 255));
        using var activeBrush = new SolidBrush(Color.FromArgb(46, 30, 215, 96));
        using var pressedBrush = new SolidBrush(Color.FromArgb(90, 30, 215, 96));
        for (var i = 0; i < l.PerPage && start + i < items.Count; i++)
        {
            var item = items[start + i];
            var r = l.Rows[i];
            FillRound(g, i == pressedRow ? pressedBrush : item.Active ? activeBrush : rowBrush, r, 10 * s);
            var thumb = r.Height - 16 * s;
            var box = new RectangleF(r.X + 8 * s, r.Y + 8 * s, thumb, thumb);
            if (item.Kind == "playall")
            {
                DrawPlayBadge(g, box, false, false); // bolinha verde do Spotify
            }
            else if (ImageCache.Shared.Get(item.ImageUrl) is { } image)
            {
                DrawArt(g, image, Rectangle.Round(box), (int)(6 * s));
            }
            else
            {
                using (var holder = new SolidBrush(Color.FromArgb(60, 255, 255, 255)))
                    FillRound(g, holder, box, 6 * s);
                var glyph = overlay.Kind == OverlayKind.Devices ? DeviceGlyph(item.Kind) : item.Kind switch
                {
                    "playall" => Glyph.Play,
                    "back" => Glyph.ChevronLeft,
                    _ => Glyph.Note,
                };
                var gi = box;
                gi.Inflate(-thumb * 0.24f, -thumb * 0.24f);
                DrawGlyph(g, glyph, gi, item.Active ? Accent : Muted);
            }
            var tx = box.Right + 12 * s;
            var tw = r.Right - tx - 12 * s;
            var ty = r.Y + (r.Height - rowFont.Height - countFont.Height) / 2;
            if (item.Kind is "album" or "playlist")
            {
                // Abre outra lista: seta à direita, como no Spotify.
                var cs = r.Height * 0.32f;
                DrawGlyph(g, Glyph.ChevronRight, new RectangleF(r.Right - cs - 12 * s, r.Y + (r.Height - cs) / 2, cs, cs), Muted);
                tw -= cs + 10 * s;
            }
            DrawText(g, item.Title, rowFont, item.Active || item.Kind == "playall" ? Accent : item.Kind == "history" ? Color.FromArgb(185, 185, 185) : Text, new RectangleF(tx, ty, tw, rowFont.Height + 2));
            DrawText(g, item.Subtitle, countFont, Muted, new RectangleF(tx, ty + rowFont.Height, tw, countFont.Height + 2));
        }

        var pages = (items.Count + l.PerPage - 1) / l.PerPage;
        if (pages > 1)
        {
            using var navFont = Font(theme, 15 * s, bold: true);
            DrawNav(g, l.Prev, "Anterior", Glyph.ChevronLeft, navFont, overlay.Page > 0, pressed == Hit.ListPrev, s, left: true);
            DrawNav(g, l.Next, "Próxima", Glyph.ChevronRight, navFont, overlay.Page < pages - 1, pressed == Hit.ListNext, s, left: false);
            DrawText(g, $"Página {overlay.Page + 1} de {pages}", countFont, Muted, l.PageText, center: true, vcenter: true);
        }
    }

    /// <summary>
    /// Card "onde está tocando": ícone do aparelho em verde (como o Spotify mostra quando toca fora do app), "Tocando
    /// em" e o nome. <paramref name="name"/> <c>null</c> = sem conta; vazio = nada tocando.
    /// </summary>
    public static WidgetFrame RenderDeviceCard(PixelSize size, WidgetTheme theme, string? kind, string? name, bool playing, bool pressed,
        string? toast = null)
    {
        using var bmp = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb);
        using var g = Setup(bmp);
        var w = size.Width;
        var h = size.Height;
        g.Clear(pressed ? Color.FromArgb(48, 48, 48) : Card);
        var active = !string.IsNullOrEmpty(name);
        var glyph = active ? DeviceGlyph(kind) : Glyph.Devices;
        var color = active ? Accent : Text;
        var (label, detail) = name switch
        {
            null => ("Aparelhos", "Conecte a conta"),
            "" => ("Aparelhos", "Toque para escolher"),
            _ => (name, playing ? "Tocando agora" : "Pausado aqui"),
        };
        var s = Math.Max(0.5f, h / 143f);
        if (h < 100)
        {
            var icon = h * 0.5f;
            DrawGlyph(g, glyph, new RectangleF((w - icon) / 2, (h - icon) / 2, icon, icon), color);
        }
        else if (w >= h * 1.8f)
        {
            var icon = h * 0.42f;
            DrawGlyph(g, glyph, new RectangleF(h * 0.2f, (h - icon) / 2, icon, icon), color);
            using var small = Font(theme, h * 0.085f, bold: true);
            using var big = Font(theme, h * 0.13f, bold: true);
            using var f2 = Font(theme, h * 0.09f);
            var x = h * 0.32f + icon;
            var y = (h - small.Height - big.Height - f2.Height) / 2;
            DrawText(g, active ? "TOCANDO EM" : "SPOTIFY CONNECT", small, active ? Accent : Muted, new RectangleF(x, y, w - x - 8, small.Height + 2));
            DrawText(g, label, big, Text, new RectangleF(x, y + small.Height, w - x - 8, big.Height + 2));
            DrawText(g, detail, f2, Muted, new RectangleF(x, y + small.Height + big.Height, w - x - 8, f2.Height + 2));
        }
        else
        {
            var icon = h * 0.34f;
            DrawGlyph(g, glyph, new RectangleF((w - icon) / 2, h * 0.13f, icon, icon), color);
            using var f1 = Font(theme, h * 0.115f, bold: true);
            using var f2 = Font(theme, h * 0.085f);
            var y = h * 0.13f + icon + h * 0.08f;
            DrawText(g, label, f1, Text, new RectangleF(6, y, w - 12, f1.Height + 2), center: true);
            DrawText(g, detail, f2, active ? Accent : Muted, new RectangleF(6, y + f1.Height, w - 12, f2.Height + 2), center: true);
        }
        DrawToast(g, theme, toast, new RectangleF(0, h * 0.6f, w, h * 0.3f), s);
        return ToFrame(bmp);
    }

    public static Glyph DeviceGlyph(string? kind) => kind switch
    {
        "local" or "Computer" => Glyph.Computer,
        "Smartphone" or "Tablet" => Glyph.Phone,
        "TV" or "CastVideo" or "GameConsole" or "STB" => Glyph.Tv,
        "Speaker" or "AVR" or "AudioDongle" or "CastAudio" => Glyph.SpeakerBox,
        _ => Glyph.Devices,
    };

    /// <summary>Aleatório/repetir: verde com pontinho quando ligado, branco quando desligado, apagado sem conta.</summary>
    private static void DrawToggle(Graphics g, Glyph glyph, RectangleF r, bool pressed, bool on, bool enabled, float s)
    {
        DrawPressed(g, r, pressed, s * 0.8f);
        var color = !enabled ? Dim : on ? Accent : Color.FromArgb(200, 200, 200);
        DrawGlyph(g, glyph, r, color);
        if (on && enabled)
        {
            var d = Math.Max(3, 4 * s);
            using var dot = new SolidBrush(Accent);
            g.FillEllipse(dot, r.X + r.Width / 2 - d / 2, r.Bottom + 3 * s, d, d);
        }
    }

    // ------------------------------------------------------------------ Atalho (playlist, artista, álbum)

    /// <summary>Onde fica o botão verde de tocar no atalho (o toque nele toca/pausa; no resto abre a lista).</summary>
    public static RectangleF ShortcutPlayRect(PixelSize size)
    {
        float w = size.Width, h = size.Height;
        var s = Math.Min(w, h) / 143f;
        if (w >= h * 1.8f)
            return new RectangleF(w - 40 * s - 10 * s, (h - 40 * s) / 2, 40 * s, 40 * s);
        if (h < 100)
        {
            var b = Math.Min(w, h) * 0.38f;
            return new RectangleF(w - b - 4, h - b - 4, b, b);
        }
        return new RectangleF(w - 34 * s - 10 * s, h - 34 * s - 10 * s, 34 * s, 34 * s);
    }

    public static WidgetFrame RenderShortcut(PixelSize size, WidgetTheme theme, string? title, string? subtitle, Bitmap? image,
        bool playingThis, bool pausedThis, bool pressed, string? toast)
    {
        using var bmp = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb);
        using var g = Setup(bmp);
        var w = size.Width;
        var h = size.Height;
        g.Clear(Card);
        var s = Math.Min(w, h) / 143f;
        var mini = h < 100;

        if (title is null)
        {
            var icon = Math.Min(w, h) * (mini ? 0.42f : 0.3f);
            DrawGlyph(g, Glyph.Plus, new RectangleF((w - icon) / 2, mini ? (h - icon) / 2 : h * 0.2f, icon, icon), Muted);
            if (!mini)
            {
                using var f = Font(theme, Math.Max(10, 12 * s), bold: true);
                DrawText(g, "Escolha nas configurações do widget", f, Muted, new RectangleF(8, h * 0.58f, w - 16, h * 0.4f), center: true, wrap: true);
            }
            return ToFrame(bmp);
        }

        var wide = w >= h * 1.8f;
        RectangleF artBox;
        if (wide)
        {
            var pad = 8 * s;
            artBox = new RectangleF(pad, pad, h - pad * 2, h - pad * 2);
        }
        else
        {
            artBox = new RectangleF(0, 0, w, h);
        }

        if (wide)
        {
            DrawArt(g, image, Rectangle.Round(artBox), (int)(8 * s));
            using var tf = Font(theme, 16 * s, bold: true);
            using var sf = Font(theme, 12 * s);
            var tx = artBox.Right + 10 * s;
            var btn = 40 * s;
            var tw = w - tx - btn - 18 * s;
            // (mesma conta de ShortcutPlayRect)
            var ty = (h - tf.Height - sf.Height) / 2;
            DrawText(g, title, tf, playingThis ? Accent : Text, new RectangleF(tx, ty, tw, tf.Height + 2));
            DrawText(g, subtitle ?? "", sf, Muted, new RectangleF(tx, ty + tf.Height, tw, sf.Height + 2));
            DrawPlayBadge(g, new RectangleF(w - btn - 10 * s, (h - btn) / 2, btn, btn), playingThis && !pausedThis, pressed);
        }
        else
        {
            if (image is not null)
            {
                lock (image)
                    g.DrawImage(image, new Rectangle((int)((w - Math.Max(w, h)) / 2f), (int)((h - Math.Max(w, h)) / 2f), Math.Max(w, h), Math.Max(w, h)));
            }
            else
            {
                var icon = Math.Min(w, h) * 0.36f;
                DrawGlyph(g, Glyph.Note, new RectangleF((w - icon) / 2, (h - icon) / 2 - h * 0.08f, icon, icon), Muted);
            }
            var btn = mini ? Math.Min(w, h) * 0.38f : 34 * s;
            if (!mini)
            {
                using var shade = new LinearGradientBrush(new Rectangle(0, 0, w, h), Color.FromArgb(0, 0, 0, 0), Color.FromArgb(220, 0, 0, 0), LinearGradientMode.Vertical);
                g.FillRectangle(shade, 0, h * 0.35f, w, h * 0.65f);
                using var tf = Font(theme, 15 * s, bold: true);
                using var sf = Font(theme, 11.5f * s);
                var tw = w - 20 * s - btn - 8 * s;
                var y = h - 10 * s - sf.Height - tf.Height;
                DrawText(g, title, tf, playingThis ? Accent : Text, new RectangleF(10 * s, y, tw, tf.Height + 2));
                DrawText(g, subtitle ?? "", sf, Color.FromArgb(220, 220, 220), new RectangleF(10 * s, y + tf.Height, tw, sf.Height + 2));
                DrawPlayBadge(g, new RectangleF(w - btn - 10 * s, h - btn - 10 * s, btn, btn), playingThis && !pausedThis, pressed);
            }
            else
            {
                DrawPlayBadge(g, new RectangleF(w - btn - 4, h - btn - 4, btn, btn), playingThis && !pausedThis, pressed);
            }
            if (playingThis)
                using (var border = new Pen(Accent, Math.Max(2, 3 * s)))
                    g.DrawRectangle(border, 1, 1, w - 3, h - 3);
        }
        DrawToast(g, theme, toast, new RectangleF(0, h * 0.3f, w, h * 0.4f), Math.Max(0.6f, s));
        return ToFrame(bmp);
    }

    private static void DrawPlayBadge(Graphics g, RectangleF r, bool playing, bool pressed)
    {
        using (var green = new SolidBrush(pressed ? Color.FromArgb(25, 170, 75) : Accent))
            g.FillEllipse(green, r);
        var inner = r;
        inner.Inflate(-r.Width * 0.3f, -r.Height * 0.3f);
        if (!playing)
            inner.Offset(r.Width * 0.03f, 0);
        DrawGlyph(g, playing ? Glyph.Pause : Glyph.Play, inner, Color.FromArgb(18, 18, 18));
    }

    // ------------------------------------------------------------------ QR Code

    /// <summary>QR em fundo branco (os celulares leem melhor) com o texto embaixo ou ao lado.</summary>
    public static WidgetFrame RenderQr(PixelSize size, WidgetTheme theme, bool[,]? modules, string title, string? subtitle, Bitmap? art)
    {
        using var bmp = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb);
        using var g = Setup(bmp);
        var w = size.Width;
        var h = size.Height;
        g.Clear(Card);
        var s = Math.Min(w, h) / 143f;
        var wide = w >= h * 1.5f;
        var mini = h < 100;

        RectangleF qrBox;
        RectangleF textBox;
        if (mini)
        {
            var side = Math.Min(w, h) - 6;
            qrBox = new RectangleF((w - side) / 2, (h - side) / 2, side, side);
            textBox = RectangleF.Empty;
        }
        else if (wide)
        {
            var side = h - 16 * s;
            qrBox = new RectangleF(8 * s, 8 * s, side, side);
            textBox = RectangleF.FromLTRB(qrBox.Right + 14 * s, 8 * s, w - 10 * s, h - 8 * s);
        }
        else
        {
            using var probe = Font(theme, 13 * s, bold: true);
            var textH = probe.Height * 2.2f;
            var side = Math.Min(w - 16 * s, h - textH - 16 * s);
            qrBox = new RectangleF((w - side) / 2, 8 * s, side, side);
            textBox = RectangleF.FromLTRB(8 * s, qrBox.Bottom + 4 * s, w - 8 * s, h - 4 * s);
        }

        using (var white = new SolidBrush(Color.White))
            FillRound(g, white, qrBox, 8 * s);
        if (modules is null)
        {
            var icon = qrBox.Width * 0.4f;
            DrawGlyph(g, Glyph.Qr, new RectangleF(qrBox.X + (qrBox.Width - icon) / 2, qrBox.Y + (qrBox.Height - icon) / 2, icon, icon), Dim);
        }
        else
        {
            var n = modules.GetLength(0);
            var quiet = 2;
            var cell = (float)Math.Floor(qrBox.Width / (n + quiet * 2) * 4) / 4;
            var drawn = cell * n;
            var ox = qrBox.X + (qrBox.Width - drawn) / 2;
            var oy = qrBox.Y + (qrBox.Height - drawn) / 2;
            var old = g.SmoothingMode;
            g.SmoothingMode = SmoothingMode.None;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            using var black = new SolidBrush(Color.Black);
            for (var y = 0; y < n; y++)
                for (var x = 0; x < n; x++)
                    if (modules[y, x])
                        g.FillRectangle(black, ox + x * cell, oy + y * cell, cell + 0.5f, cell + 0.5f);
            g.SmoothingMode = old;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            // Capa pequena no meio (o QR tem correção de erro alta para aguentar).
            if (art is not null && n >= 25)
            {
                var side = drawn * 0.2f;
                var c = new RectangleF(ox + (drawn - side) / 2, oy + (drawn - side) / 2, side, side);
                using (var white = new SolidBrush(Color.White))
                    FillRound(g, white, RectangleF.Inflate(c, cell, cell), cell * 1.5f);
                DrawArt(g, art, Rectangle.Round(c), (int)(cell * 1.2f));
            }
        }

        if (!textBox.IsEmpty)
        {
            using var tf = Font(theme, (wide ? 16 : 13) * s, bold: true);
            using var sf = Font(theme, (wide ? 12.5f : 11) * s);
            if (wide)
            {
                var th = Math.Min(g.MeasureString(title, tf, (int)textBox.Width).Height, tf.Height * 2);
                var sh = Math.Min(g.MeasureString(subtitle ?? "", sf, (int)textBox.Width).Height, sf.Height * 2);
                var ty = textBox.Y + (textBox.Height - th - sh) / 2;
                DrawText(g, title, tf, Text, new RectangleF(textBox.X, ty, textBox.Width, th + 1), wrap: true);
                DrawText(g, subtitle ?? "", sf, Muted, new RectangleF(textBox.X, ty + th, textBox.Width, sh + 1), wrap: true);
            }
            else
            {
                DrawText(g, title, tf, Text, new RectangleF(textBox.X, textBox.Y, textBox.Width, tf.Height + 2), center: true);
                DrawText(g, subtitle ?? "", sf, Muted, new RectangleF(textBox.X, textBox.Y + tf.Height, textBox.Width, sf.Height + 2), center: true);
            }
        }
        return ToFrame(bmp);
    }

    private static void DrawNav(Graphics g, RectangleF r, string text, Glyph glyph, Font font, bool enabled, bool pressed, float s, bool left)
    {
        using (var brush = new SolidBrush(pressed ? Color.FromArgb(80, 255, 255, 255) : Color.FromArgb(enabled ? 40 : 15, 255, 255, 255)))
            FillRound(g, brush, r, r.Height / 2);
        var color = enabled ? Text : Dim;
        var icon = r.Height * 0.32f;
        var iy = r.Y + (r.Height - icon) / 2;
        if (left)
        {
            DrawGlyph(g, glyph, new RectangleF(r.X + 16 * s, iy, icon, icon), color);
            DrawText(g, text, font, color, RectangleF.FromLTRB(r.X + 22 * s + icon, r.Y, r.Right - 8 * s, r.Bottom), vcenter: true);
        }
        else
        {
            DrawGlyph(g, glyph, new RectangleF(r.Right - 16 * s - icon, iy, icon, icon), color);
            DrawText(g, text, font, color, RectangleF.FromLTRB(r.X + 8 * s, r.Y, r.Right - 22 * s - icon, r.Bottom), vcenter: true, right: true);
        }
    }

    // ------------------------------------------------------------------ Peças do player

    private static void DrawToast(Graphics g, WidgetTheme theme, string? toast, RectangleF area, float s)
    {
        if (string.IsNullOrEmpty(toast) || area.Width < 40)
            return;
        using var font = Font(theme, 13 * s, bold: true);
        var size = g.MeasureString(toast, font);
        var tw = Math.Min(area.Width - 12, size.Width + 28 * s);
        var th = font.Height + 14 * s;
        var r = new RectangleF(area.X + (area.Width - tw) / 2, area.Y + (area.Height - th) / 2, tw, th);
        using var brush = new SolidBrush(Color.FromArgb(235, 28, 28, 28));
        using var border = new Pen(Color.FromArgb(90, 30, 215, 96), Math.Max(1, 1.5f * s));
        using var path = RoundPath(r, th / 2);
        g.FillPath(brush, path);
        g.DrawPath(border, path);
        DrawText(g, toast, font, Text, r, center: true, vcenter: true);
    }

    private static void DrawIcon(Graphics g, Glyph glyph, RectangleF r, bool pressed, Color color, float s)
    {
        DrawPressed(g, r, pressed, s * 0.8f);
        DrawGlyph(g, glyph, r, color);
    }

    private static void DrawSlider(Graphics g, RectangleF bar, float frac, float knob, bool pressed)
    {
        using var track = new SolidBrush(Color.FromArgb(55, 255, 255, 255));
        using var fill = new SolidBrush(Color.FromArgb(242, 242, 242));
        FillRound(g, track, bar, bar.Height / 2);
        var fx = bar.X + bar.Width * Math.Clamp(frac, 0, 1);
        if (fx > bar.X + 1)
            FillRound(g, fill, RectangleF.FromLTRB(bar.X, bar.Y, fx, bar.Bottom), bar.Height / 2);
        var k = pressed ? knob * 1.35f : knob;
        var cy = bar.Y + bar.Height / 2;
        g.FillEllipse(fill, fx - k, cy - k, k * 2, k * 2);
    }

    private static void DrawPressed(Graphics g, RectangleF r, bool pressed, float s)
    {
        if (!pressed)
            return;
        var c = r;
        c.Inflate(9 * s, 9 * s);
        using var brush = new SolidBrush(Color.FromArgb(45, 255, 255, 255));
        g.FillEllipse(brush, c);
    }

    /// <summary>2x2 e menores: capa de fundo escurecida, título por cima.</summary>
    private static void DrawSquare(Graphics g, WidgetTheme theme, int w, int h, NowPlaying np, DateTimeOffset now)
    {
        if (np.Art is { } art)
        {
            var side = Math.Max(w, h);
            lock (art) // vários widgets desenham a mesma capa; o GDI+ não deixa usar um Bitmap em duas threads
                g.DrawImage(art, new Rectangle((w - side) / 2, (h - side) / 2, side, side));
            using var shade = new LinearGradientBrush(new Rectangle(0, 0, w, h), Color.FromArgb(70, 0, 0, 0), Color.FromArgb(225, 0, 0, 0), LinearGradientMode.Vertical);
            g.FillRectangle(shade, 0, 0, w, h);
        }

        var mini = h < 100;
        var icon = mini ? h * 0.34f : h * 0.16f;
        var iconBox = new RectangleF(w - icon - 6, 6, icon, icon);
        if (mini)
            iconBox = new RectangleF((w - icon) / 2, (h - icon) / 2 - 4, icon, icon);
        DrawGlyph(g, np.IsPlaying ? Glyph.Pause : Glyph.Play, iconBox, np.IsPlaying ? Accent : Text);

        if (!mini)
        {
            using var title = Font(theme, h * 0.12f, bold: true);
            using var artist = Font(theme, h * 0.09f);
            var y = h - 10 - artist.Height - title.Height;
            DrawText(g, Fallback(np.Title, "Sem título"), title, Text, new RectangleF(8, y, w - 16, title.Height + 2));
            DrawText(g, np.Artist, artist, Muted, new RectangleF(8, y + title.Height, w - 16, artist.Height + 2));
        }

        if (np.Duration > TimeSpan.Zero)
        {
            var frac = (float)(np.PositionNow(now) / np.Duration);
            using var trackBrush = new SolidBrush(Color.FromArgb(120, 255, 255, 255));
            using var fill = new SolidBrush(Accent);
            g.FillRectangle(trackBrush, 0, h - 4, w, 4);
            g.FillRectangle(fill, 0, h - 4, w * Math.Clamp(frac, 0, 1), 4);
        }
    }

    // ------------------------------------------------------------------ Botões

    public static WidgetFrame RenderButton(PixelSize size, WidgetTheme theme, Glyph glyph, string label, string? detail, bool active)
    {
        using var bmp = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb);
        using var g = Setup(bmp);
        var w = size.Width;
        var h = size.Height;
        g.Clear(active ? Color.FromArgb(22, 60, 36) : Card);

        var mini = h < 100;
        var wide = w >= h * 1.8;
        if (mini)
        {
            var s = h * 0.5f;
            DrawGlyph(g, glyph, new RectangleF((w - s) / 2, (h - s) / 2, s, s), active ? Accent : Text);
            return ToFrame(bmp);
        }

        using var f1 = Font(theme, h * 0.12f, bold: true);
        using var f2 = Font(theme, h * 0.09f);
        if (wide)
        {
            var s = h * 0.42f;
            DrawGlyph(g, glyph, new RectangleF(h * 0.2f, (h - s) / 2, s, s), active ? Accent : Text);
            var x = h * 0.3f + s;
            var y = (h - f1.Height - (detail is null ? 0 : f2.Height)) / 2;
            DrawText(g, label, f1, Text, new RectangleF(x, y, w - x - 8, f1.Height + 2));
            if (detail is not null)
                DrawText(g, detail, f2, Muted, new RectangleF(x, y + f1.Height, w - x - 8, f2.Height + 2));
        }
        else
        {
            var s = h * 0.36f;
            DrawGlyph(g, glyph, new RectangleF((w - s) / 2, h * 0.14f, s, s), active ? Accent : Text);
            var y = h * 0.14f + s + h * 0.07f;
            DrawText(g, label, f1, Text, new RectangleF(6, y, w - 12, f1.Height + 2), center: true);
            if (detail is not null)
                DrawText(g, detail, f2, Muted, new RectangleF(6, y + f1.Height, w - 12, f2.Height + 2), center: true);
        }
        return ToFrame(bmp);
    }

    // ------------------------------------------------------------------ Ícones

    public static void DrawGlyph(Graphics g, Glyph glyph, RectangleF r, Color color)
    {
        using var brush = new SolidBrush(color);
        var x = r.X;
        var y = r.Y;
        var s = Math.Min(r.Width, r.Height);
        using var pen = new Pen(color, Math.Max(1.6f, s * 0.1f)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        switch (glyph)
        {
            case Glyph.Play:
                g.FillPolygon(brush, [new PointF(x + s * 0.2f, y), new PointF(x + s * 0.95f, y + s / 2), new PointF(x + s * 0.2f, y + s)]);
                break;
            case Glyph.Pause:
                FillRound(g, brush, new RectangleF(x + s * 0.15f, y, s * 0.25f, s), s * 0.06f);
                FillRound(g, brush, new RectangleF(x + s * 0.6f, y, s * 0.25f, s), s * 0.06f);
                break;
            case Glyph.Next:
                g.FillPolygon(brush, [new PointF(x + s * 0.08f, y + s * 0.08f), new PointF(x + s * 0.72f, y + s / 2), new PointF(x + s * 0.08f, y + s * 0.92f)]);
                FillRound(g, brush, new RectangleF(x + s * 0.74f, y + s * 0.08f, s * 0.16f, s * 0.84f), s * 0.04f);
                break;
            case Glyph.Previous:
                g.FillPolygon(brush, [new PointF(x + s * 0.92f, y + s * 0.08f), new PointF(x + s * 0.28f, y + s / 2), new PointF(x + s * 0.92f, y + s * 0.92f)]);
                FillRound(g, brush, new RectangleF(x + s * 0.1f, y + s * 0.08f, s * 0.16f, s * 0.84f), s * 0.04f);
                break;
            case Glyph.Note:
                g.FillEllipse(brush, x + s * 0.08f, y + s * 0.66f, s * 0.36f, s * 0.3f);
                g.FillEllipse(brush, x + s * 0.56f, y + s * 0.56f, s * 0.36f, s * 0.3f);
                g.FillRectangle(brush, x + s * 0.36f, y + s * 0.12f, s * 0.08f, s * 0.7f);
                g.FillRectangle(brush, x + s * 0.84f, y + s * 0.02f, s * 0.08f, s * 0.7f);
                g.FillPolygon(brush, [new PointF(x + s * 0.36f, y + s * 0.12f), new PointF(x + s * 0.92f, y + s * 0.02f), new PointF(x + s * 0.92f, y + s * 0.18f), new PointF(x + s * 0.36f, y + s * 0.28f)]);
                break;
            case Glyph.Speaker:
            case Glyph.SpeakerMuted:
                g.FillRectangle(brush, x, y + s * 0.34f, s * 0.22f, s * 0.32f);
                g.FillPolygon(brush, [new PointF(x + s * 0.18f, y + s * 0.34f), new PointF(x + s * 0.5f, y + s * 0.08f), new PointF(x + s * 0.5f, y + s * 0.92f), new PointF(x + s * 0.18f, y + s * 0.66f)]);
                if (glyph == Glyph.Speaker)
                {
                    g.DrawArc(pen, x + s * 0.4f, y + s * 0.28f, s * 0.3f, s * 0.44f, -50, 100);
                    g.DrawArc(pen, x + s * 0.42f, y + s * 0.1f, s * 0.52f, s * 0.8f, -50, 100);
                }
                else
                {
                    g.DrawLine(pen, x + s * 0.64f, y + s * 0.34f, x + s * 0.94f, y + s * 0.66f);
                    g.DrawLine(pen, x + s * 0.94f, y + s * 0.34f, x + s * 0.64f, y + s * 0.66f);
                }
                break;
            case Glyph.Heart:
                // Curtir como no Spotify atual: círculo com "+" (Adicionar às Músicas Curtidas).
                g.DrawEllipse(pen, x + s * 0.06f, y + s * 0.06f, s * 0.88f, s * 0.88f);
                g.DrawLine(pen, x + s * 0.5f, y + s * 0.3f, x + s * 0.5f, y + s * 0.7f);
                g.DrawLine(pen, x + s * 0.3f, y + s * 0.5f, x + s * 0.7f, y + s * 0.5f);
                break;
            case Glyph.HeartFilled:
                // Já curtida: bolinha verde cheia com o check escuro.
                g.FillEllipse(brush, x + s * 0.02f, y + s * 0.02f, s * 0.96f, s * 0.96f);
                using (var check = new Pen(Background, Math.Max(1.6f, s * 0.11f)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                    g.DrawLines(check, [P(0.28f, 0.52f), P(0.44f, 0.67f), P(0.73f, 0.36f)]);
                break;
            case Glyph.Plus:
                // Adicionar à playlist: linhas da lista e um "+" (como no menu do Spotify).
                g.DrawLine(pen, x + s * 0.06f, y + s * 0.2f, x + s * 0.72f, y + s * 0.2f);
                g.DrawLine(pen, x + s * 0.06f, y + s * 0.45f, x + s * 0.5f, y + s * 0.45f);
                g.DrawLine(pen, x + s * 0.06f, y + s * 0.7f, x + s * 0.36f, y + s * 0.7f);
                g.DrawLine(pen, x + s * 0.74f, y + s * 0.46f, x + s * 0.74f, y + s * 0.94f);
                g.DrawLine(pen, x + s * 0.5f, y + s * 0.7f, x + s * 0.98f, y + s * 0.7f);
                break;
            case Glyph.Lyrics:
                // Microfone: cápsula, suporte em U, haste e base.
                using (var capsule = RoundPath(new RectangleF(x + s * 0.34f, y + s * 0.02f, s * 0.32f, s * 0.56f), s * 0.16f))
                    g.FillPath(brush, capsule);
                g.DrawArc(pen, x + s * 0.2f, y + s * 0.2f, s * 0.6f, s * 0.52f, 0, 180);
                g.DrawLine(pen, x + s * 0.5f, y + s * 0.72f, x + s * 0.5f, y + s * 0.92f);
                g.DrawLine(pen, x + s * 0.32f, y + s * 0.94f, x + s * 0.68f, y + s * 0.94f);
                break;
            case Glyph.Expand:
                Corners(g, pen, x, y, s, outward: true);
                break;
            case Glyph.Collapse:
                Corners(g, pen, x, y, s, outward: false);
                break;
            case Glyph.Close:
                g.DrawLine(pen, x + s * 0.2f, y + s * 0.2f, x + s * 0.8f, y + s * 0.8f);
                g.DrawLine(pen, x + s * 0.8f, y + s * 0.2f, x + s * 0.2f, y + s * 0.8f);
                break;
            case Glyph.ChevronLeft:
                g.DrawLines(pen, [new PointF(x + s * 0.65f, y + s * 0.1f), new PointF(x + s * 0.3f, y + s * 0.5f), new PointF(x + s * 0.65f, y + s * 0.9f)]);
                break;
            case Glyph.ChevronRight:
                g.DrawLines(pen, [new PointF(x + s * 0.35f, y + s * 0.1f), new PointF(x + s * 0.7f, y + s * 0.5f), new PointF(x + s * 0.35f, y + s * 0.9f)]);
                break;
            case Glyph.Shuffle:
                // Duas setas que se cruzam.
                g.DrawBezier(pen, P(0.04f, 0.26f), P(0.42f, 0.26f), P(0.5f, 0.74f), P(0.84f, 0.74f));
                g.DrawBezier(pen, P(0.04f, 0.74f), P(0.42f, 0.74f), P(0.5f, 0.26f), P(0.84f, 0.26f));
                Arrow(g, brush, P(0.98f, 0.26f), s, right: true);
                Arrow(g, brush, P(0.98f, 0.74f), s, right: true);
                break;
            case Glyph.Repeat:
            case Glyph.RepeatOne:
                // Retângulo arredondado aberto com seta, e o "1" no repetir uma.
                using (var loop = RoundPath(new RectangleF(x + s * 0.08f, y + s * 0.24f, s * 0.84f, s * 0.52f), s * 0.16f))
                    g.DrawPath(pen, loop);
                Arrow(g, brush, P(0.62f, 0.24f), s * 0.85f, right: true);
                Arrow(g, brush, P(0.38f, 0.76f), s * 0.85f, right: false);
                if (glyph == Glyph.RepeatOne)
                {
                    using var one = new Font("Segoe UI", Math.Max(6, s * 0.36f), FontStyle.Bold, GraphicsUnit.Pixel);
                    using var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                    g.DrawString("1", one, brush, new RectangleF(x, y + s * 0.26f, s, s * 0.5f), fmt);
                }
                break;
            case Glyph.Queue:
                g.DrawLine(pen, x + s * 0.06f, y + s * 0.2f, x + s * 0.7f, y + s * 0.2f);
                g.DrawLine(pen, x + s * 0.06f, y + s * 0.45f, x + s * 0.7f, y + s * 0.45f);
                g.DrawLine(pen, x + s * 0.06f, y + s * 0.7f, x + s * 0.44f, y + s * 0.7f);
                g.FillPolygon(brush, [P(0.6f, 0.58f), P(0.96f, 0.76f), P(0.6f, 0.94f)]);
                break;
            case Glyph.Devices:
                // "Conectar a um dispositivo" do Spotify: tela com uma caixinha de som na frente.
                using (var screen = RoundPath(new RectangleF(x + s * 0.02f, y + s * 0.1f, s * 0.66f, s * 0.5f), s * 0.06f))
                    g.DrawPath(pen, screen);
                g.DrawLine(pen, x + s * 0.18f, y + s * 0.82f, x + s * 0.5f, y + s * 0.82f);
                using (var box = RoundPath(new RectangleF(x + s * 0.64f, y + s * 0.34f, s * 0.34f, s * 0.6f), s * 0.07f))
                {
                    using var clear = new SolidBrush(Background);
                    g.FillPath(clear, box);
                    g.DrawPath(pen, box);
                }
                g.FillEllipse(brush, x + s * 0.75f, y + s * 0.66f, s * 0.12f, s * 0.12f);
                break;
            case Glyph.Computer:
                using (var screen = RoundPath(new RectangleF(x + s * 0.06f, y + s * 0.12f, s * 0.88f, s * 0.58f), s * 0.06f))
                    g.DrawPath(pen, screen);
                g.DrawLine(pen, x + s * 0.5f, y + s * 0.7f, x + s * 0.5f, y + s * 0.86f);
                g.DrawLine(pen, x + s * 0.28f, y + s * 0.88f, x + s * 0.72f, y + s * 0.88f);
                break;
            case Glyph.Phone:
                using (var phone = RoundPath(new RectangleF(x + s * 0.26f, y + s * 0.04f, s * 0.48f, s * 0.92f), s * 0.1f))
                    g.DrawPath(pen, phone);
                g.FillEllipse(brush, x + s * 0.45f, y + s * 0.78f, s * 0.1f, s * 0.1f);
                break;
            case Glyph.SpeakerBox:
                using (var box = RoundPath(new RectangleF(x + s * 0.2f, y + s * 0.04f, s * 0.6f, s * 0.92f), s * 0.1f))
                    g.DrawPath(pen, box);
                g.DrawEllipse(pen, x + s * 0.34f, y + s * 0.46f, s * 0.32f, s * 0.32f);
                g.FillEllipse(brush, x + s * 0.45f, y + s * 0.18f, s * 0.1f, s * 0.1f);
                break;
            case Glyph.Tv:
                using (var tv = RoundPath(new RectangleF(x + s * 0.04f, y + s * 0.16f, s * 0.92f, s * 0.6f), s * 0.06f))
                    g.DrawPath(pen, tv);
                g.DrawLine(pen, x + s * 0.3f, y + s * 0.9f, x + s * 0.7f, y + s * 0.9f);
                break;
            case Glyph.Qr:
                foreach (var (cx, cy) in new[] { (0.04f, 0.04f), (0.6f, 0.04f), (0.04f, 0.6f) })
                {
                    g.DrawRectangle(pen, x + s * cx, y + s * cy, s * 0.36f, s * 0.36f);
                    g.FillRectangle(brush, x + s * (cx + 0.12f), y + s * (cy + 0.12f), s * 0.12f, s * 0.12f);
                }
                g.FillRectangle(brush, x + s * 0.62f, y + s * 0.62f, s * 0.14f, s * 0.14f);
                g.FillRectangle(brush, x + s * 0.82f, y + s * 0.82f, s * 0.14f, s * 0.14f);
                g.FillRectangle(brush, x + s * 0.82f, y + s * 0.6f, s * 0.14f, s * 0.12f);
                break;
        }

        PointF P(float px, float py) => new(x + s * px, y + s * py);
    }

    private static void Arrow(Graphics g, Brush brush, PointF tip, float s, bool right)
    {
        var d = right ? -1 : 1;
        g.FillPolygon(brush, [tip, new PointF(tip.X + d * s * 0.2f, tip.Y - s * 0.14f), new PointF(tip.X + d * s * 0.2f, tip.Y + s * 0.14f)]);
    }

    private static GraphicsPath HeartPath(float x, float y, float s)
    {
        var path = new GraphicsPath();
        PointF P(float px, float py) => new(x + s * px, y + s * py);
        path.AddBezier(P(0.5f, 0.9f), P(0.1f, 0.62f), P(0.02f, 0.4f), P(0.08f, 0.26f));
        path.AddBezier(P(0.08f, 0.26f), P(0.16f, 0.06f), P(0.42f, 0.06f), P(0.5f, 0.27f));
        path.AddBezier(P(0.5f, 0.27f), P(0.58f, 0.06f), P(0.84f, 0.06f), P(0.92f, 0.26f));
        path.AddBezier(P(0.92f, 0.26f), P(0.98f, 0.4f), P(0.9f, 0.62f), P(0.5f, 0.9f));
        path.CloseFigure();
        return path;
    }

    private static void Corners(Graphics g, Pen pen, float x, float y, float s, bool outward)
    {
        var a = s * 0.08f;
        var b = s * 0.36f;
        var e = s * 0.92f;
        var m = s * 0.64f;
        if (outward)
        {
            g.DrawLines(pen, [new PointF(x + a, y + b), new PointF(x + a, y + a), new PointF(x + b, y + a)]);
            g.DrawLines(pen, [new PointF(x + m, y + a), new PointF(x + e, y + a), new PointF(x + e, y + b)]);
            g.DrawLines(pen, [new PointF(x + e, y + m), new PointF(x + e, y + e), new PointF(x + m, y + e)]);
            g.DrawLines(pen, [new PointF(x + b, y + e), new PointF(x + a, y + e), new PointF(x + a, y + m)]);
        }
        else
        {
            g.DrawLines(pen, [new PointF(x + a, y + b), new PointF(x + b, y + b), new PointF(x + b, y + a)]);
            g.DrawLines(pen, [new PointF(x + m, y + a), new PointF(x + m, y + b), new PointF(x + e, y + b)]);
            g.DrawLines(pen, [new PointF(x + e, y + m), new PointF(x + m, y + m), new PointF(x + m, y + e)]);
            g.DrawLines(pen, [new PointF(x + b, y + e), new PointF(x + b, y + m), new PointF(x + a, y + m)]);
        }
    }

    // ------------------------------------------------------------------ Utilidades

    private static void DrawArt(Graphics g, Bitmap? art, Rectangle box, int radius)
    {
        using var path = RoundPath(box, radius);
        if (art is null)
        {
            using var brush = new SolidBrush(Track);
            g.FillPath(brush, path);
            var s = box.Width * 0.4f;
            DrawGlyph(g, Glyph.Note, new RectangleF(box.X + (box.Width - s) / 2, box.Y + (box.Height - s) / 2, s, s), Muted);
            return;
        }
        var state = g.Save();
        g.SetClip(path);
        lock (art)
            g.DrawImage(art, box);
        g.Restore(state);
    }

    private static Graphics Setup(Bitmap bmp)
    {
        var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        return g;
    }

    private static Font Font(WidgetTheme theme, float px, bool bold = false)
    {
        var family = string.IsNullOrWhiteSpace(theme.PrimaryFontFamily) ? "Segoe UI" : theme.PrimaryFontFamily;
        try
        {
            return new Font(family, Math.Max(7, px), bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel);
        }
        catch (ArgumentException)
        {
            return new Font("Segoe UI", Math.Max(7, px), bold ? FontStyle.Bold : FontStyle.Regular, GraphicsUnit.Pixel);
        }
    }

    /// <summary>
    /// Tira emojis (💍, ❤️, 🔥...): a fonte do painel não tem, e o GDI+ desenha um quadradinho no lugar. Letras com acento,
    /// "·", "≠" e símbolos comuns ficam.
    /// </summary>
    internal static string StripEmoji(string text)
    {
        var plain = true;
        foreach (var c in text)
            if (char.IsSurrogate(c) || c is '\u200D' or '\uFE0F' || (c >= '\u2600' && c <= '\u27BF'))
            {
                plain = false;
                break;
            }
        if (plain)
            return text;
        var sb = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            var v = rune.Value;
            if (v >= 0x1F000 || v is 0x200D or 0xFE0F || (v >= 0x2600 && v <= 0x27BF) || (v >= 0x2B00 && v <= 0x2BFF))
                continue;
            sb.Append(rune.ToString());
        }
        return System.Text.RegularExpressions.Regex.Replace(sb.ToString(), @"\s{2,}", " ").Trim().Trim('(', ' ').Replace("( ", "(").Replace("()", "").Trim();
    }

    private static void DrawText(Graphics g, string text, Font font, Color color, RectangleF box,
        bool center = false, bool wrap = false, bool vcenter = false, bool right = false)
    {
        text = StripEmoji(text);
        if (string.IsNullOrEmpty(text) || box.Width <= 0 || box.Height <= 0)
            return;
        using var format = new StringFormat(wrap ? 0 : StringFormatFlags.NoWrap)
        {
            Trimming = StringTrimming.EllipsisCharacter,
            Alignment = center ? StringAlignment.Center : right ? StringAlignment.Far : StringAlignment.Near,
            LineAlignment = vcenter ? StringAlignment.Center : StringAlignment.Near,
        };
        using var brush = new SolidBrush(color);
        g.DrawString(text, font, brush, box, format);
    }

    private static void FillRound(Graphics g, Brush brush, RectangleF r, float radius)
    {
        if (r.Width <= 0 || r.Height <= 0)
            return;
        using var path = RoundPath(r, radius);
        g.FillPath(brush, path);
    }

    private static GraphicsPath RoundPath(RectangleF r, float radius)
    {
        var d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        var path = new GraphicsPath();
        if (d <= 0.5f)
        {
            path.AddRectangle(r);
            return path;
        }
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    /// <summary>Cor a partir de matiz (0..360), saturação e luminosidade (0..1).</summary>
    private static Color FromHsl(float hue, float sat, float light)
    {
        var c = (1 - Math.Abs(2 * light - 1)) * sat;
        var hp = hue / 60f;
        var x = c * (1 - Math.Abs(hp % 2 - 1));
        var (r, g, b) = hp switch
        {
            < 1 => (c, x, 0f),
            < 2 => (x, c, 0f),
            < 3 => (0f, c, x),
            < 4 => (0f, x, c),
            < 5 => (x, 0f, c),
            _ => (c, 0f, x),
        };
        var m = light - c / 2;
        static int B(float v) => (int)Math.Clamp(Math.Round(v * 255), 0, 255);
        return Color.FromArgb(B(r + m), B(g + m), B(b + m));
    }

    private static string Fallback(string value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value;

    private static string Clock(TimeSpan t) => t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");

    private static WidgetFrame ToFrame(Bitmap bmp)
    {
        var rect = new Rectangle(0, 0, bmp.Width, bmp.Height);
        var data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var bytes = new byte[data.Stride * bmp.Height];
            Marshal.Copy(data.Scan0, bytes, 0, bytes.Length);
            return new WidgetFrame(new PixelSize(bmp.Width, bmp.Height), FramePixelFormat.Bgra32, bytes, data.Stride);
        }
        finally
        {
            bmp.UnlockBits(data);
        }
    }
}

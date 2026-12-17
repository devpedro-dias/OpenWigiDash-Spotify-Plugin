using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using OpenWigi.Sdk;

namespace SpotifyWidget;

// "Salvar em", como no Spotify: cada playlist com um círculo marcado se a música já está nela. Tocar marca ou desmarca;
// "Concluído" adiciona onde marcou e tira de onde desmarcou. Nunca põe a mesma música duas vezes.

public enum SaveHit { None, Close, Row, Cancel, Done, Prev, Next, PageNum }

/// <summary>
/// <see cref="Has"/>: a música está lá? (sem a chave = ainda conferindo). <see cref="Want"/>: o que a pessoa marcou
/// (sem a chave = deixa como está).
/// </summary>
public sealed record SaveState(Guid Id, string Uri, string Title, string Artist, string? ImageUrl, IReadOnlyList<SaveTarget>? Targets,
    IReadOnlyDictionary<string, bool> Has, IReadOnlyDictionary<string, bool> Want, int Page = 0, string? Error = null, bool Saving = false)
{
    public bool? Known(string id) => Has.TryGetValue(id, out var has) ? has : null;

    public bool Checked(string id) => Want.TryGetValue(id, out var want) ? want : Known(id) == true;

    /// <summary>O que muda ao tocar em "Concluído" (só o que a pessoa trocou de verdade).</summary>
    public IReadOnlyList<(SaveTarget Target, bool Add)> Changes() =>
        (Targets ?? []).Where(t => Want.TryGetValue(t.Id, out var want) && want != (Known(t.Id) == true))
            .Select(t => (t, Want[t.Id])).ToList();

    /// <summary>Marca/desmarca. Voltar ao que era tira a mudança.</summary>
    public SaveState Toggle(string id)
    {
        var next = !Checked(id);
        var want = new Dictionary<string, bool>(Want);
        if (Known(id) is { } has && has == next)
            want.Remove(id);
        else
            want[id] = next;
        return this with { Want = want };
    }

    public SaveState WithHas(string id, bool has)
    {
        var map = new Dictionary<string, bool>(Has) { [id] = has };
        var want = new Dictionary<string, bool>(Want);
        if (want.TryGetValue(id, out var w) && w == has)
            want.Remove(id); // marcou antes de saber, e já estava: nada a fazer
        return this with { Has = map, Want = want };
    }
}

public sealed record SaveFrame(SaveState State, SaveHit Pressed, int PressedArg, string? Toast);

public sealed class SaveLayout
{
    public float S { get; private init; }
    public RectangleF Close { get; private init; }
    public RectangleF Cover { get; private init; }
    public RectangleF Head { get; private init; }
    public RectangleF Body { get; private init; }
    public IReadOnlyList<RectangleF> Rows { get; private init; } = [];
    public int Pages { get; private init; }
    public float FooterTop { get; private init; }
    public RectangleF Cancel { get; private init; }
    public RectangleF Done { get; private init; }
    public RectangleF Prev { get; private init; }
    public RectangleF Next { get; private init; }
    public IReadOnlyList<(RectangleF Rect, int Page)> PageButtons { get; private init; } = [];

    public static SaveLayout For(PixelSize size, int count, int page)
    {
        float w = size.Width, h = size.Height;
        var s = BrowseLayout.ScaleFor(size);
        var pad = 20 * s;
        var close = new RectangleF(w - pad - 40 * s, 14 * s, 40 * s, 40 * s);
        var cover = new RectangleF(pad, 16 * s, 68 * s, 68 * s);
        var head = RectangleF.FromLTRB(cover.Right + 16 * s, cover.Y, close.Left - 12 * s, cover.Bottom);
        var footerY = h - 14 * s - 48 * s;
        var top = cover.Bottom + 18 * s;
        var bottom = footerY - 10 * s;
        var gap = 10 * s;
        var cols = w >= 600 ? 2 : 1;
        var colW = (w - pad * 2 - gap * (cols - 1)) / cols;
        var rowH = 66 * s;
        var perCol = Math.Max(1, (int)((bottom - top + gap) / (rowH + gap)));
        var rows = new List<RectangleF>();
        for (var c = 0; c < cols; c++)
            for (var r = 0; r < perCol; r++)
                rows.Add(new RectangleF(pad + c * (colW + gap), top + r * (rowH + gap), colW, rowH));
        var pages = Math.Max(1, (count + rows.Count - 1) / rows.Count);
        page = Math.Clamp(page, 0, pages - 1);

        var cancel = new RectangleF(pad, footerY, 150 * s, 48 * s);
        var done = new RectangleF(w - pad - 200 * s, footerY, 200 * s, 48 * s);
        var btn = 48 * s;
        var gapB = 6 * s;
        var from = Math.Max(0, Math.Min(page - 2, pages - 5));
        var to = Math.Min(pages - 1, from + 4);
        var numbers = to - from + 1;
        var total = (numbers + 2) * btn + (numbers + 1) * gapB;
        var x = (w - total) / 2;
        var buttons = new List<(RectangleF, int)>();
        for (var p = from; p <= to; p++)
            buttons.Add((new RectangleF(x + (p - from + 1) * (btn + gapB), footerY, btn, btn), p));
        return new SaveLayout
        {
            S = s, Close = close, Cover = cover, Head = head, Body = RectangleF.FromLTRB(pad, top, w - pad, bottom), Rows = rows,
            Pages = pages, FooterTop = footerY, Cancel = cancel, Done = done,
            Prev = new RectangleF(x, footerY, btn, btn), Next = new RectangleF(x + (numbers + 1) * (btn + gapB), footerY, btn, btn),
            PageButtons = buttons,
        };
    }

    public (SaveHit Hit, int Arg) HitTest(int x, int y)
    {
        var slack = 8 * S;
        var close = Close;
        close.Inflate(slack, slack);
        if (close.Contains(x, y)) return (SaveHit.Close, -1);
        for (var i = 0; i < Rows.Count; i++)
            if (Rows[i].Contains(x, y))
                return (SaveHit.Row, i);
        if (y < FooterTop - 12 * S)
            return (SaveHit.None, -1);
        // Faixa de baixo até a borda da tela: o painel manda esses toques bem perto da borda.
        if (x <= Cancel.Right + 6 * S) return (SaveHit.Cancel, -1);
        if (x >= Done.Left - 6 * S) return (SaveHit.Done, -1);
        if (Pages > 1)
        {
            if (x >= Prev.Left - 10 * S && x < Prev.Right + 3 * S) return (SaveHit.Prev, -1);
            if (x > Next.Left - 3 * S && x <= Next.Right + 10 * S) return (SaveHit.Next, -1);
            foreach (var (rect, page) in PageButtons)
                if (x >= rect.Left - 3 * S && x <= rect.Right + 3 * S)
                    return (SaveHit.PageNum, page);
        }
        return (SaveHit.None, -1);
    }
}

public static partial class Renderer
{
    private static readonly Color Removing = Color.FromArgb(255, 170, 70);

    public static WidgetFrame RenderSave(PixelSize size, WidgetTheme theme, SaveFrame f)
    {
        using var bmp = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb);
        using var g = Setup(bmp);
        var w = size.Width;
        var h = size.Height;
        var st = f.State;
        var targets = st.Targets ?? [];
        var l = SaveLayout.For(size, targets.Count, st.Page);
        var s = l.S;
        var page = Math.Clamp(st.Page, 0, l.Pages - 1);
        g.Clear(Background);
        var tint = TintFor(st.ImageUrl) ?? Color.FromArgb(83, 83, 83);
        using (var grad = new LinearGradientBrush(new RectangleF(0, 0, w, l.Body.Y + 60 * s), Mix(tint, Color.Black, 0.4f), Background, LinearGradientMode.Vertical))
            g.FillRectangle(grad, 0, 0, w, l.Body.Y + 60 * s);

        // Cabeçalho: a música e "Salvar em".
        DrawArt(g, ImageCache.Shared.Get(st.ImageUrl), Rectangle.Round(l.Cover), (int)(5 * s));
        using (var label = Font(theme, 14 * s))
        using (var title = Font(theme, 26 * s, bold: true))
        using (var artist = Font(theme, 15 * s))
        {
            var hy = l.Head.Y + (l.Head.Height - label.Height - title.Height - artist.Height) / 2;
            DrawText(g, "Salvar em", label, Muted, new RectangleF(l.Head.X, hy, l.Head.Width, label.Height + 2));
            DrawText(g, st.Title, title, Text, new RectangleF(l.Head.X - 2 * s, hy + label.Height, l.Head.Width, title.Height + 4));
            DrawText(g, st.Artist, artist, Color.FromArgb(220, 220, 220), new RectangleF(l.Head.X, hy + label.Height + title.Height, l.Head.Width, artist.Height + 2));
        }
        using (var circle = new SolidBrush(Color.FromArgb(f.Pressed == SaveHit.Close ? 200 : 120, 0, 0, 0)))
            g.FillEllipse(circle, l.Close);
        DrawGlyph(g, Glyph.Close, Inset(l.Close, 0.32f), Text);

        using var nameFont = Font(theme, 17 * s, bold: true);
        using var subFont = Font(theme, 14 * s);
        if (st.Error is { } error)
            DrawText(g, error, nameFont, Muted, l.Body, center: true, vcenter: true, wrap: true);
        else if (st.Targets is null)
            DrawText(g, "Carregando suas playlists...", nameFont, Muted, l.Body, center: true, vcenter: true);
        else
        {
            var start = page * l.Rows.Count;
            for (var i = 0; i < l.Rows.Count && start + i < targets.Count; i++)
                DrawSaveRow(g, l.Rows[i], targets[start + i], st, f.Pressed == SaveHit.Row && f.PressedArg == i, nameFont, subFont, s);
            if (targets.Count == 1)
                DrawText(g, "Você ainda não tem playlists suas. Crie uma no Spotify e ela aparece aqui.", subFont, Muted,
                    RectangleF.FromLTRB(l.Body.X, l.Rows[0].Bottom + 20 * s, l.Body.Right, l.Body.Bottom), center: true, wrap: true);
        }

        // Rodapé: Cancelar, páginas e Concluído (verde, como no Spotify).
        using var btnFont = Font(theme, 16 * s, bold: true);
        using (var gray = new SolidBrush(f.Pressed == SaveHit.Cancel ? Color.FromArgb(90, 255, 255, 255) : Color.FromArgb(36, 255, 255, 255)))
            FillRound(g, gray, l.Cancel, l.Cancel.Height / 2);
        DrawText(g, "Cancelar", btnFont, Text, l.Cancel, center: true, vcenter: true);
        var changes = st.Changes().Count;
        using (var green = new SolidBrush(f.Pressed == SaveHit.Done || st.Saving ? Color.FromArgb(25, 170, 75) : Accent))
            FillRound(g, green, l.Done, l.Done.Height / 2);
        var doneText = st.Saving ? "Salvando..." : changes == 0 ? "Concluído" : changes == 1 ? "Salvar 1 mudança" : $"Salvar {changes} mudanças";
        DrawText(g, doneText, btnFont, Background, l.Done, center: true, vcenter: true);
        if (l.Pages > 1)
        {
            using var numFont = Font(theme, 15 * s, bold: true);
            DrawPageArrow(g, l.Prev, Glyph.ChevronLeft, page > 0, f.Pressed == SaveHit.Prev);
            DrawPageArrow(g, l.Next, Glyph.ChevronRight, page < l.Pages - 1, f.Pressed == SaveHit.Next);
            foreach (var (rect, p) in l.PageButtons)
            {
                if (p == page)
                    using (var b = new SolidBrush(Text))
                        g.FillEllipse(b, Inset(rect, 0.06f));
                DrawText(g, (p + 1).ToString(CultureInfo.InvariantCulture), numFont, p == page ? Background : Muted, rect, center: true, vcenter: true);
            }
        }
        DrawToast(g, theme, f.Toast, new RectangleF(0, h * 0.7f, w, h * 0.14f), s * 1.6f);
        return ToFrame(bmp);
    }

    private static void DrawSaveRow(Graphics g, RectangleF r, SaveTarget t, SaveState st, bool pressed, Font nameFont, Font subFont, float s)
    {
        var known = st.Known(t.Id);
        var on = st.Checked(t.Id);
        var changed = st.Want.ContainsKey(t.Id) && known is not null;
        using (var bg = new SolidBrush(pressed ? Color.FromArgb(60, 255, 255, 255) : on ? Color.FromArgb(34, 30, 215, 96) : Color.FromArgb(18, 255, 255, 255)))
            FillRound(g, bg, r, 8 * s);
        var cs = r.Height - 18 * s;
        var cover = new RectangleF(r.X + 9 * s, r.Y + 9 * s, cs, cs);
        DrawArt(g, ImageCache.Shared.Get(t.ImageUrl), Rectangle.Round(cover), (int)(4 * s));

        var mark = 30 * s;
        var markR = new RectangleF(r.Right - mark - 16 * s, r.Y + (r.Height - mark) / 2, mark, mark);
        var tx = cover.Right + 14 * s;
        var tw = markR.Left - 12 * s - tx;
        var ty = r.Y + (r.Height - nameFont.Height - subFont.Height) / 2;
        DrawText(g, t.Name, nameFont, Text, new RectangleF(tx, ty, tw, nameFont.Height + 2));
        var (sub, color) = (known, on, changed) switch
        {
            (null, true, _) => ("Vai salvar aqui", Accent),
            (null, _, _) => ("Conferindo...", Dim),
            (_, true, true) => ("Vai salvar aqui", Accent),
            (_, false, true) => ("Vai tirar daqui", Removing),
            (true, _, _) => ("Já está aqui", Accent),
            _ => (t.Subtitle, Muted),
        };
        DrawText(g, sub, subFont, color, new RectangleF(tx, ty + nameFont.Height, tw, subFont.Height + 2));

        // Círculo: verde com ✓ = está (ou vai ficar) aqui; vazio = não está.
        if (known is null && !on)
        {
            using var dots = new SolidBrush(Dim);
            for (var i = 0; i < 3; i++)
                g.FillEllipse(dots, markR.X + 3 * s + i * 9 * s, markR.Y + mark / 2 - 2.5f * s, 5 * s, 5 * s);
        }
        else if (on)
        {
            using (var fill = new SolidBrush(Accent))
                g.FillEllipse(fill, markR);
            DrawCheck(g, Inset(markR, 0.27f), Background, s);
        }
        else
        {
            using var ring = new Pen(changed ? Removing : Muted, Math.Max(1.5f, 2 * s));
            g.DrawEllipse(ring, Inset(markR, 0.04f));
        }
    }
}

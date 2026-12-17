using System.Text.Json.Nodes;
using OpenWigi.Sdk;
using SpotifyWidget;
using Xunit;

namespace SpotifyPlugin.Tests;

public class LinkTests
{
    [Theory]
    [InlineData("https://open.spotify.com/playlist/2pCQTdYWHHOzzfNLcdUTFW?si=abc", "spotify:playlist:2pCQTdYWHHOzzfNLcdUTFW")]
    [InlineData("https://open.spotify.com/intl-pt/artist/4tZwfgrHOc3mvqYlEYSvVi", "spotify:artist:4tZwfgrHOc3mvqYlEYSvVi")]
    [InlineData("  spotify:album:4bJZgUcP13Q7LEswwYrDxR ", "spotify:album:4bJZgUcP13Q7LEswwYrDxR")]
    [InlineData("https://example.com/playlist/abc", null)]
    [InlineData("https://open.spotify.com/socialsession/abc", null)]
    [InlineData("oi tudo bem", null)]
    public void ParseLink(string text, string? expected) => Assert.Equal(expected, SpotifyAccount.ParseLink(text));

    [Theory]
    [InlineData(SpotifyAccount.LikedUri, true)]
    [InlineData("spotify:user:abc:collection", true)]
    [InlineData("spotify:playlist:37i9dQZF1F5p3rmiWPIYgZ", false)]
    [InlineData(null, false)]
    public void Curtidas(string? uri, bool expected) => Assert.Equal(expected, SpotifyAccount.IsLiked(uri));

    [Theory]
    [InlineData("https://spotify.link/C1CNjBeLV8b", true)]
    [InlineData("https://open.spotify.com/playlist/x", false)]
    [InlineData("spotify.link", false)]
    public void ShortLink(string text, bool expected) => Assert.Equal(expected, SpotifyAccount.IsShortLink(text));

    [Fact]
    public async Task JamLinkDireto()
    {
        var (link, sure) = await JamLink.CheckAsync("Entra na minha Jam: https://open.spotify.com/socialsession/AbC123xyz?si=1.");
        Assert.True(sure);
        Assert.StartsWith("https://open.spotify.com/socialsession/AbC123xyz", link);
        Assert.False(link!.EndsWith('.'));
    }

    [Theory]
    [InlineData("https://open.spotify.com/track/4uLU6hMCjMI75M1A2tKUQC")]
    [InlineData("texto qualquer")]
    [InlineData(null)]
    public async Task NaoEJam(string? text)
    {
        var (link, sure) = await JamLink.CheckAsync(text);
        Assert.Null(link);
        Assert.True(sure);
    }
}

public class ErrorTests
{
    [Fact]
    public void PremiumRequired() => Assert.Equal(SpotifyAccount.NoPremiumText,
        SpotifyAccount.Describe(403, """{"error":{"status":403,"message":"Player command failed: Premium required","reason":"PREMIUM_REQUIRED"}}"""));

    [Fact]
    public void SemAparelho() => Assert.Contains("Nenhum aparelho",
        SpotifyAccount.Describe(404, """{"error":{"status":404,"message":"Player command failed: No active device found","reason":"NO_ACTIVE_DEVICE"}}"""));

    [Fact]
    public void Escopo() => Assert.Contains("Conecte de novo",
        SpotifyAccount.Describe(403, """{"error":{"status":403,"message":"Insufficient client scope"}}"""));

    [Fact]
    public void MuitosPedidos() => Assert.Contains("esperar", SpotifyAccount.Describe(429, ""));
}

public class ParseTests
{
    [Fact]
    public void LetraSincronizada()
    {
        var r = Lyrics.ToResult("k", JsonNode.Parse("""{"syncedLyrics":"[00:12.50] Primeira\n[01:02.00] Segunda\nlixo","plainLyrics":"x"}""")!.AsObject());
        Assert.True(r.Synced);
        Assert.Equal(2, r.Lines.Count);
        Assert.Equal(TimeSpan.FromSeconds(12.5), r.Lines[0].At);
        Assert.Equal("Segunda", r.Lines[1].Text);
    }

    [Fact]
    public void LetraSemTempo()
    {
        var r = Lyrics.ToResult("k", JsonNode.Parse("""{"plainLyrics":"a\nb"}""")!.AsObject());
        Assert.False(r.Synced);
        Assert.Equal(["a", "b"], r.Lines.Select(l => l.Text));
    }

    [Fact]
    public void Player()
    {
        var p = SpotifyAccount.ParsePlayer(JsonNode.Parse("""
            {"device":{"id":"d1","name":"iPhone","type":"Smartphone","volume_percent":null,"supports_volume":false},
             "is_playing":true,"shuffle_state":true,"repeat_state":"context","progress_ms":65000,
             "context":{"uri":"spotify:playlist:p1"},
             "item":{"uri":"spotify:track:t1","name":"Bigode","duration_ms":184000,"type":"track",
                     "artists":[{"name":"UCLÃ"},{"name":"Duzz"}],"album":{"name":"Duzz ≠ Sobs","images":[]}}}
            """))!;
        Assert.Equal("iPhone", p.DeviceName);
        Assert.False(p.IsLocal);
        Assert.True(p.IsPlaying);
        Assert.True(p.Shuffle);
        Assert.Equal("context", p.Repeat);
        Assert.False(p.SupportsVolume);
        Assert.Equal("spotify:playlist:p1", p.ContextUri);
        Assert.Equal("UCLÃ, Duzz", p.Track!.Artists);
        Assert.Equal(TimeSpan.FromSeconds(65), p.Progress);
    }

    [Fact]
    public void NadaTocando() => Assert.Null(SpotifyAccount.ParsePlayer(null));
}

public class RenderTests
{
    [Theory]
    [InlineData("Love songs💍", "Love songs")]
    [InlineData("BAILA LINDA 💃🏽 (feat. Galdino)", "BAILA LINDA (feat. Galdino)")]
    [InlineData("RELAÇÃO 🫶❤️‍🔥", "RELAÇÃO")]
    [InlineData("Duzz ≠ Sobs · UCLÃ", "Duzz ≠ Sobs · UCLÃ")]
    [InlineData("KAYBLACK 🔥AS MELHORES", "KAYBLACK AS MELHORES")]
    public void TiraEmoji(string text, string expected) => Assert.Equal(expected, Renderer.StripEmoji(text));

    [Theory]
    [InlineData(97, 69)]
    [InlineData(198, 143)]
    [InlineData(402, 143)]
    [InlineData(402, 290)]
    public void BotaoDoAtalhoDentroDoCard(int w, int h)
    {
        var r = Renderer.ShortcutPlayRect(new PixelSize(w, h));
        Assert.True(r.Left >= 0 && r.Top >= 0 && r.Right <= w && r.Bottom <= h, $"{r} fora de {w}x{h}");
        Assert.True(r.Width >= Math.Min(w, h) * 0.2f, "botão pequeno demais para o dedo");
    }

    [Theory]
    [InlineData(97, 69)]
    [InlineData(198, 143)]
    [InlineData(605, 290)]
    [InlineData(1016, 592)]
    public void DesenhaSemErro(int w, int h)
    {
        var size = new PixelSize(w, h);
        var frame = Renderer.RenderShortcut(size, new WidgetTheme(), "Love songs💍", "Playlist · Bartmc", null, true, false, false, "Tocando");
        Assert.Equal(w * h * 4, frame.Pixels.Length);
        var card = Renderer.RenderDeviceCard(size, new WidgetTheme(), "Smartphone", "iPhone", true, false);
        Assert.Equal(w * h * 4, card.Pixels.Length);
    }
}

public class BrowseTests
{
    private static ListItem T(string title, string artist, string album, long ms, int pos, int daysAgo) =>
        new("spotify:track:" + pos, title, artist, null, Kind: "track", Context: "spotify:playlist:x",
            Meta: new TrackMeta([artist], album, ms, DateTimeOffset.UtcNow.AddDays(-daysAgo), pos));

    private static BrowseState State(params ListItem[] items) =>
        new("spotify:playlist:x", "P", null, new ContextPage("Playlist", "P", "Dono", null, null, items.Length, items), null);

    private static readonly ListItem[] Sample =
    [
        T("Zeta", "Ana", "B", 200_000, 0, 5),
        T("Ébano", "Bia", "A", 100_000, 1, 1),
        T("abc", "Ana", "C", 300_000, 2, 9),
    ];

    [Fact]
    public void Ordena_por_titulo_sem_ligar_para_acento_e_maiuscula() =>
        Assert.Equal(["abc", "Ébano", "Zeta"], BrowseLogic.Visible(State(Sample) with { Sort = BrowseSort.Title }).Select(i => i.Title));

    [Fact]
    public void Ordem_invertida_e_ordem_original()
    {
        Assert.Equal(["Zeta", "Ébano", "abc"], BrowseLogic.Visible(State(Sample)).Select(i => i.Title));
        Assert.Equal(["abc", "Ébano", "Zeta"], BrowseLogic.Visible(State(Sample) with { Descending = true }).Select(i => i.Title));
    }

    [Fact]
    public void Data_de_adicao_comeca_pelas_mais_novas()
    {
        Assert.True(BrowseLogic.DefaultDescending(BrowseSort.Added));
        Assert.Equal("Ébano", BrowseLogic.Visible(State(Sample) with { Sort = BrowseSort.Added, Descending = true })[0].Title);
    }

    [Fact]
    public void Filtra_por_artista_e_lista_so_quem_aparece_duas_vezes()
    {
        var st = State(Sample);
        Assert.Equal(["Zeta", "abc"], BrowseLogic.Visible(st with { Filter = "a:Ana" }).Select(i => i.Title));
        var options = BrowseLogic.FilterOptions(st);
        Assert.Equal(["", "a:Ana"], options.Select(o => o.Key));
        Assert.Equal("2", options[1].Detail);
    }

    [Fact]
    public void Resumo_do_cabecalho() => Assert.Equal("3 músicas, 10 min 0 s", BrowseLogic.Summary(State(Sample).Page!));

    [Theory]
    [InlineData(BrowseMode.List, 74)]
    [InlineData(BrowseMode.Compact, 74)]
    [InlineData(BrowseMode.Grid, 74)]
    [InlineData(BrowseMode.List, 3)]
    [InlineData(BrowseMode.Grid, 717)]
    public void Paginas_mostram_cada_musica_uma_vez(BrowseMode mode, int count)
    {
        var size = new PixelSize(1016, 592);
        var st = State(Sample) with { Mode = mode };
        var l0 = BrowseLayout.For(size, st, count, false);
        var seen = new List<int>();
        for (var p = 0; p < l0.Pages; p++)
        {
            var l = BrowseLayout.For(size, st with { PageIndex = p }, count, false);
            for (var i = 0; i < l.Cells.Count && l.Start(p) + i < count; i++)
                seen.Add(l.Start(p) + i);
        }
        Assert.Equal(Enumerable.Range(0, count), seen);
    }

    [Fact]
    public void Toque_cai_no_lugar_certo()
    {
        var size = new PixelSize(1016, 592);
        var st = State(Sample);
        var l = BrowseLayout.For(size, st, 3, true);
        (int, int) Center(System.Drawing.RectangleF r) => ((int)(r.X + r.Width / 2), (int)(r.Y + r.Height / 2));
        foreach (var (rect, hit) in new[] { (l.Back, BrowseHit.Back), (l.Close, BrowseHit.Close), (l.Play, BrowseHit.Play),
                     (l.Shuffle, BrowseHit.Shuffle), (l.Locate, BrowseHit.Locate), (l.Sort, BrowseHit.Sort), (l.Filter, BrowseHit.Filter), (l.View, BrowseHit.View) })
        {
            var (x, y) = Center(rect);
            Assert.Equal(hit, l.HitTest(x, y, st).Hit);
        }
        for (var i = 0; i < l.Cells.Count; i++)
        {
            var (x, y) = Center(l.Cells[i]);
            Assert.Equal((BrowseHit.Row, i), l.HitTest(x, y, st));
        }
        var menu = st with { Menu = BrowseMenu.Sort };
        var lm = BrowseLayout.For(size, menu, 3, true);
        var (mx, my) = Center(lm.MenuRows[1]);
        Assert.Equal((BrowseHit.MenuItem, 1), lm.HitTest(mx, my, menu));
        Assert.Equal(BrowseHit.MenuOutside, lm.HitTest(5, 580, menu).Hit);
    }

    [Fact]
    public void Paginas_pegam_toque_ate_a_borda_de_baixo()
    {
        var size = new PixelSize(1016, 592);
        var st = State(Sample) with { PageIndex = 2 };
        var l = BrowseLayout.For(size, st, 74, false);
        foreach (var (rect, page) in l.PageButtons)
            foreach (var y in new[] { (int)rect.Y, (int)(rect.Y + rect.Height / 2), 591 })
                Assert.Equal((BrowseHit.PageNum, page), l.HitTest((int)(rect.X + rect.Width / 2), y, st));
        Assert.Equal(BrowseHit.Prev, l.HitTest((int)l.Prev.X + 5, 590, st).Hit);
        Assert.Equal(BrowseHit.Next, l.HitTest((int)l.Next.Right - 5, (int)l.Next.Y + 3, st).Hit);
    }

    [Theory]
    [InlineData(BrowseMode.List, BrowseMenu.None)]
    [InlineData(BrowseMode.Compact, BrowseMenu.Filter)]
    [InlineData(BrowseMode.Grid, BrowseMenu.View)]
    public void Desenha_sem_erro(BrowseMode mode, BrowseMenu menu)
    {
        var size = new PixelSize(1016, 592);
        foreach (var st in new[] { State(Sample) with { Mode = mode, Menu = menu }, new BrowseState("spotify:artist:x", "A", null, null, null),
                     new BrowseState("spotify:album:x", "A", null, null, "Erro") })
        {
            var frame = Renderer.RenderBrowse(size, new WidgetTheme(), new BrowseFrame(st, "spotify:track:1", true, false, true, BrowseHit.Row, 0, "Oi"));
            Assert.Equal(size.Width * size.Height * 4, frame.Pixels.Length);
        }
    }
}

public class GestureTests
{
    private static readonly TimeSpan Long = TimeSpan.FromHours(1);

    [Theory]
    [InlineData(0, 0, 0, BrowseGestureKind.Tap)]          // parado
    [InlineData(5, -6, 8, BrowseGestureKind.Tap)]         // tremidinha do dedo
    [InlineData(0, -80, 80, BrowseGestureKind.Next)]      // dedo para cima: próxima página
    [InlineData(0, 70, 70, BrowseGestureKind.Prev)]       // para baixo: anterior
    [InlineData(-90, 10, 90, BrowseGestureKind.Next)]     // para a esquerda: próxima
    [InlineData(2, 3, 40, BrowseGestureKind.Ignore)]      // foi e voltou: não toca a música
    [InlineData(20, -20, 28, BrowseGestureKind.Ignore)]   // diagonal curta: não toca a música
    public void Arrastar_nao_vira_toque(float dx, float dy, float moved, BrowseGestureKind expected) =>
        Assert.Equal(expected, BrowseGesture.Classify(dx, dy, moved, 1f, Long));

    [Fact]
    public void Toque_logo_depois_de_deslizar_e_ignorado()
    {
        Assert.Equal(BrowseGestureKind.Ignore, BrowseGesture.Classify(0, 0, 0, 1f, TimeSpan.FromMilliseconds(200)));
        Assert.Equal(BrowseGestureKind.Tap, BrowseGesture.Classify(0, 0, 0, 1f, TimeSpan.FromMilliseconds(800)));
    }
}

public class SaveTests
{
    private static readonly SaveTarget A = new("a", "Love Songs", "125 músicas", null);
    private static readonly SaveTarget Bc = new("b", "Big Chilling", "209 músicas", null);

    private static SaveState Empty() => new(Guid.NewGuid(), "spotify:track:x", "T", "A", null, [A, Bc],
        new Dictionary<string, bool>(), new Dictionary<string, bool>());

    [Fact]
    public void Ja_esta_aparece_marcada_e_nao_vira_mudanca()
    {
        var st = Empty().WithHas("a", true).WithHas("b", false);
        Assert.True(st.Checked("a"));
        Assert.False(st.Checked("b"));
        Assert.Empty(st.Changes());
    }

    [Fact]
    public void Marcar_e_desmarcar_volta_ao_que_era()
    {
        var st = Empty().WithHas("a", true).WithHas("b", false);
        var changed = st.Toggle("a").Toggle("b");
        Assert.Equal([("a", false), ("b", true)], changed.Changes().Select(c => (c.Target.Id, c.Add)));
        Assert.Empty(changed.Toggle("a").Toggle("b").Changes());
    }

    [Fact]
    public void Marcou_antes_de_saber_e_ja_estava_la_nao_adiciona_de_novo()
    {
        var st = Empty().Toggle("a");
        Assert.True(st.Checked("a"));
        // Ainda conferindo: vale como "salvar aqui" (ao salvar, o plugin confere de novo e não duplica).
        Assert.Equal([("a", true)], st.Changes().Select(c => (c.Target.Id, c.Add)));
        Assert.Empty(st.WithHas("a", true).Changes());
        Assert.Equal([("a", true)], st.WithHas("a", false).Changes().Select(c => (c.Target.Id, c.Add)));
    }

    [Fact]
    public void Rodape_pega_toque_ate_a_borda()
    {
        var l = SaveLayout.For(new PixelSize(1016, 592), 30, 0);
        Assert.Equal(SaveHit.Cancel, l.HitTest(40, 591).Hit);
        Assert.Equal(SaveHit.Done, l.HitTest(1000, 590).Hit);
        Assert.Equal((SaveHit.Row, 0), l.HitTest((int)(l.Rows[0].X + 20), (int)(l.Rows[0].Y + 20)));
        foreach (var (rect, page) in l.PageButtons)
            Assert.Equal((SaveHit.PageNum, page), l.HitTest((int)(rect.X + rect.Width / 2), 591));
    }
}

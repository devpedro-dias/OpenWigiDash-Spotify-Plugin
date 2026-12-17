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

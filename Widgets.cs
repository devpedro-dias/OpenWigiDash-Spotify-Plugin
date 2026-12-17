using Microsoft.Extensions.Logging;
using OpenWigi.Sdk;
using SpotifyWidget;

[assembly: OpenWigiWidget(typeof(NowPlayingWidget))]
[assembly: OpenWigiWidget(typeof(PlayPauseWidget))]
[assembly: OpenWigiWidget(typeof(NextWidget))]
[assembly: OpenWigiWidget(typeof(PreviousWidget))]
[assembly: OpenWigiWidget(typeof(ShortcutWidget))]
[assembly: OpenWigiWidget(typeof(QrWidget))]
[assembly: OpenWigiWidget(typeof(ShuffleWidget))]
[assembly: OpenWigiWidget(typeof(LyricsWidget))]
[assembly: OpenWigiWidget(typeof(DevicesWidget))]
[assembly: OpenWigiPluginSettings(typeof(SpotifyPluginSettings))]

namespace SpotifyWidget;

/// <summary>Ficha e fábrica comuns. Cada widget é uma classe pequena por cima desta.</summary>
public abstract class SpotifyWidgetBase : IWidget
{
    private IWidgetHost? _host;

    public abstract WidgetManifest Manifest { get; }

    protected static WidgetManifest CreateManifest(Guid id, string name, string description, params WidgetSize[] sizes) => new()
    {
        Id = id,
        Name = name,
        Version = new Version(1, 2, 0),
        Author = "Pedro + Claude",
        Description = description,
        SupportedSizes = sizes,
    };

    public ValueTask LoadAsync(IWidgetHost host, CancellationToken cancellationToken)
    {
        _host = host;
        MediaSession.Shared.Logger ??= host.LoggerFactory.CreateLogger("Spotify");
        SpotifyAccount.Shared.Logger ??= host.LoggerFactory.CreateLogger("Spotify.Conta");
        Lyrics.Shared.Logger ??= host.LoggerFactory.CreateLogger("Spotify.Letra");
        ImageCache.Shared.Logger ??= host.LoggerFactory.CreateLogger("Spotify.Capas");
        return ValueTask.CompletedTask;
    }

    protected WidgetTheme Theme => _host?.Theme ?? new WidgetTheme();

    public abstract ValueTask<WidgetFrame?> GetPreviewAsync(WidgetSize size, PixelSize pixelSize, CancellationToken cancellationToken);

    public abstract ValueTask<IWidgetInstance> CreateInstanceAsync(IWidgetContext context, CancellationToken cancellationToken);
}

internal static class ManifestExtensions
{
    public static WidgetManifest WithFullscreen(this WidgetManifest m) => new()
    {
        Id = m.Id,
        Name = m.Name,
        Version = m.Version,
        Author = m.Author,
        Description = m.Description,
        SupportedSizes = m.SupportedSizes,
        SupportsFullscreen = true,
    };
}

/// <summary>Instância que redesenha sempre que a música, a conta ou uma capa muda.</summary>
public abstract class SpotifyInstanceBase : IWidgetInstance
{
    private string? _toast;
    private DateTimeOffset _toastUntil;

    protected SpotifyInstanceBase(IWidgetContext context)
    {
        Context = context;
        Session.Changed += OnChanged;
        Account.Changed += OnOtherChanged;
        ImageCache.Shared.Changed += OnOtherChanged;
        _ = Session.EnsureStartedAsync();
    }

    protected IWidgetContext Context { get; }
    protected static MediaSession Session => MediaSession.Shared;
    protected static SpotifyAccount Account => SpotifyAccount.Shared;
    protected bool Asleep { get; private set; }

    /// <summary>Aviso curto no card (3 s).</summary>
    protected string? Toast => _toast is not null && Context.Host.Time.GetUtcNow() < _toastUntil ? _toast : null;

    protected void ShowToast(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return;
        _toast = text;
        _toastUntil = Context.Host.Time.GetUtcNow() + TimeSpan.FromSeconds(3);
        Context.RequestRender();
        _ = Task.Delay(TimeSpan.FromSeconds(3.1)).ContinueWith(_ => Context.RequestRender(), TaskScheduler.Default);
    }

    /// <summary>Sem conta: abre a página do plugin no Manager e avisa no card.</summary>
    protected async Task<bool> RequireAccountAsync()
    {
        if (Account.Connected && !Account.NeedsReconnect)
            return true;
        // Conectada numa versão antiga: falta permissão (repetir, aleatório, fila...). Só conectando de novo.
        bool opened;
        try
        {
            opened = await Context.OpenPluginSettingsAsync(Context.Stopping).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            opened = false;
        }
        ShowToast(Account.Connected
            ? (opened ? "No Manager do PC, clique em Conectar de novo" : "Conecte de novo na página do plugin")
            : (opened ? "Abri a conexão do Spotify no Manager do PC" : "Conecte o Spotify na página do plugin"));
        return false;
    }

    protected virtual void OnChanged()
    {
        if (!Asleep)
            Context.RequestRender();
    }

    private void OnOtherChanged()
    {
        if (!Asleep)
            Context.RequestRender();
    }

    public abstract ValueTask<WidgetFrame> RenderAsync(RenderReason reason, CancellationToken cancellationToken);

    public abstract ValueTask OnTouchAsync(TouchEvent touch, CancellationToken cancellationToken);

    public ValueTask OnSleepAsync(CancellationToken cancellationToken)
    {
        Asleep = true;
        return ValueTask.CompletedTask;
    }

    public ValueTask OnWakeAsync(CancellationToken cancellationToken)
    {
        Asleep = false;
        _ = Account.PollAsync();
        return ValueTask.CompletedTask;
    }

    public virtual ValueTask OnFullscreenChangedAsync(bool fullscreen, CancellationToken cancellationToken) => ValueTask.CompletedTask;

    /// <summary>Tela de configurações do widget no Manager; <c>null</c> = sem configurações.</summary>
    public virtual Type? SettingsComponent => null;

    public virtual ValueTask DisposeAsync()
    {
        Session.Changed -= OnChanged;
        Account.Changed -= OnOtherChanged;
        ImageCache.Shared.Changed -= OnOtherChanged;
        return ValueTask.CompletedTask;
    }

    /// <summary>A cada <paramref name="period"/>: confere o player na conta e chama <paramref name="onTick"/>.</summary>
    protected async Task LoopAsync(TimeSpan period, Func<Task> onTick)
    {
        try
        {
            while (!Context.Stopping.IsCancellationRequested)
            {
                if (!Asleep)
                {
                    _ = Account.PollAsync();
                    try
                    {
                        await onTick().ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // Um erro numa volta não pode parar o widget para sempre.
                        Session.Logger?.LogDebug(ex, "Erro numa volta do widget.");
                    }
                }
                await Task.Delay(period, Context.Host.Time, Context.Stopping).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Session.Logger?.LogWarning(ex, "Laço do widget parou.");
        }
    }
}

// ---------------------------------------------------------------------- Tocando agora

public sealed class NowPlayingWidget : SpotifyWidgetBase
{
    public override WidgetManifest Manifest { get; } = CreateManifest(
        new Guid("5b0f1d3e-7a42-4c8e-9f61-2d8e4b7c1a90"),
        "Spotify: Tocando agora",
        "Player do Spotify: capa, música, progresso, aleatório, anterior, tocar/pausar, próxima, repetir e volume. " +
        "No alto: curtir, adicionar em playlist, letra sincronizada, fila, trocar o aparelho que toca e tela cheia. " +
        "Mostra e controla também o que toca no celular ou em outro aparelho. Curtir, playlist, fila, aparelhos, " +
        "aleatório e repetir pedem a conta (Premium) conectada na página do plugin.",
        WidgetSize.Small, WidgetSize.Wide, WidgetSize.Large,
        new WidgetSize(6, 4), new WidgetSize(6, 6), new WidgetSize(8, 6), new WidgetSize(10, 6), new WidgetSize(10, 8)).WithFullscreen();

    private static readonly NowPlaying Sample = new(true, true, "Nome da música", "Artista", false,
        TimeSpan.FromSeconds(80), TimeSpan.FromSeconds(214), DateTimeOffset.MinValue, null, "Álbum");

    public override ValueTask<WidgetFrame?> GetPreviewAsync(WidgetSize size, PixelSize pixelSize, CancellationToken cancellationToken) =>
        ValueTask.FromResult<WidgetFrame?>(Renderer.RenderNowPlaying(pixelSize, Theme, new PlayerView(Sample, DateTimeOffset.UtcNow,
            new VolumeState(0.42f, false), Hit.None, false, null, false, true, false, null, -1, null, true, "context")));

    public override ValueTask<IWidgetInstance> CreateInstanceAsync(IWidgetContext context, CancellationToken cancellationToken) =>
        ValueTask.FromResult<IWidgetInstance>(new NowPlayingInstance(context));
}

public sealed class NowPlayingInstance : SpotifyInstanceBase
{
    private Hit _pressed;
    private int _pressedRow = -1;
    private bool _showLyrics;
    private bool _fullscreen;
    private bool _overlayMadeFullscreen;
    private SaveState? _save;               // "Salvar em" aberto
    private readonly object _saveGate = new();
    private SaveHit _saveHit;
    private int _saveArg = -1;
    private int _saveDownX, _saveDownY;
    private float _saveMoved;
    private (SaveHit Hit, int Arg) _saveDownHit;
    private DateTimeOffset _saveSwipedAt;
    private OverlayState? _overlay;
    private int _volumeBeforeMute = 50;

    public NowPlayingInstance(IWidgetContext context) : base(context)
    {
        Lyrics.Shared.Changed += OnLyricsChanged;
        _ = LoopAsync(TimeSpan.FromMilliseconds(250), TickAsync);
    }

    private void OnLyricsChanged()
    {
        if (!Asleep && _showLyrics)
            Context.RequestRender();
    }

    protected override void OnChanged()
    {
        base.OnChanged();
        _ = Account.PollAsync(minAge: TimeSpan.FromSeconds(1)); // música trocou no PC: confere curtida etc.
    }

    private DateTimeOffset _lastVolume;

    /// <summary>
    /// Anda a barra enquanto toca e confere o volume do Spotify (que pode mudar no próprio Spotify ou no mixer).
    /// Com a letra aberta atualiza 4x por segundo, para a linha trocar no tempo certo.
    /// </summary>
    private async Task TickAsync()
    {
        var now = Context.Host.Time.GetUtcNow();
        var render = false;
        if (now - _lastVolume >= TimeSpan.FromSeconds(1))
        {
            _lastVolume = now;
            render |= await Task.Run(() => SpotifyVolume.Refresh(TimeSpan.FromMilliseconds(900))).ConfigureAwait(false);
            render |= Current(now).np is { IsPlaying: true, Duration.Ticks: > 0 };
        }
        if (_showLyrics && _overlay is null && Current(now).np.IsPlaying)
            render = true;
        if (render)
            Context.RequestRender();
    }

    /// <summary>
    /// O que mostrar: a sessão de mídia do Windows (Spotify deste PC) ou, se a conta diz que toca em outro aparelho
    /// (celular, caixa, TV), o que a API do Spotify conta.
    /// </summary>
    public static (NowPlaying np, PlayerState? remote) Current(DateTimeOffset now)
    {
        var local = Session.Current;
        var player = Account.Player;
        if (player?.Track is not { } track)
            return (local, null);
        var sameAsPc = player.DeviceType == "Computer" && local.HasSession && local.Title == track.Title;
        // "Este PC" sem o Spotify tocando neste usuário do Windows: é o Spotify de outro usuário do mesmo PC
        // (mesma conta). Aí vale o que a conta diz, como se fosse outro aparelho.
        if ((player.IsLocal && local.HasSession && (local.Title == track.Title || local.IsPlaying)) || sameAsPc)
            return (local, null);
        if (local.HasSession && local.IsPlaying && !player.IsPlaying)
            return (local, null); // o PC toca e o outro aparelho está parado
        var art = ImageCache.Shared.TryGet(track.ImageUrl);
        var np = new NowPlaying(true, true, track.Title, track.Artists, player.IsPlaying, player.Progress, track.Duration,
            player.ReadAt, art?.Image, track.Album, art?.Tint);
        return (np, player);
    }

    public override ValueTask<WidgetFrame> RenderAsync(RenderReason reason, CancellationToken cancellationToken)
    {
        var now = Context.Host.Time.GetUtcNow();
        var (np, remote) = Current(now);
        var lyrics = _showLyrics && np.HasSession ? Lyrics.Shared.For(np) : null;
        var player = Account.Player;
        var volume = remote is null
            ? SpotifyVolume.Current
            : new VolumeState(remote.SupportsVolume && remote.VolumePercent is { } v ? v / 100f : null, false);
        if (_save is { } save)
            return ValueTask.FromResult(Renderer.RenderSave(Context.PixelSize, Context.Theme, new SaveFrame(save, _saveHit, _saveArg, Toast)));
        var view = new PlayerView(np, now, volume, _pressed, _showLyrics, lyrics, Account.Track?.Liked, Account.Connected, _fullscreen,
            _overlay, _pressedRow, Toast, player?.Shuffle, player?.Repeat, remote?.DeviceName);
        return ValueTask.FromResult(Renderer.RenderNowPlaying(Context.PixelSize, Context.Theme, view));
    }

    public override ValueTask OnFullscreenChangedAsync(bool fullscreen, CancellationToken cancellationToken)
    {
        _fullscreen = fullscreen;
        if (!fullscreen)
        {
            // Saiu da tela cheia (pelo host ou pelo botão): as listas só existem lá.
            _overlay = null;
            lock (_saveGate)
                _save = null;
            _overlayMadeFullscreen = false;
        }
        return ValueTask.CompletedTask;
    }

    public override async ValueTask OnTouchAsync(TouchEvent touch, CancellationToken cancellationToken)
    {
        if (_save is not null)
        {
            await OnSaveTouchAsync(touch).ConfigureAwait(false);
            return;
        }
        if (_overlay is not null)
        {
            await OnListTouchAsync(touch).ConfigureAwait(false);
            return;
        }

        // O aparelho só conta onde o dedo encostou (PressStarted) e onde saiu (PressEnded, com a posição de saída;
        // num arraste longo, a posição de quando ele virou swipe). As barras usam esse ponto de saída: toque ou
        // arraste, o valor vai para onde o dedo soltou. Deslizar não faz nada sozinho: só os botões agem.
        var layout = PlayerLayout.For(Context.PixelSize);
        var hit = layout.HitTest(touch.X, touch.Y);
        switch (touch.Kind)
        {
            case TouchKind.PressStarted:
                _pressed = hit;
                if (hit != Hit.None)
                    Context.RequestRender();
                break;
            case TouchKind.PressEnded:
                var started = _pressed;
                if (_pressed != Hit.None)
                {
                    _pressed = Hit.None;
                    Context.RequestRender();
                }
                if (started == Hit.Seek)
                    await SeekAsync(PlayerLayout.Fraction(layout.Seek, touch.X)).ConfigureAwait(false);
                else if (started == Hit.VolumeBar)
                    await SetVolumeAsync(PlayerLayout.Fraction(layout.VolumeBar, touch.X)).ConfigureAwait(false);
                break;
            case TouchKind.Tap:
                await TapAsync(hit, layout).ConfigureAwait(false);
                break;
        }
    }

    private bool IsRemote => Current(Context.Host.Time.GetUtcNow()).remote is not null;

    private async Task TapAsync(Hit hit, PlayerLayout layout)
    {
        var remote = IsRemote;
        switch (hit)
        {
            case Hit.Play:
                if (remote)
                    ShowToast(await Account.PlayPauseAsync().ConfigureAwait(false));
                else
                    await Session.TogglePlayPauseAsync().ConfigureAwait(false);
                break;
            case Hit.Prev:
                if (remote)
                    ShowToast(await Account.PreviousAsync().ConfigureAwait(false));
                else
                    await Session.PreviousAsync().ConfigureAwait(false);
                break;
            case Hit.Next:
                if (remote)
                    ShowToast(await Account.NextAsync().ConfigureAwait(false));
                else
                    await Session.NextAsync().ConfigureAwait(false);
                break;
            case Hit.VolumeIcon:
                await ToggleMuteAsync(remote).ConfigureAwait(false);
                break;
            case Hit.Shuffle when await RequireAccountAsync().ConfigureAwait(false):
                ShowToast(await Account.SetShuffleAsync(Account.Player?.Shuffle != true).ConfigureAwait(false));
                break;
            case Hit.Repeat when await RequireAccountAsync().ConfigureAwait(false):
                ShowToast(await Account.CycleRepeatAsync().ConfigureAwait(false));
                break;
            case Hit.Like when await RequireAccountAsync().ConfigureAwait(false):
                ShowToast(await Account.ToggleLikeAsync().ConfigureAwait(false));
                break;
            case Hit.Add when await RequireAccountAsync().ConfigureAwait(false):
                if (Account.Track is null)
                    ShowToast("Não achei a música no Spotify");
                else
                    await OpenSaveAsync(Account.Track).ConfigureAwait(false);
                break;
            case Hit.Queue when await RequireAccountAsync().ConfigureAwait(false):
                await OpenListAsync(OverlayKind.Queue, "Fila", "Toque numa música para ir para ela (as de cima já tocaram)", Account.GetQueueAsync).ConfigureAwait(false);
                break;
            case Hit.Devices when await RequireAccountAsync().ConfigureAwait(false):
                await OpenListAsync(OverlayKind.Devices, "Tocar em", "Escolha o aparelho onde o Spotify vai tocar", Account.GetDevicesAsync).ConfigureAwait(false);
                break;
            case Hit.Lyrics:
                _showLyrics = !_showLyrics;
                Context.RequestRender();
                break;
            case Hit.Expand:
                await ToggleFullscreenAsync().ConfigureAwait(false);
                break;
            case Hit.None when !Session.Current.HasSession && !remote || !layout.Full:
                // Sem nada tocando ou no 2x2: o card inteiro é o botão de tocar/pausar.
                if (remote)
                    ShowToast(await Account.PlayPauseAsync().ConfigureAwait(false));
                else
                    await Session.TogglePlayPauseAsync().ConfigureAwait(false);
                break;
        }
    }

    private async Task SeekAsync(float fraction)
    {
        var (np, remote) = Current(Context.Host.Time.GetUtcNow());
        if (np.Duration <= TimeSpan.Zero)
            return;
        if (remote is not null)
            ShowToast(await Account.SeekAsync(np.Duration * fraction).ConfigureAwait(false));
        else
            await Session.SeekAsync(np.Duration * fraction).ConfigureAwait(false);
    }

    private async Task SetVolumeAsync(float fraction)
    {
        if (IsRemote)
        {
            ShowToast(await Account.SetVolumeAsync((int)Math.Round(fraction * 100)).ConfigureAwait(false));
            return;
        }
        await Task.Run(() => SpotifyVolume.SetLevel(MathF.Round(fraction * 100) / 100)).ConfigureAwait(false);
        Context.RequestRender();
    }

    private async Task ToggleMuteAsync(bool remote)
    {
        if (!remote)
        {
            await Task.Run(SpotifyVolume.ToggleMute).ConfigureAwait(false);
            Context.RequestRender();
            return;
        }
        var current = Account.Player?.VolumePercent ?? 0;
        if (current > 0)
            _volumeBeforeMute = current;
        ShowToast(await Account.SetVolumeAsync(current > 0 ? 0 : _volumeBeforeMute).ConfigureAwait(false));
    }

    private async Task ToggleFullscreenAsync()
    {
        var want = !_fullscreen;
        if (await Context.RequestFullscreenAsync(want, Context.Stopping).ConfigureAwait(false))
            _fullscreen = want;
        else if (want)
            ShowToast("O WigiDash não liberou a tela cheia agora");
        Context.RequestRender();
    }

    // ------------------------------------------------------------------ Listas (playlists, fila, aparelhos)

    private async Task OpenListAsync(OverlayKind kind, string title, string subtitle, Func<Task<IReadOnlyList<ListItem>>> load)
    {
        // A lista precisa de espaço: vai para a tela cheia e volta ao fechar.
        if (!_fullscreen && await Context.RequestFullscreenAsync(true, Context.Stopping).ConfigureAwait(false))
        {
            _fullscreen = true;
            _overlayMadeFullscreen = true;
        }
        var overlay = new OverlayState(kind, title, subtitle, null, 0, null);
        _overlay = overlay;
        Context.RequestRender();
        try
        {
            var items = await load().ConfigureAwait(false);
            if (_overlay?.Kind == kind)
            {
                // Fila e aparelhos: abre na página do que está tocando.
                var active = items.ToList().FindIndex(i => i.Active);
                var perPage = ListLayout.For(Context.PixelSize).PerPage;
                _overlay = _overlay with { Items = items, Page = active > 0 ? active / perPage : 0 };
            }
        }
        catch (Exception ex)
        {
            if (_overlay?.Kind == kind)
                _overlay = _overlay with { Error = ex is SpotifyApiException ? ex.Message : "Não deu para carregar a lista" };
        }
        Context.RequestRender();
    }

    // ------------------------------------------------------------------ Salvar em

    private void UpdateSave(Guid id, Func<SaveState, SaveState> change)
    {
        lock (_saveGate)
            if (_save is { } save && save.Id == id)
                _save = change(save);
        Context.RequestRender();
    }

    private async Task OpenSaveAsync(TrackInfo track)
    {
        if (!_fullscreen && await Context.RequestFullscreenAsync(true, Context.Stopping).ConfigureAwait(false))
        {
            _fullscreen = true;
            _overlayMadeFullscreen = true;
        }
        var id = Guid.NewGuid();
        lock (_saveGate)
            _save = new SaveState(id, track.Uri, track.Title, track.Artists, track.ImageUrl, null,
                new Dictionary<string, bool>(), new Dictionary<string, bool>());
        Context.RequestRender();
        IReadOnlyList<SaveTarget> targets;
        try
        {
            targets = await Account.GetSaveTargetsAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            UpdateSave(id, s => s with { Error = ex is SpotifyApiException ? ex.Message : "Não deu para carregar suas playlists" });
            return;
        }
        // As Curtidas o plugin já sabe: entram marcadas na hora.
        UpdateSave(id, s => track.Liked is { } liked
            ? (s with { Targets = targets }).WithHas(SpotifyAccount.LikedUri, liked)
            : s with { Targets = targets });
        // Confere cada lugar (3 por vez); o círculo aparece quando chega a resposta.
        await Parallel.ForEachAsync(targets.Where(t => !(t.Liked && track.Liked is not null)), new ParallelOptions { MaxDegreeOfParallelism = 3 },
            async (t, _) =>
            {
                try
                {
                    var has = await Account.ContainsAsync(t, track.Uri).ConfigureAwait(false);
                    UpdateSave(id, s => s.WithHas(t.Id, has));
                }
                catch (Exception)
                {
                    // Sem resposta: fica "conferindo"; ao salvar, o plugin confere de novo antes de adicionar.
                }
            }).ConfigureAwait(false);
    }

    private async Task CloseSaveAsync(string? toast)
    {
        lock (_saveGate)
            _save = null;
        (_saveHit, _saveArg) = (SaveHit.None, -1);
        if (_overlayMadeFullscreen)
        {
            _overlayMadeFullscreen = false;
            if (await Context.RequestFullscreenAsync(false, Context.Stopping).ConfigureAwait(false))
                _fullscreen = false;
        }
        ShowToast(toast);
        Context.RequestRender();
    }

    private async Task OnSaveTouchAsync(TouchEvent touch)
    {
        var st = _save!;
        var targets = st.Targets ?? [];
        var layout = SaveLayout.For(Context.PixelSize, targets.Count, st.Page);
        var (hit, arg) = layout.HitTest(touch.X, touch.Y);
        var now = Context.Host.Time.GetUtcNow();
        if (touch.Kind != TouchKind.PressStarted)
            _saveMoved = Math.Max(_saveMoved, MathF.Sqrt(MathF.Pow(touch.X - _saveDownX, 2) + MathF.Pow(touch.Y - _saveDownY, 2)));
        switch (touch.Kind)
        {
            case TouchKind.PressStarted:
                (_saveDownX, _saveDownY, _saveMoved, _saveDownHit) = (touch.X, touch.Y, 0, (hit, arg));
                (_saveHit, _saveArg) = (hit, arg);
                Context.RequestRender();
                return;
            case TouchKind.PressProgress:
                if (_saveHit != SaveHit.None && BrowseGesture.IsDrag(_saveMoved, layout.S))
                {
                    (_saveHit, _saveArg) = (SaveHit.None, -1);
                    Context.RequestRender();
                }
                return;
            case TouchKind.PressEnded:
                (_saveHit, _saveArg) = (SaveHit.None, -1);
                Context.RequestRender();
                return;
            case TouchKind.SwipeLeft or TouchKind.SwipeUp:
                _saveSwipedAt = now;
                UpdateSave(st.Id, s => s with { Page = Math.Min(s.Page + 1, layout.Pages - 1) });
                return;
            case TouchKind.SwipeRight or TouchKind.SwipeDown:
                _saveSwipedAt = now;
                UpdateSave(st.Id, s => s with { Page = Math.Max(s.Page - 1, 0) });
                return;
            case TouchKind.Tap:
                break;
            default:
                return;
        }
        // Arrastar não marca playlist sem querer (mesma regra da tela da playlist).
        var gesture = BrowseGesture.Classify(touch.X - _saveDownX, touch.Y - _saveDownY, _saveMoved, layout.S, now - _saveSwipedAt);
        if (gesture != BrowseGestureKind.Tap)
        {
            if (gesture is BrowseGestureKind.Next or BrowseGestureKind.Prev)
            {
                _saveSwipedAt = now;
                UpdateSave(st.Id, s => s with { Page = Math.Clamp(s.Page + (gesture == BrowseGestureKind.Next ? 1 : -1), 0, layout.Pages - 1) });
            }
            return;
        }
        if (st.Saving)
            return;
        switch (hit)
        {
            case SaveHit.Close or SaveHit.Cancel:
                await CloseSaveAsync(null).ConfigureAwait(false);
                break;
            case SaveHit.Prev:
                UpdateSave(st.Id, s => s with { Page = Math.Max(s.Page - 1, 0) });
                break;
            case SaveHit.Next:
                UpdateSave(st.Id, s => s with { Page = Math.Min(s.Page + 1, layout.Pages - 1) });
                break;
            case SaveHit.PageNum:
                UpdateSave(st.Id, s => s with { Page = arg });
                break;
            case SaveHit.Row when _saveDownHit == (hit, arg):
                var index = Math.Clamp(st.Page, 0, layout.Pages - 1) * layout.Rows.Count + arg;
                if (index < targets.Count)
                    UpdateSave(st.Id, s => s.Toggle(targets[index].Id));
                break;
            case SaveHit.Done:
                var changes = st.Changes();
                if (changes.Count == 0)
                {
                    await CloseSaveAsync(null).ConfigureAwait(false);
                    break;
                }
                UpdateSave(st.Id, s => s with { Saving = true });
                var result = await Account.ApplySaveAsync(st.Uri, changes).ConfigureAwait(false);
                await CloseSaveAsync(result).ConfigureAwait(false);
                break;
        }
    }

    private async Task CloseListAsync(string? toast)
    {
        _overlay = null;
        _pressed = Hit.None;
        _pressedRow = -1;
        if (_overlayMadeFullscreen)
        {
            _overlayMadeFullscreen = false;
            if (await Context.RequestFullscreenAsync(false, Context.Stopping).ConfigureAwait(false))
                _fullscreen = false;
        }
        ShowToast(toast);
        Context.RequestRender();
    }

    private async Task OnListTouchAsync(TouchEvent touch)
    {
        var overlay = _overlay!;
        var layout = ListLayout.For(Context.PixelSize);
        var (hit, row) = layout.HitTest(touch.X, touch.Y);
        var count = overlay.Items?.Count ?? 0;
        var pages = Math.Max(1, (count + layout.PerPage - 1) / layout.PerPage);
        var index = overlay.Page * layout.PerPage + row;
        var rowValid = hit == Hit.ListRow && overlay.Items is not null && index < count;

        switch (touch.Kind)
        {
            case TouchKind.PressStarted:
                _pressed = hit;
                _pressedRow = rowValid ? row : -1;
                Context.RequestRender();
                break;
            case TouchKind.PressEnded:
                _pressed = Hit.None;
                _pressedRow = -1;
                Context.RequestRender();
                break;
            case TouchKind.Tap when hit == Hit.ListClose:
                await CloseListAsync(null).ConfigureAwait(false);
                break;
            case TouchKind.Tap when hit == Hit.ListPrev:
            case TouchKind.SwipeRight:
                if (overlay.Page > 0)
                    _overlay = overlay with { Page = overlay.Page - 1 };
                Context.RequestRender();
                break;
            case TouchKind.Tap when hit == Hit.ListNext:
            case TouchKind.SwipeLeft:
                if (overlay.Page < pages - 1)
                    _overlay = overlay with { Page = overlay.Page + 1 };
                Context.RequestRender();
                break;
            case TouchKind.Tap when rowValid:
                var item = overlay.Items![index];
                // Fecha antes: um segundo toque não repete o comando (pular, adicionar, trocar aparelho).
                await CloseListAsync(null).ConfigureAwait(false);
                var result = overlay.Kind switch
                {
                    OverlayKind.AddToPlaylist => await Account.AddToPlaylistAsync(item).ConfigureAwait(false),
                    OverlayKind.Devices => item.Active ? "Já está tocando em " + item.Title : await Account.TransferAsync(item).ConfigureAwait(false),
                    OverlayKind.Queue when item.Kind == "current" => "Essa já está tocando",
                    OverlayKind.Queue when item.Kind == "history" => await Account.PlayFromHistoryAsync(item).ConfigureAwait(false),
                    OverlayKind.Queue => await Account.SkipToAsync(item).ConfigureAwait(false),
                    _ => null,
                };
                ShowToast(result);
                break;
        }
    }

    public override ValueTask DisposeAsync()
    {
        Lyrics.Shared.Changed -= OnLyricsChanged;
        return base.DisposeAsync();
    }
}

// ---------------------------------------------------------------------- Atalho fixo

/// <summary>O que o atalho toca. Guardado nas configurações da instância.</summary>
public sealed record ShortcutOptions
{
    public string? Uri { get; init; }
    public string? Title { get; init; }
    public string? Subtitle { get; init; }
    public string? ImageUrl { get; init; }
    public bool Shuffle { get; init; }

    /// <summary>Como a tela da playlist/álbum mostra as músicas (List, Compact, Grid).</summary>
    public string? View { get; init; }

    /// <summary>Como a tela do artista mostra os lançamentos.</summary>
    public string? ArtistView { get; init; }
}

public sealed class ShortcutWidget : SpotifyWidgetBase
{
    public override WidgetManifest Manifest { get; } = CreateManifest(
        new Guid("c61e2f8a-4b7d-4e93-a5c0-8d2f1b6e9a37"),
        "Spotify: Atalho",
        "Botão fixo com a capa de uma playlist, artista, álbum ou música. O botão verde toca (de novo pausa); no resto " +
        "do card abre a lista para escolher a música, ou os álbuns e playlists do artista. Escolha nas configurações do " +
        "widget. Precisa da conta Premium conectada.",
        WidgetSize.Mini, WidgetSize.Small, WidgetSize.Wide, WidgetSize.Large).WithFullscreen();

    public override ValueTask<WidgetFrame?> GetPreviewAsync(WidgetSize size, PixelSize pixelSize, CancellationToken cancellationToken) =>
        ValueTask.FromResult<WidgetFrame?>(Renderer.RenderShortcut(pixelSize, Theme, "Minha playlist", "Playlist", null, false, false, false, null));

    public override async ValueTask<IWidgetInstance> CreateInstanceAsync(IWidgetContext context, CancellationToken cancellationToken)
    {
        var instance = new ShortcutInstance(context);
        await instance.LoadAsync(cancellationToken).ConfigureAwait(false);
        return instance;
    }
}

public sealed class ShortcutInstance : SpotifyInstanceBase
{
    private const string Key = "shortcut";
    private bool _pressed;
    private bool _fullscreen;
    private BrowseState? _browse;
    private readonly Stack<BrowseState> _back = new(); // telas anteriores (artista → álbum)
    private BrowseHit _hit;
    private int _hitArg = -1;
    private bool _shuffle;
    private int _busy;
    private int _downX, _downY;           // onde o dedo encostou
    private float _moved;                  // o quanto ele andou desde então
    private (BrowseHit Hit, int Arg) _downHit;
    private DateTimeOffset _swipedAt;      // última troca de página por deslizar

    public ShortcutInstance(IWidgetContext context) : base(context) =>
        _ = LoopAsync(TimeSpan.FromSeconds(5), () => Task.CompletedTask);

    public ShortcutOptions Options { get; private set; } = new();

    public override Type? SettingsComponent => typeof(ShortcutSettings);

    public SpotifyAccount SharedAccount => Account;

    internal async Task LoadAsync(CancellationToken ct) =>
        Options = await Context.Settings.GetJsonAsync(Key, new ShortcutOptions(), ct).ConfigureAwait(false) ?? new();

    public async Task SaveAsync(ShortcutOptions options)
    {
        Options = options;
        await Context.Settings.SetJsonAsync(Key, options).ConfigureAwait(false);
        Context.RequestRender();
    }

    private bool PlayingThis => Options.Uri is { } uri && IsPlayingContext(uri);

    private bool IsPlayingContext(string uri) => Account.Player is { } p &&
        (p.ContextUri == uri || p.Track?.Uri == uri || (p.ContextUri is null && Account.LastStartedUri == uri) ||
         (SpotifyAccount.IsLiked(uri) && p.ContextUri is not null && p.ContextUri == Account.LikedContextUri));

    public override ValueTask<WidgetFrame> RenderAsync(RenderReason reason, CancellationToken cancellationToken)
    {
        if (_browse is { } browse)
            return ValueTask.FromResult(Renderer.RenderBrowse(Context.PixelSize, Context.Theme, Frame(browse)));
        var o = Options;
        var image = ImageCache.Shared.Get(o.ImageUrl);
        var playing = PlayingThis;
        return ValueTask.FromResult(Renderer.RenderShortcut(Context.PixelSize, Context.Theme, o.Uri is null ? null : o.Title ?? "Spotify",
            o.Subtitle, image, playing, playing && Account.Player?.IsPlaying != true, _pressed, Toast));
    }

    private BrowseFrame Frame(BrowseState st)
    {
        var playing = IsPlayingContext(st.Uri);
        var shuffle = playing ? Account.Player?.Shuffle == true : _shuffle;
        return new BrowseFrame(st, Account.Player?.Track?.Uri, playing, Account.Player?.IsPlaying != true, shuffle, _hit, _hitArg, Toast);
    }

    public override async ValueTask OnFullscreenChangedAsync(bool fullscreen, CancellationToken cancellationToken)
    {
        _fullscreen = fullscreen;
        if (!fullscreen)
        {
            _browse = null;
            _back.Clear();
        }
        Context.RequestRender();
        await Task.CompletedTask.ConfigureAwait(false);
    }

    public override async ValueTask OnTouchAsync(TouchEvent touch, CancellationToken cancellationToken)
    {
        if (_browse is not null)
        {
            await OnBrowseTouchAsync(touch).ConfigureAwait(false);
            return;
        }
        switch (touch.Kind)
        {
            case TouchKind.PressStarted:
                _pressed = true;
                Context.RequestRender();
                break;
            case TouchKind.PressEnded:
                _pressed = false;
                Context.RequestRender();
                break;
            case TouchKind.Tap or TouchKind.LongPress:
                if (Options.Uri is not { } uri)
                {
                    ShowToast("Escolha o atalho nas configurações do widget");
                    break;
                }
                if (!await RequireAccountAsync().ConfigureAwait(false))
                    break;
                // Como no Spotify: o botão verde toca/pausa; no resto do card abre a playlist/artista.
                var play = Renderer.ShortcutPlayRect(Context.PixelSize);
                var margin = Math.Min(Context.PixelSize.Width, Context.PixelSize.Height) * 0.08f;
                play.Inflate(margin, margin);
                if (touch.Kind == TouchKind.LongPress || play.Contains(touch.X, touch.Y) || !CanBrowse(uri))
                    ShowToast(PlayingThis
                        ? await Account.PlayPauseAsync().ConfigureAwait(false)
                        : await Account.PlayUriAsync(uri, Options.Shuffle).ConfigureAwait(false));
                else
                    await OpenRootAsync(uri).ConfigureAwait(false);
                break;
        }
    }

    private static bool CanBrowse(string uri) => SpotifyAccount.IsLiked(uri) || uri.Contains(":playlist:", StringComparison.Ordinal) ||
                                                 uri.Contains(":album:", StringComparison.Ordinal) ||
                                                 uri.Contains(":artist:", StringComparison.Ordinal);

    private BrowseMode SavedMode(bool artist) =>
        Enum.TryParse<BrowseMode>(artist ? Options.ArtistView : Options.View, out var mode) ? mode : artist ? BrowseMode.Grid : BrowseMode.List;

    private async Task OpenRootAsync(string uri)
    {
        if (!_fullscreen && await Context.RequestFullscreenAsync(true, Context.Stopping).ConfigureAwait(false))
            _fullscreen = true;
        _back.Clear();
        _shuffle = Options.Shuffle;
        await OpenAsync(uri, Options.Title ?? "Spotify", Options.ImageUrl).ConfigureAwait(false);
    }

    private async Task OpenAsync(string uri, string title, string? image)
    {
        var artist = uri.Contains(":artist:", StringComparison.Ordinal);
        var loading = new BrowseState(uri, title, image, null, null, Mode: SavedMode(artist));
        _browse = loading;
        Context.RequestRender();
        try
        {
            var page = artist
                ? await Account.GetArtistContextAsync(uri, title, image).ConfigureAwait(false)
                : await Account.GetContextPageAsync(uri, title, image).ConfigureAwait(false);
            if (ReferenceEquals(_browse, loading))
                _browse = loading with { Page = page, Error = page is null ? "Não deu para abrir." : null };
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_browse, loading))
                _browse = loading with { Error = ex is SpotifyApiException ? ex.Message : "Não deu para carregar. Tente de novo." };
        }
        Context.RequestRender();
    }

    private async Task CloseAsync(string? toast)
    {
        _browse = null;
        _back.Clear();
        _hit = BrowseHit.None;
        _hitArg = -1;
        if (_fullscreen && await Context.RequestFullscreenAsync(false, Context.Stopping).ConfigureAwait(false))
            _fullscreen = false;
        ShowToast(toast);
        Context.RequestRender();
    }

    private BrowseLayout LayoutFor(BrowseState st)
    {
        var items = BrowseLogic.Visible(st);
        var current = Account.Player?.Track?.Uri;
        var locate = current is not null && (st.Page?.Items.Any(i => i.Id == current) ?? false);
        return BrowseLayout.For(Context.PixelSize, st, items.Count, locate);
    }

    private void Show(BrowseState st)
    {
        _browse = st;
        Context.RequestRender();
    }

    private async Task OnBrowseTouchAsync(TouchEvent touch)
    {
        var st = _browse!;
        var layout = LayoutFor(st);
        var (hit, arg) = layout.HitTest(touch.X, touch.Y, st);
        var now = Context.Host.Time.GetUtcNow();
        if (touch.Kind != TouchKind.PressStarted)
            _moved = Math.Max(_moved, MathF.Sqrt(MathF.Pow(touch.X - _downX, 2) + MathF.Pow(touch.Y - _downY, 2)));
        switch (touch.Kind)
        {
            case TouchKind.PressStarted:
                (_downX, _downY, _moved, _downHit) = (touch.X, touch.Y, 0, (hit, arg));
                (_hit, _hitArg) = (hit, arg);
                Context.RequestRender();
                return;
            case TouchKind.PressProgress:
                if (_hit != BrowseHit.None && BrowseGesture.IsDrag(_moved, layout.S))
                {
                    (_hit, _hitArg) = (BrowseHit.None, -1); // arrastando: a linha não fica "apertada"
                    Context.RequestRender();
                }
                return;
            case TouchKind.PressEnded:
                (_hit, _hitArg) = (BrowseHit.None, -1);
                Context.RequestRender();
                return;
            case TouchKind.SwipeLeft or TouchKind.SwipeUp when st.Menu == BrowseMenu.None:
                _swipedAt = now;
                if (st.PageIndex < layout.Pages - 1)
                    Show(st with { PageIndex = st.PageIndex + 1 });
                return;
            case TouchKind.SwipeRight or TouchKind.SwipeDown when st.Menu == BrowseMenu.None:
                _swipedAt = now;
                if (st.PageIndex > 0)
                    Show(st with { PageIndex = st.PageIndex - 1 });
                return;
            case TouchKind.Tap or TouchKind.LongPress:
                break;
            default:
                return;
        }

        // Rolar não pode virar "tocar música": dedo que andou conta como deslizar, e toque logo depois de trocar de
        // página é ignorado.
        if (st.Menu == BrowseMenu.None)
        {
            var gesture = BrowseGesture.Classify(touch.X - _downX, touch.Y - _downY, _moved, layout.S, now - _swipedAt);
            if (gesture != BrowseGestureKind.Tap)
            {
                if (gesture == BrowseGestureKind.Next && st.PageIndex < layout.Pages - 1)
                    Show(st with { PageIndex = st.PageIndex + 1 });
                else if (gesture == BrowseGestureKind.Prev && st.PageIndex > 0)
                    Show(st with { PageIndex = st.PageIndex - 1 });
                if (gesture is BrowseGestureKind.Next or BrowseGestureKind.Prev)
                    _swipedAt = now;
                return;
            }
            if (hit == BrowseHit.Row && _downHit != (hit, arg))
                return; // começou em outra linha: não é um toque nesta música
        }

        switch (hit)
        {
            case BrowseHit.MenuOutside:
                Show(st with { Menu = BrowseMenu.None });
                break;
            case BrowseHit.MenuItem:
                await ChooseAsync(st, BrowseLogic.MenuOptions(st)[arg]).ConfigureAwait(false);
                break;
            case BrowseHit.Back:
                if (_back.Count > 0)
                    Show(_back.Pop());
                else
                    await CloseAsync(null).ConfigureAwait(false);
                break;
            case BrowseHit.Close:
                await CloseAsync(null).ConfigureAwait(false);
                break;
            case BrowseHit.Sort:
                Show(st with { Menu = st.Menu == BrowseMenu.Sort ? BrowseMenu.None : BrowseMenu.Sort });
                break;
            case BrowseHit.Filter:
                Show(st with { Menu = BrowseMenu.Filter });
                break;
            case BrowseHit.View:
                Show(st with { Menu = BrowseMenu.View });
                break;
            case BrowseHit.Prev when st.PageIndex > 0:
                Show(st with { PageIndex = st.PageIndex - 1 });
                break;
            case BrowseHit.Next when st.PageIndex < layout.Pages - 1:
                Show(st with { PageIndex = st.PageIndex + 1 });
                break;
            case BrowseHit.PageNum:
                Show(st with { PageIndex = arg });
                break;
            case BrowseHit.Locate:
                Locate(st);
                break;
            case BrowseHit.Shuffle:
                await ToggleShuffleAsync(st).ConfigureAwait(false);
                break;
            case BrowseHit.Play:
                await RunOnceAsync(async () => ShowToast(IsPlayingContext(st.Uri)
                    ? await Account.PlayPauseAsync().ConfigureAwait(false)
                    : await Account.PlayUriAsync(st.Uri, _shuffle).ConfigureAwait(false))).ConfigureAwait(false);
                break;
            case BrowseHit.Row:
                var items = BrowseLogic.Visible(st);
                var index = layout.Start(Math.Clamp(st.PageIndex, 0, layout.Pages - 1)) + arg;
                if (index >= items.Count)
                    break;
                var item = items[index];
                if (item.Kind is "album" or "playlist")
                {
                    _back.Push(st);
                    await OpenAsync(item.Id, item.Title, item.ImageUrl).ConfigureAwait(false);
                }
                else if (item.Kind == "track")
                {
                    await RunOnceAsync(async () => ShowToast(item.Id == Account.Player?.Track?.Uri
                        ? await Account.PlayPauseAsync().ConfigureAwait(false)
                        : await Account.PlayInContextAsync(item).ConfigureAwait(false))).ConfigureAwait(false);
                }
                break;
        }
    }

    /// <summary>Um comando por vez: dois toques rápidos não mandam duas vezes.</summary>
    private async Task RunOnceAsync(Func<Task> action)
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1)
            return;
        try
        {
            await action().ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref _busy, 0);
            Context.RequestRender();
        }
    }

    private async Task ChooseAsync(BrowseState st, BrowseOption option)
    {
        switch (st.Menu)
        {
            case BrowseMenu.Sort:
                var sort = Enum.Parse<BrowseSort>(option.Key);
                var desc = sort == st.Sort ? sort != BrowseSort.Custom && !st.Descending : BrowseLogic.DefaultDescending(sort);
                Show(st with { Sort = sort, Descending = desc, PageIndex = 0, Menu = BrowseMenu.None });
                break;
            case BrowseMenu.Filter:
                Show(st with { Filter = option.Key.Length == 0 ? null : option.Key, PageIndex = 0, Menu = BrowseMenu.None });
                break;
            case BrowseMenu.View:
                var mode = Enum.Parse<BrowseMode>(option.Key);
                // Mantém à vista mais ou menos as mesmas músicas ao trocar de modo.
                var first = LayoutFor(st).Start(st.PageIndex);
                var next = st with { Mode = mode, Menu = BrowseMenu.None, PageIndex = 0 };
                var l = LayoutFor(next);
                next = next with { PageIndex = first < l.FirstPage ? 0 : 1 + (first - l.FirstPage) / Math.Max(1, l.PerPage) };
                Show(next);
                await SaveAsync(st.Artist ? Options with { ArtistView = mode.ToString() } : Options with { View = mode.ToString() }).ConfigureAwait(false);
                break;
        }
    }

    /// <summary>Vai para a página da música tocando (tira o filtro se ela estiver escondida).</summary>
    private void Locate(BrowseState st)
    {
        var current = Account.Player?.Track?.Uri;
        var items = BrowseLogic.Visible(st);
        if (items.All(i => i.Id != current))
        {
            st = st with { Filter = null };
            items = BrowseLogic.Visible(st);
        }
        var index = items.ToList().FindIndex(i => i.Id == current);
        if (index < 0)
            return;
        var l = LayoutFor(st with { PageIndex = 0 });
        var page = index < l.FirstPage ? 0 : 1 + (index - l.FirstPage) / Math.Max(1, l.PerPage);
        Show(st with { PageIndex = page });
    }

    private async Task ToggleShuffleAsync(BrowseState st)
    {
        if (IsPlayingContext(st.Uri))
        {
            await RunOnceAsync(async () => ShowToast(await Account.SetShuffleAsync(Account.Player?.Shuffle != true).ConfigureAwait(false))).ConfigureAwait(false);
            _shuffle = Account.Player?.Shuffle == true;
            return;
        }
        _shuffle = !_shuffle;
        ShowToast(_shuffle ? "Vai tocar em ordem aleatória" : "Vai tocar na ordem");
        Context.RequestRender();
        await SaveAsync(Options with { Shuffle = _shuffle }).ConfigureAwait(false);
    }
}

// ---------------------------------------------------------------------- QR Code

/// <summary>De onde vem o link do QR.</summary>
public sealed record QrOptions
{
    /// <summary><c>current</c> = música tocando agora; <c>link</c> = link fixo (Jam, playlist, perfil).</summary>
    /// <summary>"jam" (pega o convite copiado), "current" (música tocando) ou "link" (link fixo).</summary>
    public string Mode { get; init; } = "jam";
    public string? Link { get; init; }
    public string? Title { get; init; }
    public string? JamLink { get; init; }
    public DateTimeOffset? JamAt { get; init; }
}

public sealed class QrWidget : SpotifyWidgetBase
{
    public override WidgetManifest Manifest { get; } = CreateManifest(
        new Guid("7f3a9d24-6e1b-4c58-b0d7-2a9c5e8f1b46"),
        "Spotify: QR Code",
        "Jam: inicie a Jam no Spotify e copie o convite; o QR aparece sozinho. Toque no QR para tela cheia e no texto " +
        "para copiar o link de novo e mandar para alguém. Também mostra a música tocando ou um link fixo.",
        WidgetSize.Mini, WidgetSize.Small, WidgetSize.Wide, WidgetSize.Large, new WidgetSize(6, 6)).WithFullscreen();

    public override ValueTask<WidgetFrame?> GetPreviewAsync(WidgetSize size, PixelSize pixelSize, CancellationToken cancellationToken) =>
        ValueTask.FromResult<WidgetFrame?>(Renderer.RenderQr(pixelSize, Theme, QrInstance.Encode("https://open.spotify.com/"),
            "Escaneie com o celular", "Abre no Spotify", null));

    public override async ValueTask<IWidgetInstance> CreateInstanceAsync(IWidgetContext context, CancellationToken cancellationToken)
    {
        var instance = new QrInstance(context);
        await instance.LoadAsync(cancellationToken).ConfigureAwait(false);
        return instance;
    }
}

public sealed class QrInstance : SpotifyInstanceBase
{
    private const string Key = "qr";
    private bool _fullscreen;
    private sealed record Encoded(string? Text, bool[,]? Modules);
    private Encoded _encoded = new(null, null); // texto e QR trocam juntos (dois desenhos ao mesmo tempo não se misturam)

    private uint _clipboardSeen;
    private string? _flash;
    private DateTimeOffset _flashUntil;

    public QrInstance(IWidgetContext context) : base(context) =>
        _ = LoopAsync(TimeSpan.FromSeconds(1.5), WatchClipboardAsync);

    /// <summary>
    /// Modo Jam: quando você copia algo, confere se é convite de Jam do Spotify. Só guarda se for; o resto é ignorado.
    /// </summary>
    private async Task WatchClipboardAsync()
    {
        if (Options.Mode != "jam")
            return;
        var sequence = WinClipboard.Sequence;
        if (sequence == _clipboardSeen)
            return;
        var text = await Task.Run(WinClipboard.GetText).ConfigureAwait(false);
        var (link, sure) = await JamLink.CheckAsync(text).ConfigureAwait(false);
        if (sure)
            _clipboardSeen = sequence; // sem resposta certa (rede caiu): tenta de novo na próxima volta
        if (link is not null && link != Options.JamLink)
        {
            await SaveAsync(Options with { JamLink = link, JamAt = DateTimeOffset.UtcNow }).ConfigureAwait(false);
            Flash("Convite da Jam pego!");
        }
    }

    private void Flash(string text)
    {
        _flash = text;
        _flashUntil = Context.Host.Time.GetUtcNow() + TimeSpan.FromSeconds(3);
        Context.RequestRender();
        _ = Task.Delay(TimeSpan.FromSeconds(3.1)).ContinueWith(_ => Context.RequestRender(), TaskScheduler.Default);
    }

    public QrOptions Options { get; private set; } = new();

    public override Type? SettingsComponent => typeof(QrSettings);

    internal async Task LoadAsync(CancellationToken ct) =>
        Options = await Context.Settings.GetJsonAsync(Key, new QrOptions(), ct).ConfigureAwait(false) ?? new();

    public async Task SaveAsync(QrOptions options)
    {
        Options = options;
        await Context.Settings.SetJsonAsync(Key, options).ConfigureAwait(false);
        Context.RequestRender();
    }

    /// <summary>Matriz do QR sem a margem branca (correção de erro alta: aguenta a capa no meio).</summary>
    public static bool[,]? Encode(string text)
    {
        try
        {
            using var generator = new QRCoder.QRCodeGenerator();
            using var data = generator.CreateQrCode(text, QRCoder.QRCodeGenerator.ECCLevel.H);
            var rows = data.ModuleMatrix;
            const int quiet = 4;
            var n = rows.Count - quiet * 2;
            var modules = new bool[n, n];
            for (var y = 0; y < n; y++)
                for (var x = 0; x < n; x++)
                    modules[y, x] = rows[y + quiet][x + quiet];
            return modules;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Link, título e subtítulo do QR agora.</summary>
    private (string? Link, string Title, string Subtitle, System.Drawing.Bitmap? Art) Content()
    {
        if (Options.Mode == "jam")
        {
            var flash = _flash is not null && Context.Host.Time.GetUtcNow() < _flashUntil ? _flash : null;
            if (Options.JamLink is not { } jam)
                return (null, "Jam", flash ?? "Inicie a Jam no Spotify e toque em Convidar → Copiar link", null);
            return (jam, string.IsNullOrWhiteSpace(Options.Title) ? "Entre na Jam" : Options.Title!,
                flash ?? "Toque aqui para copiar o link", null);
        }
        if (Options.Mode == "link")
        {
            var link = string.IsNullOrWhiteSpace(Options.Link) ? null : Options.Link.Trim();
            return (link, string.IsNullOrWhiteSpace(Options.Title) ? "Entre na Jam" : Options.Title!,
                link is null ? "Cole o link nas configurações" : "Aponte a câmera do celular", null);
        }
        if (Account.Track is { Url: { } url } track)
            return (url, track.Title, track.Artists, ImageCache.Shared.Get(track.ImageUrl));
        var np = Session.Current;
        if (!np.HasSession)
            return (null, "Nada tocando", "Toque uma música no Spotify", null);
        // Sem conta não há link direto da música: o QR abre a busca do Spotify com o nome dela.
        var search = "https://open.spotify.com/search/" + Uri.EscapeDataString($"{np.Title} {np.Artist}".Trim());
        return (search, np.Title, np.Artist, np.Art);
    }

    public override ValueTask<WidgetFrame> RenderAsync(RenderReason reason, CancellationToken cancellationToken)
    {
        var (link, title, subtitle, art) = Content();
        var encoded = _encoded;
        if (link != encoded.Text)
            _encoded = encoded = new Encoded(link, link is null ? null : Encode(link));
        return ValueTask.FromResult(Renderer.RenderQr(Context.PixelSize, Context.Theme, encoded.Modules, title, subtitle, art));
    }

    public override ValueTask OnFullscreenChangedAsync(bool fullscreen, CancellationToken cancellationToken)
    {
        _fullscreen = fullscreen;
        return ValueTask.CompletedTask;
    }

    public override async ValueTask OnTouchAsync(TouchEvent touch, CancellationToken cancellationToken)
    {
        var link = Content().Link;
        // Toque no texto (ou segurar em qualquer lugar): copia o link para colar no WhatsApp etc.
        var size = Context.PixelSize;
        var onText = size.Height >= 100 && (size.Width >= size.Height * 1.5f ? touch.X > size.Height : touch.Y > size.Height * 0.72f);
        if (link is not null && ((touch.Kind == TouchKind.Tap && onText && !_fullscreen) || touch.Kind == TouchKind.LongPress))
        {
            Flash(await Task.Run(() => WinClipboard.SetText(link)).ConfigureAwait(false)
                ? "Link copiado! É só colar"
                : "Não deu para copiar, tente de novo");
            _clipboardSeen = WinClipboard.Sequence; // não reler o próprio link
            return;
        }
        if (touch.Kind != TouchKind.Tap)
            return;
        var want = !_fullscreen;
        if (await Context.RequestFullscreenAsync(want, Context.Stopping).ConfigureAwait(false))
            _fullscreen = want;
        Context.RequestRender();
    }
}

// ---------------------------------------------------------------------- Aleatório

public sealed class ShuffleWidget : SpotifyWidgetBase
{
    public override WidgetManifest Manifest { get; } = CreateManifest(
        new Guid("2b8d5f71-9c34-4a06-8e2b-f61c7d3a5e90"),
        "Spotify: Aleatório",
        "Liga e desliga a ordem aleatória. Fica verde quando ligada. Precisa da conta Premium conectada.",
        WidgetSize.Mini, WidgetSize.Small, WidgetSize.Wide);

    public override ValueTask<WidgetFrame?> GetPreviewAsync(WidgetSize size, PixelSize pixelSize, CancellationToken cancellationToken) =>
        ValueTask.FromResult<WidgetFrame?>(Renderer.RenderButton(pixelSize, Theme, Glyph.Shuffle, "Aleatório", null, false));

    public override ValueTask<IWidgetInstance> CreateInstanceAsync(IWidgetContext context, CancellationToken cancellationToken) =>
        ValueTask.FromResult<IWidgetInstance>(new ShuffleInstance(context));
}

public sealed class ShuffleInstance : SpotifyInstanceBase
{
    private bool _pressed;

    public ShuffleInstance(IWidgetContext context) : base(context) =>
        _ = LoopAsync(TimeSpan.FromSeconds(5), () => Task.CompletedTask);

    public override ValueTask<WidgetFrame> RenderAsync(RenderReason reason, CancellationToken cancellationToken)
    {
        var on = Account.Player?.Shuffle == true;
        var detail = Toast ?? (!Account.Connected ? "Conecte a conta" : on ? "Ligado" : "Desligado");
        return ValueTask.FromResult(Renderer.RenderButton(Context.PixelSize, Context.Theme, Glyph.Shuffle, "Aleatório", detail, on || _pressed));
    }

    public override async ValueTask OnTouchAsync(TouchEvent touch, CancellationToken cancellationToken)
    {
        switch (touch.Kind)
        {
            case TouchKind.PressStarted:
                _pressed = true;
                Context.RequestRender();
                break;
            case TouchKind.PressEnded:
                _pressed = false;
                Context.RequestRender();
                break;
            case TouchKind.Tap when await RequireAccountAsync().ConfigureAwait(false):
                ShowToast(await Account.SetShuffleAsync(Account.Player?.Shuffle != true).ConfigureAwait(false));
                break;
        }
    }
}

// ---------------------------------------------------------------------- Botões

/// <summary>Botão de um toque, aceso enquanto o dedo está em cima.</summary>
public abstract class ButtonInstance(IWidgetContext context) : SpotifyInstanceBase(context)
{
    private bool _pressed;

    protected abstract Glyph CurrentGlyph { get; }
    protected abstract string CurrentLabel { get; }
    protected abstract Task RunAsync();

    public override ValueTask<WidgetFrame> RenderAsync(RenderReason reason, CancellationToken cancellationToken)
    {
        var np = Session.Current;
        var detail = np.HasSession ? (string.IsNullOrWhiteSpace(np.Title) ? null : np.Title) : "Nada tocando";
        return ValueTask.FromResult(Renderer.RenderButton(Context.PixelSize, Context.Theme, CurrentGlyph, CurrentLabel, detail, _pressed));
    }

    public override async ValueTask OnTouchAsync(TouchEvent touch, CancellationToken cancellationToken)
    {
        switch (touch.Kind)
        {
            case TouchKind.PressStarted:
                _pressed = true;
                Context.RequestRender();
                break;
            case TouchKind.PressEnded:
                _pressed = false;
                Context.RequestRender();
                break;
            case TouchKind.Tap:
                await RunAsync().ConfigureAwait(false);
                break;
        }
    }
}

public sealed class PlayPauseWidget : SpotifyWidgetBase
{
    public override WidgetManifest Manifest { get; } = CreateManifest(
        new Guid("a3c7e2d4-1f58-4b6a-8e3d-6c9b0f2a4e71"),
        "Spotify: Tocar/Pausar",
        "Toque pausa ou volta a tocar. Sem nada tocando, abre o Spotify.",
        WidgetSize.Mini, WidgetSize.Small, WidgetSize.Wide);

    public override ValueTask<WidgetFrame?> GetPreviewAsync(WidgetSize size, PixelSize pixelSize, CancellationToken cancellationToken) =>
        ValueTask.FromResult<WidgetFrame?>(Renderer.RenderButton(pixelSize, Theme, Glyph.Play, "Tocar", null, false));

    public override ValueTask<IWidgetInstance> CreateInstanceAsync(IWidgetContext context, CancellationToken cancellationToken) =>
        ValueTask.FromResult<IWidgetInstance>(new PlayPauseInstance(context));
}

public sealed class PlayPauseInstance(IWidgetContext context) : ButtonInstance(context)
{
    protected override Glyph CurrentGlyph => Session.Current.IsPlaying ? Glyph.Pause : Glyph.Play;
    protected override string CurrentLabel => Session.Current.IsPlaying ? "Pausar" : "Tocar";
    protected override Task RunAsync() => Session.TogglePlayPauseAsync();
}

public sealed class NextWidget : SpotifyWidgetBase
{
    public override WidgetManifest Manifest { get; } = CreateManifest(
        new Guid("e8146b0a-92d3-4f7c-b5e1-3a7d9c6f0b28"),
        "Spotify: Próxima",
        "Toque pula para a próxima música.",
        WidgetSize.Mini, WidgetSize.Small, WidgetSize.Wide);

    public override ValueTask<WidgetFrame?> GetPreviewAsync(WidgetSize size, PixelSize pixelSize, CancellationToken cancellationToken) =>
        ValueTask.FromResult<WidgetFrame?>(Renderer.RenderButton(pixelSize, Theme, Glyph.Next, "Próxima", null, false));

    public override ValueTask<IWidgetInstance> CreateInstanceAsync(IWidgetContext context, CancellationToken cancellationToken) =>
        ValueTask.FromResult<IWidgetInstance>(new NextInstance(context));
}

public sealed class NextInstance(IWidgetContext context) : ButtonInstance(context)
{
    protected override Glyph CurrentGlyph => Glyph.Next;
    protected override string CurrentLabel => "Próxima";
    protected override Task RunAsync() => Session.NextAsync();
}

public sealed class PreviousWidget : SpotifyWidgetBase
{
    public override WidgetManifest Manifest { get; } = CreateManifest(
        new Guid("4d92a6f1-0c3b-4e85-a7f2-9b1e5d8c3a64"),
        "Spotify: Anterior",
        "Toque volta para a música anterior (ou para o começo da atual, como no Spotify).",
        WidgetSize.Mini, WidgetSize.Small, WidgetSize.Wide);

    public override ValueTask<WidgetFrame?> GetPreviewAsync(WidgetSize size, PixelSize pixelSize, CancellationToken cancellationToken) =>
        ValueTask.FromResult<WidgetFrame?>(Renderer.RenderButton(pixelSize, Theme, Glyph.Previous, "Anterior", null, false));

    public override ValueTask<IWidgetInstance> CreateInstanceAsync(IWidgetContext context, CancellationToken cancellationToken) =>
        ValueTask.FromResult<IWidgetInstance>(new PreviousInstance(context));
}

public sealed class PreviousInstance(IWidgetContext context) : ButtonInstance(context)
{
    protected override Glyph CurrentGlyph => Glyph.Previous;
    protected override string CurrentLabel => "Anterior";
    protected override Task RunAsync() => Session.PreviousAsync();
}

// ---------------------------------------------------------------------- Letra

public sealed class LyricsWidget : SpotifyWidgetBase
{
    public override WidgetManifest Manifest { get; } = CreateManifest(
        new Guid("9e4c2b17-5a83-4f6d-b1e0-7c3d8a2f6e15"),
        "Spotify: Letra",
        "Letra sincronizada da música que está tocando (no PC ou no celular), linha por linha. Toque para tela cheia.",
        WidgetSize.Wide, WidgetSize.Large, new WidgetSize(6, 2), new WidgetSize(6, 4), new WidgetSize(6, 6), new WidgetSize(10, 4))
        .WithFullscreen();

    private static readonly LyricsResult SampleLyrics = new("", [new(TimeSpan.Zero, "Primeira linha da letra"),
        new(TimeSpan.FromSeconds(20), "A linha que está tocando agora"), new(TimeSpan.FromSeconds(40), "A próxima linha")], true, false, false);

    public override ValueTask<WidgetFrame?> GetPreviewAsync(WidgetSize size, PixelSize pixelSize, CancellationToken cancellationToken) =>
        ValueTask.FromResult<WidgetFrame?>(Renderer.RenderLyricsWidget(pixelSize, Theme, new NowPlaying(true, true, "Nome da música",
            "Artista", false, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(200), DateTimeOffset.MinValue, null, ""), DateTimeOffset.UtcNow,
            SampleLyrics, false));

    public override ValueTask<IWidgetInstance> CreateInstanceAsync(IWidgetContext context, CancellationToken cancellationToken) =>
        ValueTask.FromResult<IWidgetInstance>(new LyricsInstance(context));
}

public sealed class LyricsInstance : SpotifyInstanceBase
{
    private bool _fullscreen;

    public LyricsInstance(IWidgetContext context) : base(context)
    {
        Lyrics.Shared.Changed += OnChanged;
        _ = LoopAsync(TimeSpan.FromMilliseconds(250), () =>
        {
            if (NowPlayingInstance.Current(Context.Host.Time.GetUtcNow()).np.IsPlaying)
                Context.RequestRender();
            return Task.CompletedTask;
        });
    }

    public override ValueTask<WidgetFrame> RenderAsync(RenderReason reason, CancellationToken cancellationToken)
    {
        var now = Context.Host.Time.GetUtcNow();
        var (np, _) = NowPlayingInstance.Current(now);
        var lyrics = np.HasSession ? Lyrics.Shared.For(np) : null;
        return ValueTask.FromResult(Renderer.RenderLyricsWidget(Context.PixelSize, Context.Theme, np, now, lyrics, _fullscreen));
    }

    public override ValueTask OnFullscreenChangedAsync(bool fullscreen, CancellationToken cancellationToken)
    {
        _fullscreen = fullscreen;
        Context.RequestRender();
        return ValueTask.CompletedTask;
    }

    public override async ValueTask OnTouchAsync(TouchEvent touch, CancellationToken cancellationToken)
    {
        if (touch.Kind == TouchKind.Tap)
            await Context.RequestFullscreenAsync(!_fullscreen, cancellationToken).ConfigureAwait(false);
    }

    public override ValueTask DisposeAsync()
    {
        Lyrics.Shared.Changed -= OnChanged;
        return base.DisposeAsync();
    }
}

// ---------------------------------------------------------------------- Aparelhos (Spotify Connect)

public sealed class DevicesWidget : SpotifyWidgetBase
{
    public override WidgetManifest Manifest { get; } = CreateManifest(
        new Guid("3c8e1f59-7b24-4d0a-9f36-5e2a8c7d1b04"),
        "Spotify: Aparelhos",
        "Mostra onde o Spotify está tocando (este PC, celular, caixa, TV). Toque para escolher outro aparelho e passar " +
        "a música para ele, como o botão Conectar do Spotify. Pede a conta (Premium) conectada.",
        WidgetSize.Mini, WidgetSize.Small, WidgetSize.Wide).WithFullscreen();

    public override ValueTask<WidgetFrame?> GetPreviewAsync(WidgetSize size, PixelSize pixelSize, CancellationToken cancellationToken) =>
        ValueTask.FromResult<WidgetFrame?>(Renderer.RenderDeviceCard(pixelSize, Theme, "Smartphone", "iPhone", true, false));

    public override ValueTask<IWidgetInstance> CreateInstanceAsync(IWidgetContext context, CancellationToken cancellationToken) =>
        ValueTask.FromResult<IWidgetInstance>(new DevicesInstance(context));
}

public sealed class DevicesInstance : SpotifyInstanceBase
{
    private bool _pressed;
    private bool _fullscreen;
    private OverlayState? _overlay;
    private Hit _listPressed;
    private int _pressedRow = -1;

    public DevicesInstance(IWidgetContext context) : base(context) =>
        _ = LoopAsync(TimeSpan.FromSeconds(3), () => Task.CompletedTask);

    public override ValueTask<WidgetFrame> RenderAsync(RenderReason reason, CancellationToken cancellationToken)
    {
        if (_overlay is { } overlay)
        {
            var view = new PlayerView(Session.Current, Context.Host.Time.GetUtcNow(), default, _listPressed, false, null, null, true, true,
                overlay, _pressedRow, Toast);
            return ValueTask.FromResult(Renderer.RenderNowPlaying(Context.PixelSize, Context.Theme, view));
        }
        var p = Account.Player;
        var kind = p is null ? null : p.IsLocal ? "local" : p.DeviceType;
        var name = !Account.Connected ? null : p is null ? "" : p.IsLocal && Session.Current.HasSession ? "Este PC" : p.DeviceName;
        return ValueTask.FromResult(Renderer.RenderDeviceCard(Context.PixelSize, Context.Theme, kind, name, p?.IsPlaying == true, _pressed, Toast));
    }

    public override async ValueTask OnFullscreenChangedAsync(bool fullscreen, CancellationToken cancellationToken)
    {
        _fullscreen = fullscreen;
        if (!fullscreen)
            _overlay = null;
        Context.RequestRender();
        await Task.CompletedTask.ConfigureAwait(false);
    }

    public override async ValueTask OnTouchAsync(TouchEvent touch, CancellationToken cancellationToken)
    {
        if (_overlay is not null)
        {
            await OnListTouchAsync(touch).ConfigureAwait(false);
            return;
        }
        switch (touch.Kind)
        {
            case TouchKind.PressStarted:
                _pressed = true;
                Context.RequestRender();
                break;
            case TouchKind.PressEnded:
                _pressed = false;
                Context.RequestRender();
                break;
            case TouchKind.Tap:
                if (await RequireAccountAsync().ConfigureAwait(false))
                    await OpenAsync().ConfigureAwait(false);
                break;
        }
    }

    private async Task OpenAsync()
    {
        if (!_fullscreen && await Context.RequestFullscreenAsync(true, Context.Stopping).ConfigureAwait(false))
            _fullscreen = true;
        _overlay = new OverlayState(OverlayKind.Devices, "Tocar em", "Escolha o aparelho onde o Spotify vai tocar", null, 0, null);
        Context.RequestRender();
        try
        {
            var items = await Account.GetDevicesAsync().ConfigureAwait(false);
            if (_overlay is not null)
                _overlay = _overlay with
                {
                    Items = items,
                    Error = items.Count == 0 ? "Nenhum aparelho com o Spotify aberto. Abra o Spotify no celular ou no PC." : null,
                };
        }
        catch (Exception ex)
        {
            if (_overlay is not null)
                _overlay = _overlay with { Error = ex is SpotifyApiException ? ex.Message : "Não deu para carregar os aparelhos" };
        }
        Context.RequestRender();
    }

    private async Task CloseAsync(string? toast)
    {
        _overlay = null;
        _listPressed = Hit.None;
        _pressedRow = -1;
        if (_fullscreen && await Context.RequestFullscreenAsync(false, Context.Stopping).ConfigureAwait(false))
            _fullscreen = false;
        ShowToast(toast);
        Context.RequestRender();
    }

    private async Task OnListTouchAsync(TouchEvent touch)
    {
        var overlay = _overlay!;
        var layout = ListLayout.For(Context.PixelSize);
        var (hit, row) = layout.HitTest(touch.X, touch.Y);
        var count = overlay.Items?.Count ?? 0;
        var pages = Math.Max(1, (count + layout.PerPage - 1) / layout.PerPage);
        var index = overlay.Page * layout.PerPage + row;
        var rowValid = hit == Hit.ListRow && overlay.Items is not null && index < count;
        switch (touch.Kind)
        {
            case TouchKind.PressStarted:
                _listPressed = hit;
                _pressedRow = rowValid ? row : -1;
                Context.RequestRender();
                break;
            case TouchKind.PressEnded:
                _listPressed = Hit.None;
                _pressedRow = -1;
                Context.RequestRender();
                break;
            case TouchKind.Tap when hit == Hit.ListClose:
                await CloseAsync(null).ConfigureAwait(false);
                break;
            case TouchKind.Tap when hit == Hit.ListPrev:
            case TouchKind.SwipeRight:
                if (overlay.Page > 0)
                    _overlay = overlay with { Page = overlay.Page - 1 };
                Context.RequestRender();
                break;
            case TouchKind.Tap when hit == Hit.ListNext:
            case TouchKind.SwipeLeft:
                if (overlay.Page < pages - 1)
                    _overlay = overlay with { Page = overlay.Page + 1 };
                Context.RequestRender();
                break;
            case TouchKind.Tap when rowValid:
                var item = overlay.Items![index];
                await CloseAsync(null).ConfigureAwait(false); // fecha antes: toque duplo não manda duas vezes
                ShowToast(item.Active ? "Já está tocando em " + item.Title : await Account.TransferAsync(item).ConfigureAwait(false));
                break;
        }
    }
}

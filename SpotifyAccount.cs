using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace SpotifyWidget;

/// <summary>Uma linha das listas na tela (playlists, dispositivos, fila, artistas).</summary>
/// <remarks>Na fila: <c>Kind</c> é "history" (tocou antes), "current" ou "queue"; <c>Index</c> é a posição na fila
/// (0 = a próxima) e <c>Context</c> a playlist/álbum de onde a música tocou.</remarks>
public sealed record ListItem(string Id, string Title, string Subtitle, string? ImageUrl, bool Active = false, string? Kind = null,
    int Index = -1, string? Context = null, TrackMeta? Meta = null);

/// <summary>
/// O que a tela da playlist usa para ordenar e filtrar. <see cref="Position"/> é a ordem original;
/// <see cref="Group"/> e <see cref="Date"/> são dos itens da página do artista (playlist, album, single, compilation).
/// </summary>
public sealed record TrackMeta(IReadOnlyList<string> Artists, string Album, long DurationMs, DateTimeOffset? AddedAt, int Position,
    string? Group = null, string? Date = null);

/// <summary>Cabeçalho e itens de uma playlist, álbum, das Curtidas ou de um artista, como o Spotify mostra.</summary>
/// <summary>Um lugar do "Salvar em": playlist (Id = id da playlist) ou as Curtidas.</summary>
public sealed record SaveTarget(string Id, string Name, string Subtitle, string? ImageUrl, bool Liked = false);

public sealed record ContextPage(string Label, string Title, string? Owner, string? Details, string? ImageUrl, int Total,
    IReadOnlyList<ListItem> Items, bool Artist = false);

/// <summary>Faixa tocando agora, como a API do Spotify conhece.</summary>
public sealed record TrackInfo(string Uri, string Title, string Artists, string Album, TimeSpan Duration, string? ImageUrl, string? Url, bool? Liked);

/// <summary>Estado do player do Spotify na conta (em qualquer aparelho), lido de <c>me/player</c>.</summary>
public sealed record PlayerState(
    string? DeviceId,
    string DeviceName,
    string DeviceType,
    bool IsLocal,
    bool IsPlaying,
    bool Shuffle,
    string Repeat,
    int? VolumePercent,
    bool SupportsVolume,
    TimeSpan Progress,
    DateTimeOffset ReadAt,
    string? ContextUri,
    TrackInfo? Track)
{
    public TimeSpan ProgressNow(DateTimeOffset now) =>
        IsPlaying && Track is { } t ? TimeSpan.FromTicks(Math.Min((Progress + (now - ReadAt)).Ticks, t.Duration.Ticks)) : Progress;
}

/// <summary>
/// Conta do Spotify do plugin inteiro: Client ID do app do Developer Dashboard e o token (PKCE, sem client secret).
/// O token fica criptografado com DPAPI (só o seu usuário do Windows lê) em
/// <c>%LOCALAPPDATA%\OpenWigiDash\WidgetData\Spotify\account.json</c>.
/// Os comandos do player (aleatório, repetir, trocar de aparelho, tocar playlist) só funcionam com Premium.
/// </summary>
public sealed class SpotifyAccount
{
    public static SpotifyAccount Shared { get; } = new();

    public const int CallbackPort = 43827;
    public static string RedirectUri => $"http://127.0.0.1:{CallbackPort}/callback";

    private static readonly string[] ScopeList =
    [
        "user-read-currently-playing", "user-read-playback-state", "user-modify-playback-state",
        "user-library-read", "user-library-modify", "user-follow-read", "user-read-recently-played",
        "playlist-read-private", "playlist-read-collaborative", "playlist-modify-private", "playlist-modify-public",
    ];
    private static string Scopes => string.Join(' ', ScopeList);

    private static readonly byte[] Entropy = "OpenWigiDash.SpotifyWidget"u8.ToArray();
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly string _path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "OpenWigiDash", "WidgetData", "Spotify", "account.json");
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private readonly SemaphoreSlim _pollGate = new(1, 1);
    private readonly Lock _lock = new();
    private Token? _token;
    private bool _loaded;
    private string? _userId;
    private string? _likedUri;
    // Músicas que passaram desde que o plugin abriu (a mais recente primeiro). O histórico do Spotify demora minutos.
    private readonly List<ListItem> _sessionHistory = [];
    private bool? _liked;
    private DateTimeOffset _lastPoll = DateTimeOffset.MinValue;
    private long _commandSerial; // sobe a cada comando: leitura começada antes dele está velha
    private DateTimeOffset _backoffUntil = DateTimeOffset.MinValue;
    private CancellationTokenSource? _login;

    public ILogger? Logger { get; set; }

    /// <summary>Conta, player ou estado do login mudou.</summary>
    public event Action? Changed;

    /// <summary>Último estado do player lido da API; <c>null</c> = sem conta ou nada tocando em nenhum aparelho.</summary>
    public PlayerState? Player { get; private set; }

    /// <summary>Faixa atual com o "curtida?" já conferido.</summary>
    public TrackInfo? Track => Player?.Track is { } t ? t with { Liked = t.Uri == _likedUri ? _liked : null } : null;

    /// <summary>Último erro para mostrar na página do plugin; <c>null</c> = tudo certo.</summary>
    public string? Status { get; private set; }

    public bool LoggingIn => _login is { IsCancellationRequested: false };

    public string ClientId
    {
        get
        {
            try
            {
                return Load().ClientId ?? "";
            }
            catch (IOException)
            {
                return "";
            }
        }
        set
        {
            lock (_lock)
            {
                var file = Load();
                var id = value.Trim();
                // token de outro app não vale para este
                Save(file with { ClientId = id, Token = file.ClientId == id ? file.Token : null });
                if (file.ClientId != id)
                {
                    _token = null;
                    _userId = null;
                }
            }
        }
    }

    public bool Connected => CurrentToken() is not null;

    /// <summary>Conectado antes das funções novas: falta permissão (ex.: aleatório, aparelhos). Conectar de novo resolve.</summary>
    public bool NeedsReconnect => MissingScopes.Count > 0;

    /// <summary>Permissões pedidas que o token não tem.</summary>
    public IReadOnlyList<string> MissingScopes => CurrentToken() is { Scope: { } granted }
        ? ScopeList.Where(s => !granted.Split(' ').Contains(s)).ToList()
        : [];

    // ------------------------------------------------------------------ Login

    /// <summary>Abre o navegador para autorizar e espera a volta em 127.0.0.1. Devolve se conectou.</summary>
    public async Task<bool> LoginAsync()
    {
        var clientId = ClientId;
        if (string.IsNullOrWhiteSpace(clientId))
        {
            SetStatus("Cole o Client ID do app antes de conectar.");
            return false;
        }

        _login?.Cancel();
        var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        _login = cts;
        SetStatus(null);
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(48));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = Base64Url(RandomNumberGenerator.GetBytes(16));

        TcpListener? listener = null;
        try
        {
            listener = new TcpListener(IPAddress.Loopback, CallbackPort);
            listener.Start();
            var url = "https://accounts.spotify.com/authorize?" + Query(new()
            {
                ["client_id"] = clientId,
                ["response_type"] = "code",
                ["redirect_uri"] = RedirectUri,
                ["code_challenge_method"] = "S256",
                ["code_challenge"] = challenge,
                ["state"] = state,
                ["scope"] = Scopes,
            });
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            Changed?.Invoke();

            while (true)
            {
                using var client = await listener.AcceptTcpClientAsync(cts.Token).ConfigureAwait(false);
                string path;
                Dictionary<string, string> query;
                // O navegador às vezes abre uma conexão e não manda nada (pré-conexão). Espera no máximo 5 s por ela e
                // segue para a próxima, senão a volta de verdade do Spotify fica na fila até o tempo acabar.
                using (var read = CancellationTokenSource.CreateLinkedTokenSource(cts.Token))
                {
                    read.CancelAfter(TimeSpan.FromSeconds(5));
                    try
                    {
                        (path, query) = await ReadRequestAsync(client, read.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (!cts.IsCancellationRequested && ex is OperationCanceledException or IOException or SocketException)
                    {
                        continue;
                    }
                }
                if (path.Length == 0)
                    continue;
                if (path != "/callback")
                {
                    await RespondAsync(client, 404, "").ConfigureAwait(false);
                    continue;
                }
                if (query.GetValueOrDefault("state") != state)
                {
                    await RespondAsync(client, 400, "Pedido de outro login. Volte ao OpenWigiDash e tente de novo.").ConfigureAwait(false);
                    continue;
                }
                if (query.GetValueOrDefault("error") is { } error)
                {
                    await RespondAsync(client, 200, "O Spotify não autorizou: " + error + ". Pode fechar esta aba.").ConfigureAwait(false);
                    SetStatus(error == "access_denied" ? "Você cancelou a autorização." : "O Spotify recusou: " + error);
                    return false;
                }

                var token = await RequestTokenAsync(new()
                {
                    ["client_id"] = clientId,
                    ["grant_type"] = "authorization_code",
                    ["code"] = query.GetValueOrDefault("code") ?? "",
                    ["redirect_uri"] = RedirectUri,
                    ["code_verifier"] = verifier,
                }, null, cts.Token).ConfigureAwait(false);
                SaveToken(token);
                ForgetSession();
                await RespondAsync(client, 200, "Spotify conectado ao OpenWigiDash. Pode fechar esta aba.").ConfigureAwait(false);
                SetStatus(null);
                _likedUri = null;
                _userId = null;
                _ = PollAsync(force: true);
                return true;
            }
        }
        catch (OperationCanceledException)
        {
            SetStatus("O tempo para autorizar acabou. Tente de novo.");
            return false;
        }
        catch (SocketException)
        {
            SetStatus($"A porta {CallbackPort} está em uso: outro usuário do Windows (ou outro programa) pode estar conectando o " +
                "Spotify agora. Espere 1 minuto e tente de novo.");
            return false;
        }
        catch (Exception ex)
        {
            Logger?.LogWarning(ex, "Login no Spotify falhou.");
            SetStatus(ex.Message);
            return false;
        }
        finally
        {
            listener?.Stop();
            if (ReferenceEquals(_login, cts))
                _login = null;
            cts.Dispose();
            Changed?.Invoke();
        }
    }

    /// <summary>Troca de conta: o histórico e a curtida da anterior não valem mais.</summary>
    private void ForgetSession()
    {
        Premium = null;
        lock (_sessionHistory)
            _sessionHistory.Clear();
        _likedUri = null;
        _liked = null;
        LastStartedUri = null;
    }

    public void Disconnect()
    {
        lock (_lock)
        {
            _token = null;
            _userId = null;
            Save(Load() with { Token = null });
        }
        ForgetSession();
        Player = null;
        SetStatus(null);
    }

    // ------------------------------------------------------------------ Estado do player

    /// <summary>
    /// Lê <c>me/player</c> (aparelho, aleatório, repetir, volume, faixa) e, quando a faixa muda, se ela está curtida.
    /// Sem <paramref name="force"/>, no máximo uma vez a cada <paramref name="minAge"/> (padrão 3 s).
    /// </summary>
    public async Task PollAsync(bool force = false, TimeSpan? minAge = null)
    {
        if (!Connected)
        {
            if (Player is not null)
            {
                Player = null;
                Changed?.Invoke();
            }
            return;
        }
        var now = DateTimeOffset.UtcNow;
        if (now < _backoffUntil || (!force && now - _lastPoll < (minAge ?? TimeSpan.FromSeconds(3))))
            return;
        if (!await _pollGate.WaitAsync(0).ConfigureAwait(false))
            return;
        try
        {
            _lastPoll = now;
            var serial = Interlocked.Read(ref _commandSerial);
            var json = await RequestAsync(HttpMethod.Get, "me/player?additional_types=track,episode", null).ConfigureAwait(false);
            var player = ParsePlayer(json);
            if (Player is { Track: { } old } previous && player?.Track?.Uri != old.Uri && player?.Track is not null)
            {
                lock (_sessionHistory)
                {
                    _sessionHistory.RemoveAll(h => h.Id == old.Uri);
                    _sessionHistory.Insert(0, new ListItem(old.Uri, old.Title, "Tocou antes · " + old.Artists, old.ImageUrl, false,
                        "history", -1, previous.ContextUri));
                    if (_sessionHistory.Count > 20)
                        _sessionHistory.RemoveAt(20);
                }
            }
            if (player?.Track is { } track && track.Uri != _likedUri)
            {
                _likedUri = track.Uri;
                _liked = null;
                try
                {
                    _liked = await IsLikedAsync(track.Uri).ConfigureAwait(false);
                }
                catch (SpotifyApiException)
                {
                }
            }
            // Um comando chegou enquanto lia: esta leitura é de antes dele e desfaria o que o botão mostrou.
            if (Interlocked.Read(ref _commandSerial) == serial)
                Player = player;
            if (IsLiked(LastStartedUri) && player?.ContextUri is { } liked && !IsLiked(liked) &&
                DateTimeOffset.UtcNow - _likedStartedAt < TimeSpan.FromSeconds(20))
                LikedContextUri = liked;
        }
        catch (SpotifyApiException ex) when (ex.Status == 429)
        {
            _backoffUntil = DateTimeOffset.UtcNow + (ex.RetryAfter ?? TimeSpan.FromSeconds(30));
        }
        catch (Exception ex)
        {
            Logger?.LogDebug(ex, "Não deu para ler o player.");
        }
        finally
        {
            _pollGate.Release();
        }
        Changed?.Invoke();
    }

    /// <summary>Lê de novo logo depois de um comando, para o widget mostrar o resultado.</summary>
    private void PollSoon()
    {
        Interlocked.Increment(ref _commandSerial);
        _ = Task.Run(async () =>
        {
            // Se outra leitura estiver no meio, a forçada é pulada: tenta algumas vezes.
            for (var i = 0; i < 4; i++)
            {
                await Task.Delay(450).ConfigureAwait(false);
                var before = _lastPoll;
                await PollAsync(force: true).ConfigureAwait(false);
                if (_lastPoll != before)
                    break;
            }
        });
    }

    internal static PlayerState? ParsePlayer(JsonNode? json)
    {
        if (json is null)
            return null; // 204: nada tocando em nenhum aparelho
        var device = json["device"];
        var item = json["item"];
        TrackInfo? track = null;
        if (item?["uri"]?.GetValue<string>() is { } uri)
        {
            var isEpisode = item["type"]?.GetValue<string>() == "episode";
            var artists = isEpisode
                ? item["show"]?["name"]?.GetValue<string>() ?? ""
                : string.Join(", ", (item["artists"] as JsonArray ?? []).Select(a => a?["name"]?.GetValue<string>()).Where(n => n is not null));
            var album = isEpisode ? "" : item["album"]?["name"]?.GetValue<string>() ?? "";
            var images = isEpisode ? item["images"] ?? item["show"]?["images"] : item["album"]?["images"];
            track = new TrackInfo(uri, item["name"]?.GetValue<string>() ?? "", artists, album,
                TimeSpan.FromMilliseconds(item["duration_ms"]?.GetValue<double>() ?? 0), PickImage(images, 300),
                item["external_urls"]?["spotify"]?.GetValue<string>(), null);
        }
        var name = device?["name"]?.GetValue<string>() ?? "";
        var type = device?["type"]?.GetValue<string>() ?? "";
        return new PlayerState(
            device?["id"]?.GetValue<string>(),
            name,
            type,
            IsThisPc(name, type),
            json["is_playing"]?.GetValue<bool>() == true,
            json["shuffle_state"]?.GetValue<bool>() == true,
            json["repeat_state"]?.GetValue<string>() ?? "off",
            device?["volume_percent"] is JsonValue v && v.TryGetValue<int>(out var vol) ? vol : null,
            device?["supports_volume"]?.GetValue<bool>() != false,
            TimeSpan.FromMilliseconds(json["progress_ms"]?.GetValue<double>() ?? 0),
            DateTimeOffset.UtcNow,
            json["context"]?["uri"]?.GetValue<string>(),
            track);
    }

    /// <summary>O Spotify do PC aparece com o nome do computador.</summary>
    private static bool IsThisPc(string name, string type) =>
        type.Equals("Computer", StringComparison.OrdinalIgnoreCase) &&
        name.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase);

    private async Task<bool?> IsLikedAsync(string uri)
    {
        var answer = await RequestAsync(HttpMethod.Get, "me/library/contains?uris=" + Uri.EscapeDataString(uri), null).ConfigureAwait(false);
        return answer is JsonArray { Count: > 0 } list ? list[0]?.GetValue<bool>() : null;
    }

    // ------------------------------------------------------------------ Premium

    public const string NoPremiumText = "Precisa do Spotify Premium";

    /// <summary>
    /// A conta é Premium? O Spotify não informa mais o plano para apps novos, então o plugin aprende: um comando de player
    /// que deu certo prova que sim; a recusa PREMIUM_REQUIRED prova que não. <c>null</c> = ainda não sabe.
    /// </summary>
    public bool? Premium { get; private set; }

    private DateTimeOffset _premiumAt;

    private void NotePremium(bool premium)
    {
        _premiumAt = DateTimeOffset.UtcNow;
        if (Premium == premium)
            return;
        Premium = premium;
        Changed?.Invoke();
    }

    /// <summary>
    /// Sem Premium (já recusado há pouco): devolve o aviso em vez de mandar o comando. A cada 10 min deixa tentar de novo,
    /// caso a conta tenha virado Premium.
    /// </summary>
    private string? PremiumGate() =>
        Premium == false && DateTimeOffset.UtcNow - _premiumAt < TimeSpan.FromMinutes(10) ? NoPremiumText : null;

    /// <summary>Sem Premium dá para abrir no app do PC (lá a pessoa toca com um clique).</summary>
    private static string OpenInApp(string uri)
    {
        try
        {
            Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
            return "Sem Premium não toca pelo painel. Abri no Spotify do PC";
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return NoPremiumText;
        }
    }

    // ------------------------------------------------------------------ Comandos (Premium)

    public async Task<string?> ToggleLikeAsync()
    {
        if (!Connected)
            return "Conecte o Spotify na página do plugin";
        if (Track is not { } track)
            return "Não achei a música no Spotify";
        var like = track.Liked != true;
        return await RunAsync(async () =>
        {
            await RequestAsync(like ? HttpMethod.Put : HttpMethod.Delete, "me/library?uris=" + Uri.EscapeDataString(track.Uri), null).ConfigureAwait(false);
            _likedUri = track.Uri;
            _liked = like;
            Changed?.Invoke();
        }, like ? "Adicionada às Curtidas" : "Removida das Curtidas").ConfigureAwait(false);
    }

    public Task<string?> SetShuffleAsync(bool on) => CommandAsync(HttpMethod.Put, $"me/player/shuffle?state={(on ? "true" : "false")}",
        null, on ? "Aleatório ligado" : "Aleatório desligado", p => p with { Shuffle = on });

    /// <summary>Repetir: off → context (tudo) → track (uma) → off, como no Spotify.</summary>
    public Task<string?> CycleRepeatAsync()
    {
        var next = Player?.Repeat switch { "off" => "context", "context" => "track", _ => "off" };
        var text = next switch { "context" => "Repetir tudo", "track" => "Repetir esta música", _ => "Repetir desligado" };
        return CommandAsync(HttpMethod.Put, "me/player/repeat?state=" + next, null, text, p => p with { Repeat = next });
    }

    public Task<string?> PlayPauseAsync() => Player is { IsPlaying: true }
        ? CommandAsync(HttpMethod.Put, "me/player/pause", null, null, p => p with { IsPlaying = false, Progress = p.ProgressNow(DateTimeOffset.UtcNow), ReadAt = DateTimeOffset.UtcNow })
        : CommandAsync(HttpMethod.Put, "me/player/play", null, null, p => p with { IsPlaying = true, ReadAt = DateTimeOffset.UtcNow });

    public Task<string?> NextAsync() => CommandAsync(HttpMethod.Post, "me/player/next", null, null, null);

    public Task<string?> PreviousAsync() => CommandAsync(HttpMethod.Post, "me/player/previous", null, null, null);

    public Task<string?> SeekAsync(TimeSpan position) => CommandAsync(HttpMethod.Put, $"me/player/seek?position_ms={(long)position.TotalMilliseconds}",
        null, null, p => p with { Progress = position, ReadAt = DateTimeOffset.UtcNow });

    public Task<string?> SetVolumeAsync(int percent) => CommandAsync(HttpMethod.Put, $"me/player/volume?volume_percent={Math.Clamp(percent, 0, 100)}",
        null, null, p => p with { VolumePercent = Math.Clamp(percent, 0, 100) });

    public Task<string?> TransferAsync(ListItem device) => CommandAsync(HttpMethod.Put, "me/player",
        new JsonObject { ["device_ids"] = new JsonArray(device.Id), ["play"] = true }, "Tocando em " + device.Title, null);

    /// <summary>
    /// Toca uma playlist, álbum, artista ou música. Sem nenhum aparelho ativo, acorda o Spotify do PC e toca nele.
    /// </summary>
    /// <summary>O último atalho tocado. Artista não aparece como "contexto" no Spotify, então guardamos aqui.</summary>
    public string? LastStartedUri { get; private set; }

    // ------------------------------------------------------------------ Músicas Curtidas

    /// <summary>
    /// "Músicas Curtidas" não é playlist para a API (não vem em me/playlists). O atalho guarda este endereço, que o app
    /// do Spotify também abre; para tocar vira <c>spotify:user:&lt;id&gt;:collection</c>.
    /// </summary>
    public const string LikedUri = "spotify:collection:tracks";

    public const string LikedImage = "https://misc.scdn.co/liked-songs/liked-songs-640.png";

    /// <summary>
    /// Tocando as Curtidas, o Spotify informa como contexto uma playlist própria de cada conta. O plugin aprende qual é
    /// logo depois de mandar tocar, para marcar o atalho como "tocando".
    /// </summary>
    public string? LikedContextUri { get; private set; }

    private DateTimeOffset _likedStartedAt;

    public static bool IsLiked(string? uri) => uri == LikedUri || uri?.EndsWith(":collection", StringComparison.Ordinal) == true;

    private async Task<string> UserIdAsync() =>
        _userId ??= (await RequestAsync(HttpMethod.Get, "me", null).ConfigureAwait(false))?["id"]?.GetValue<string>()
                    ?? throw new SpotifyApiException(404, "Não achei a sua conta no Spotify");

    /// <summary>O endereço que a API aceita para tocar (as Curtidas viram o "collection" da conta).</summary>
    private async Task<string> PlayableAsync(string uri)
    {
        if (!IsLiked(uri))
            return uri;
        _likedStartedAt = DateTimeOffset.UtcNow;
        return $"spotify:user:{await UserIdAsync().ConfigureAwait(false)}:collection";
    }

    public ListItem LikedItem(int? count) => new(LikedUri, "Músicas Curtidas",
        count is { } n ? $"Playlist · {n} músicas" : "Playlist", LikedImage, false, LikedUri);

    public async Task<string?> PlayUriAsync(string uri, bool shuffle)
    {
        LastStartedUri = uri;
        if (!Connected)
            return "Conecte o Spotify na página do plugin";
        if (PremiumGate() is not null)
            return OpenInApp(uri);
        var result = await RunAsync(async () =>
        {
            var playable = await PlayableAsync(uri).ConfigureAwait(false);
            var body = uri.StartsWith("spotify:track:", StringComparison.Ordinal) || uri.StartsWith("spotify:episode:", StringComparison.Ordinal)
                ? new JsonObject { ["uris"] = new JsonArray(uri) }
                : new JsonObject { ["context_uri"] = playable };
            string? deviceId = null;
            if (Player?.DeviceId is null)
                deviceId = await WakeLocalDeviceAsync().ConfigureAwait(false);
            {
                // O atalho manda: com aleatório liga, sem aleatório desliga (senão o álbum tocaria embaralhado).
                try
                {
                    await RequestAsync(HttpMethod.Put, $"me/player/shuffle?state={(shuffle ? "true" : "false")}" + (deviceId is null ? "" : "&device_id=" + deviceId), null).ConfigureAwait(false);
                }
                catch (SpotifyApiException)
                {
                }
            }
            await RequestAsync(HttpMethod.Put, "me/player/play" + (deviceId is null ? "" : "?device_id=" + deviceId), body).ConfigureAwait(false);
            PollSoon();
        }, null).ConfigureAwait(false);
        return result == NoPremiumText ? OpenInApp(uri) : result;
    }

    /// <summary>Sem aparelho ativo: acha o Spotify deste PC (abrindo o app se preciso) e devolve o id dele.</summary>
    private async Task<string?> WakeLocalDeviceAsync()
    {
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var devices = await GetDevicesAsync().ConfigureAwait(false);
            var local = devices.FirstOrDefault(d => d.Kind == "local") ?? devices.FirstOrDefault(d => d.Kind == "Computer") ?? devices.FirstOrDefault();
            if (local is not null)
                return local.Id;
            if (attempt == 0)
            {
                try
                {
                    Process.Start(new ProcessStartInfo("spotify:") { UseShellExecute = true });
                }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    throw new SpotifyApiException(404, "Abra o Spotify no PC ou no celular");
                }
            }
            await Task.Delay(1500).ConfigureAwait(false);
        }
        return null;
    }

    private async Task<string?> CommandAsync(HttpMethod method, string path, JsonNode? body, string? okText, Func<PlayerState, PlayerState>? optimistic)
    {
        if (!Connected)
            return "Conecte o Spotify na página do plugin";
        if (PremiumGate() is { } blocked)
            return blocked;
        return await RunAsync(async () =>
        {
            Interlocked.Increment(ref _commandSerial); // leituras já em andamento ficam velhas
            await RequestAsync(method, path, body).ConfigureAwait(false);
            Interlocked.Increment(ref _commandSerial);
            if (optimistic is not null && Player is { } p)
            {
                Player = optimistic(p);
                Changed?.Invoke();
            }
            PollSoon();
        }, okText).ConfigureAwait(false);
    }

    private static async Task<string?> RunAsync(Func<Task> action, string? okText)
    {
        try
        {
            await action().ConfigureAwait(false);
            return okText;
        }
        catch (SpotifyApiException ex)
        {
            return ex.Message;
        }
        catch (HttpRequestException)
        {
            return "Sem conexão com o Spotify";
        }
        catch (TaskCanceledException)
        {
            return "O Spotify demorou para responder";
        }
        catch (Exception ex)
        {
            // Nada de erro escapar para o Manager: vira aviso no card.
            SharedLogger?.LogWarning(ex, "Comando do Spotify falhou.");
            return "Não deu certo, tente de novo";
        }
    }

    private static ILogger? SharedLogger => Shared.Logger;

    // ------------------------------------------------------------------ Listas

    public async Task<IReadOnlyList<ListItem>> GetDevicesAsync()
    {
        var json = await RequestAsync(HttpMethod.Get, "me/player/devices", null).ConfigureAwait(false);
        var list = new List<ListItem>();
        foreach (var d in json?["devices"] as JsonArray ?? [])
        {
            if (d?["id"]?.GetValue<string>() is not { } id)
                continue;
            var name = d["name"]?.GetValue<string>() ?? "Aparelho";
            var type = d["type"]?.GetValue<string>() ?? "";
            var local = IsThisPc(name, type);
            var active = d["is_active"]?.GetValue<bool>() == true;
            var restricted = d["is_restricted"]?.GetValue<bool>() == true;
            var subtitle = (local ? "Este PC" : DeviceTypeText(type)) + (active ? " · tocando agora" : "") + (restricted ? " · não aceita controle" : "");
            list.Add(new ListItem(id, name, subtitle, null, active, local ? "local" : type));
        }
        return list.OrderByDescending(d => d.Active).ThenByDescending(d => d.Kind == "local").ToList();
    }

    public static string DeviceTypeText(string type) => type switch
    {
        "Computer" => "Computador",
        "Smartphone" => "Celular",
        "Tablet" => "Tablet",
        "Speaker" => "Caixa de som",
        "TV" => "TV",
        "AVR" or "STB" => "Receiver",
        "AudioDongle" => "Chromecast de áudio",
        "GameConsole" => "Videogame",
        "CastVideo" or "CastAudio" => "Chromecast",
        "Automobile" => "Carro",
        _ => "Aparelho",
    };

    /// <summary>
    /// Fila completa para a tela: as que tocaram antes (mais antiga primeiro), a atual e as próximas.
    /// </summary>
    public async Task<IReadOnlyList<ListItem>> GetQueueAsync()
    {
        var json = await RequestAsync(HttpMethod.Get, "me/player/queue?additional_types=track,episode", null).ConfigureAwait(false);
        var current = ToItem(json?["currently_playing"], "current", -1, Player?.ContextUri);
        var list = new List<ListItem>();

        try
        {
            var recent = await RequestAsync(HttpMethod.Get, "me/player/recently-played?limit=12", null).ConfigureAwait(false);
            List<ListItem> history;
            lock (_sessionHistory)
                history = _sessionHistory.Where(h => h.Id != current?.Id).Take(8).ToList();
            foreach (var entry in recent?["items"] as JsonArray ?? [])
            {
                var item = ToItem(entry?["track"], "history", -1, entry?["context"]?["uri"]?.GetValue<string>());
                // A atual às vezes já aparece como "tocada"; e a mesma música seguida só uma vez.
                if (item is null || item.Id == current?.Id || history.Any(h => h.Id == item.Id))
                    continue;
                if (history.Count >= 8)
                    break;
                history.Add(item);
            }
            history.Reverse(); // a mais antiga em cima, a última tocada logo antes da atual
            list.AddRange(history);
        }
        catch (SpotifyApiException ex)
        {
            Logger?.LogDebug(ex, "Sem histórico (conectar de novo libera).");
        }

        if (current is not null)
            list.Add(current);
        var index = 0;
        foreach (var q in json?["queue"] as JsonArray ?? [])
            if (ToItem(q, "queue", index++, null) is { } item)
                list.Add(item);
        return list;

        static ListItem? ToItem(JsonNode? t, string kind, int index, string? context)
        {
            if (t?["uri"]?.GetValue<string>() is not { } uri)
                return null;
            var episode = t["type"]?.GetValue<string>() == "episode";
            var who = episode
                ? t["show"]?["name"]?.GetValue<string>() ?? ""
                : string.Join(", ", (t["artists"] as JsonArray ?? []).Select(a => a?["name"]?.GetValue<string>()).Where(n => n is not null));
            var images = episode ? t["images"] ?? t["show"]?["images"] : t["album"]?["images"];
            var subtitle = kind switch { "current" => "Tocando agora · " + who, "history" => "Tocou antes · " + who, _ => who };
            return new ListItem(uri, t["name"]?.GetValue<string>() ?? "", subtitle, PickImage(images, 64), kind == "current", kind, index, context);
        }
    }

    /// <summary>
    /// Pula direto para uma música da fila (como tocar nela no app): avança até ela; as do meio saem da fila.
    /// </summary>
    public async Task<string?> SkipToAsync(ListItem item)
    {
        if (PremiumGate() is { } blocked)
            return blocked;
        if (item.Index < 0)
            return null;
        if (item.Index > 30)
            return "Essa está longe demais na fila";
        return await RunAsync(async () =>
        {
            // A fila pode ter andado desde que a lista abriu: acha a música de novo pelo endereço dela.
            var fresh = await RequestAsync(HttpMethod.Get, "me/player/queue", null).ConfigureAwait(false);
            var queue = (fresh?["queue"] as JsonArray ?? []).Select(q => q?["uri"]?.GetValue<string>()).ToList();
            var at = queue.IndexOf(item.Id);
            if (at < 0)
                throw new SpotifyApiException(404, "A fila mudou. Abra de novo");
            item = item with { Index = at };
            for (var i = 0; i <= item.Index; i++)
            {
                await RequestAsync(HttpMethod.Post, "me/player/next", null).ConfigureAwait(false);
                if (i < item.Index)
                    await Task.Delay(220).ConfigureAwait(false); // dá tempo do Spotify trocar antes do próximo
            }
            PollSoon();
        }, "Tocando " + item.Title).ConfigureAwait(false);
    }

    /// <summary>
    /// Volta para uma música que já tocou: toca de novo a playlist/álbum de onde ela veio, a partir dela. Se não der
    /// (ela saiu da playlist, ou veio de uma rádio), toca só ela.
    /// </summary>
    public async Task<string?> PlayFromHistoryAsync(ListItem item) => await PlayInContextAsync(item, "Voltando para " + item.Title).ConfigureAwait(false);

    /// <summary>Toca a música <c>item.Id</c> dentro da playlist/álbum <c>item.Context</c>, a partir dela (como tocar numa música dentro do Spotify).</summary>
    public async Task<string?> PlayInContextAsync(ListItem item, string? okText = null)
    {
        if (PremiumGate() is { } blocked)
            return blocked;
        okText ??= "Tocando " + item.Title;
        return await RunAsync(async () =>
        {
            var deviceId = Player?.DeviceId;
            var query = deviceId is null ? "" : "?device_id=" + deviceId;
            var played = false;
            if (item.Context is { } rawContext && !rawContext.Contains(":artist:", StringComparison.Ordinal))
            {
                var context = await PlayableAsync(rawContext).ConfigureAwait(false);
                try
                {
                    await RequestAsync(HttpMethod.Put, "me/player/play" + query,
                        new JsonObject { ["context_uri"] = context, ["offset"] = new JsonObject { ["uri"] = item.Id } }).ConfigureAwait(false);
                    played = true;
                }
                catch (SpotifyApiException ex) when (ex.Status is 400 or 404 && !ex.Message.Contains("aparelho", StringComparison.Ordinal))
                {
                }
            }
            if (!played)
                await RequestAsync(HttpMethod.Put, "me/player/play" + query, new JsonObject { ["uris"] = new JsonArray(item.Id) }).ConfigureAwait(false);
            LastStartedUri = item.Context;
            PollSoon();
        }, okText).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ Abrir playlist, álbum e artista

    /// <summary>
    /// Músicas de uma playlist ou álbum (<paramref name="contextUri"/>), como a tela da playlist no Spotify. Cada item
    /// guarda a playlist em <c>Context</c>, para tocar a partir dela. Até 200 músicas.
    /// </summary>
    public async Task<IReadOnlyList<ListItem>> GetTracksAsync(string contextUri, string? fallbackImage = null) =>
        (await GetContextPageAsync(contextUri, null, fallbackImage).ConfigureAwait(false))?.Items ?? [];

    /// <summary>Até quantas músicas a tela da playlist carrega.</summary>
    private const int MaxTracks = 2000;

    /// <summary>
    /// Playlist, álbum ou Curtidas inteiros, com o cabeçalho (dono, número de músicas e duração). A primeira página diz o
    /// total; as outras vêm em paralelo (3 por vez), então 700 músicas chegam em 2 a 3 segundos.
    /// </summary>
    public async Task<ContextPage?> GetContextPageAsync(string contextUri, string? title, string? fallbackImage = null)
    {
        var current = Player?.Track?.Uri;
        if (IsLiked(contextUri))
        {
            var me = await RequestAsync(HttpMethod.Get, "me", null).ConfigureAwait(false);
            var (rows, total) = await PagedAsync(o => $"me/tracks?limit=50&offset={o}", 50).ConfigureAwait(false);
            var items = Tracks(rows, r => r?["track"], null, null, LikedUri, current);
            return new ContextPage("Playlist", "Músicas Curtidas", me?["display_name"]?.GetValue<string>(), null, LikedImage, total, items);
        }
        var parts = contextUri.Split(':');
        if (parts.Length < 3)
            return null;
        var (type, id) = (parts[1], parts[2]);
        if (type == "album")
        {
            var album = await RequestAsync(HttpMethod.Get, $"albums/{id}", null).ConfigureAwait(false);
            var image = PickImage(album?["images"], 64) ?? fallbackImage;
            var name = album?["name"]?.GetValue<string>() ?? title ?? "";
            var rows = new List<JsonNode?>();
            var page = album?["tracks"];
            while (page is not null && rows.Count < MaxTracks)
            {
                rows.AddRange(page["items"] as JsonArray ?? []);
                if (page["next"]?.GetValue<string>() is not { } next)
                    break;
                page = await RequestAsync(HttpMethod.Get, next.Replace("https://api.spotify.com/v1/", "", StringComparison.Ordinal), null).ConfigureAwait(false);
            }
            var artists = string.Join(", ", (album?["artists"] as JsonArray ?? []).Select(a => a?["name"]?.GetValue<string>()).OfType<string>());
            var date = album?["release_date"]?.GetValue<string>() ?? "";
            var label = album?["album_type"]?.GetValue<string>() switch
            {
                "single" => (album?["total_tracks"]?.GetValue<int>() ?? 1) > 3 ? "EP" : "Single",
                "compilation" => "Coletânea",
                _ => "Álbum",
            };
            return new ContextPage(label, name, artists, date.Length >= 4 ? date[..4] : null, PickImage(album?["images"], 300) ?? fallbackImage,
                album?["total_tracks"]?.GetValue<int>() ?? rows.Count, Tracks(rows, r => r, image, name, contextUri, current));
        }
        if (type != "playlist")
            return null;
        var headTask = HeadAsync();
        var (prow, ptotal) = await PagedAsync(o => $"playlists/{id}/items?limit=50&offset={o}", 50).ConfigureAwait(false);
        var head = await headTask.ConfigureAwait(false);
        return new ContextPage("Playlist", head?["name"]?.GetValue<string>() ?? title ?? "", head?["owner"]?["display_name"]?.GetValue<string>(),
            null, PickImage(head?["images"], 300) ?? fallbackImage, ptotal, Tracks(prow, r => r?["item"] ?? r?["track"], null, null, contextUri, current));

        async Task<JsonNode?> HeadAsync()
        {
            try
            {
                return await RequestAsync(HttpMethod.Get, $"playlists/{id}?fields=name,images,owner(display_name)", null).ConfigureAwait(false);
            }
            catch (SpotifyApiException)
            {
                return null; // sem cabeçalho: usa o nome e a capa do atalho
            }
        }
    }

    /// <summary>Todas as páginas de uma lista paginada (<c>items</c> + <c>total</c>), até <see cref="MaxTracks"/>.</summary>
    private async Task<(List<JsonNode?> Rows, int Total)> PagedAsync(Func<int, string> path, int size)
    {
        var first = await RequestAsync(HttpMethod.Get, path(0), null).ConfigureAwait(false);
        var total = first?["total"]?.GetValue<int>() ?? 0;
        var rows = new List<JsonNode?>(first?["items"] as JsonArray ?? []);
        var offsets = new List<int>();
        for (var o = size; o < Math.Min(total, MaxTracks); o += size)
            offsets.Add(o);
        var pages = new JsonNode?[offsets.Count];
        await Parallel.ForEachAsync(Enumerable.Range(0, offsets.Count), new ParallelOptions { MaxDegreeOfParallelism = 3 },
            async (i, _) => pages[i] = await RequestAsync(HttpMethod.Get, path(offsets[i]), null).ConfigureAwait(false)).ConfigureAwait(false);
        foreach (var page in pages)
            rows.AddRange(page?["items"] as JsonArray ?? []);
        return (rows, total);
    }

    private static List<ListItem> Tracks(IEnumerable<JsonNode?> rows, Func<JsonNode?, JsonNode?> track, string? image, string? album,
        string context, string? current)
    {
        var list = new List<ListItem>();
        foreach (var row in rows)
        {
            DateTimeOffset? added = DateTimeOffset.TryParse(row?["added_at"]?.GetValue<string>(), out var at) ? at : null;
            if (TrackItem(track(row), image, context, current, added, album, list.Count) is { } item)
                list.Add(item);
        }
        return list;
    }

    private static ListItem? TrackItem(JsonNode? t, string? image, string context, string? current, DateTimeOffset? added = null,
        string? album = null, int position = 0)
    {
        if (t?["uri"]?.GetValue<string>() is not { } uri || t["is_local"]?.GetValue<bool>() == true)
            return null;
        var names = (t["artists"] as JsonArray ?? []).Select(a => a?["name"]?.GetValue<string>()).OfType<string>().ToList();
        var artists = string.Join(", ", names);
        var ms = t["duration_ms"]?.GetValue<long>() ?? 0;
        var time = ms > 0 ? $"{ms / 60000}:{ms / 1000 % 60:00}" : "";
        var subtitle = string.Join(" · ", new[] { artists, time }.Where(x => x.Length > 0));
        return new ListItem(uri, t["name"]?.GetValue<string>() ?? "", subtitle, PickImage(t["album"]?["images"], 64) ?? image,
            Active: uri == current, Kind: "track", Context: context,
            Meta: new TrackMeta(names, album ?? t["album"]?["name"]?.GetValue<string>() ?? "", ms, added, position));
    }

    /// <summary>
    /// Página do artista: playlists com o nome dele e os álbuns e singles (mais novos primeiro). "Mais tocadas" o
    /// Spotify não libera para apps novos.
    /// </summary>
    public async Task<IReadOnlyList<ListItem>> GetArtistPageAsync(string artistUri, string artistName)
    {
        var id = artistUri.Split(':')[^1];
        var list = new List<ListItem>();
        try
        {
            var found = await RequestAsync(HttpMethod.Get, "search?type=playlist&limit=10&q=" + Uri.EscapeDataString(artistName), null).ConfigureAwait(false);
            foreach (var p in (found?["playlists"]?["items"] as JsonArray ?? []).Where(p => p is not null))
            {
                var name = p!["name"]?.GetValue<string>() ?? "";
                if (!name.Contains(artistName, StringComparison.OrdinalIgnoreCase) || p["uri"]?.GetValue<string>() is not { } uri)
                    continue;
                var owner = p["owner"]?["display_name"]?.GetValue<string>();
                list.Add(new ListItem(uri, name, "Playlist" + (owner is null ? "" : " · " + owner), PickImage(p["images"], 64), Kind: "playlist",
                    Meta: new TrackMeta([owner ?? ""], "", 0, null, list.Count, "playlist")));
                if (list.Count == 4)
                    break;
            }
        }
        catch (SpotifyApiException)
        {
            // Sem busca: mostra só os álbuns.
        }

        var albums = new List<(string Date, ListItem Item)>();
        for (var offset = 0; offset < 60; offset += 10)
        {
            var page = await RequestAsync(HttpMethod.Get, $"artists/{id}/albums?include_groups=album,single&limit=10&offset={offset}", null).ConfigureAwait(false);
            var items = page?["items"] as JsonArray ?? [];
            foreach (var a in items)
            {
                if (a?["uri"]?.GetValue<string>() is not { } uri)
                    continue;
                var date = a["release_date"]?.GetValue<string>() ?? "";
                var group = a["album_type"]?.GetValue<string>() ?? "album";
                var kind = group switch { "single" => "Single", "compilation" => "Coletânea", _ => "Álbum" };
                var year = date.Length >= 4 ? " · " + date[..4] : "";
                albums.Add((date, new ListItem(uri, a["name"]?.GetValue<string>() ?? "", kind + year, PickImage(a["images"], 64), Kind: "album",
                    Meta: new TrackMeta([], "", 0, null, 0, group, date))));
            }
            if (items.Count < 10 || page?["next"] is null)
                break;
        }
        list.AddRange(albums.OrderByDescending(a => a.Date, StringComparer.Ordinal).Select(a => a.Item).DistinctBy(a => a.Title.ToLowerInvariant()));
        return list.Select((item, i) => item with { Meta = item.Meta! with { Position = i } }).ToList();
    }

    /// <summary>Página do artista com o cabeçalho (foto redonda, nome e quantos lançamentos).</summary>
    public async Task<ContextPage> GetArtistContextAsync(string artistUri, string artistName, string? image)
    {
        var itemsTask = GetArtistPageAsync(artistUri, artistName);
        JsonNode? artist = null;
        try
        {
            artist = await RequestAsync(HttpMethod.Get, "artists/" + artistUri.Split(':')[^1], null).ConfigureAwait(false);
        }
        catch (SpotifyApiException)
        {
        }
        var items = await itemsTask.ConfigureAwait(false);
        var playlists = items.Count(i => i.Kind == "playlist");
        var releases = items.Count - playlists;
        var details = string.Join(" · ", new[]
        {
            playlists > 0 ? (playlists == 1 ? "1 playlist" : $"{playlists} playlists") : null,
            releases > 0 ? (releases == 1 ? "1 lançamento" : $"{releases} lançamentos") : null,
        }.OfType<string>());
        return new ContextPage("Artista", artist?["name"]?.GetValue<string>() ?? artistName, null, details,
            PickImage(artist?["images"], 300) ?? image, items.Count, items, Artist: true);
    }

    /// <summary>Playlists da conta. <paramref name="editableOnly"/>: só as suas e as colaborativas (dá para pôr música).</summary>
    public async Task<IReadOnlyList<ListItem>> GetPlaylistsAsync(bool editableOnly = true)
    {
        _userId ??= (await RequestAsync(HttpMethod.Get, "me", null).ConfigureAwait(false))?["id"]?.GetValue<string>();
        var result = new List<ListItem>();
        for (var offset = 0; offset < 500; offset += 50)
        {
            var page = await RequestAsync(HttpMethod.Get, $"me/playlists?limit=50&offset={offset}", null).ConfigureAwait(false);
            if (page?["items"] is not JsonArray items || items.Count == 0)
                break;
            foreach (var p in items)
            {
                if (p?["id"]?.GetValue<string>() is not { } id)
                    continue;
                var owner = p["owner"]?["id"]?.GetValue<string>();
                var ownerName = p["owner"]?["display_name"]?.GetValue<string>();
                var collaborative = p["collaborative"]?.GetValue<bool>() == true;
                if (editableOnly && owner != _userId && !collaborative)
                    continue;
                var count = (p["items"] ?? p["tracks"])?["total"]?.GetValue<int>() ?? 0;
                var subtitle = (count == 1 ? "1 música" : $"{count} músicas") + (owner != _userId && ownerName is not null ? " · " + ownerName : "");
                result.Add(new ListItem(id, p["name"]?.GetValue<string>() ?? "(sem nome)", subtitle, PickImage(p["images"], 64), false,
                    p["uri"]?.GetValue<string>() ?? "spotify:playlist:" + id));
            }
            if (page["next"] is null)
                break;
        }
        if (!editableOnly)
        {
            // Para escolher atalho: as Curtidas primeiro, como na Sua Biblioteca do Spotify.
            int? total = null;
            try
            {
                total = (await RequestAsync(HttpMethod.Get, "me/tracks?limit=1", null).ConfigureAwait(false))?["total"]?.GetValue<int>();
            }
            catch (SpotifyApiException)
            {
            }
            result.Insert(0, LikedItem(total));
        }
        return result;
    }

    public async Task<IReadOnlyList<ListItem>> GetFollowedArtistsAsync()
    {
        var result = new List<ListItem>();
        string? after = null;
        for (var i = 0; i < 10; i++)
        {
            var page = await RequestAsync(HttpMethod.Get, "me/following?type=artist&limit=50" + (after is null ? "" : "&after=" + after), null).ConfigureAwait(false);
            var artists = page?["artists"];
            foreach (var a in artists?["items"] as JsonArray ?? [])
                if (a?["id"]?.GetValue<string>() is { } id)
                    result.Add(new ListItem(id, a["name"]?.GetValue<string>() ?? "", "Artista", PickImage(a["images"], 64), false,
                        a["uri"]?.GetValue<string>() ?? "spotify:artist:" + id));
            after = artists?["cursors"]?["after"]?.GetValue<string>();
            if (after is null)
                break;
        }
        return result.OrderBy(a => a.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>Nome e capa de um link do Spotify (playlist, álbum, artista, música ou episódio) para o atalho.</summary>
    public async Task<ListItem?> ResolveAsync(string uri)
    {
        if (IsLiked(uri))
            return LikedItem(null);
        var parts = uri.Split(':');
        if (parts.Length < 3)
            return null;
        var (kind, id) = (parts[1], parts[2]);
        var path = kind switch
        {
            "playlist" => $"playlists/{id}?fields=name,images,owner(display_name),uri",
            "album" => $"albums/{id}",
            "artist" => $"artists/{id}",
            "track" => $"tracks/{id}",
            "episode" => $"episodes/{id}",
            "show" => $"shows/{id}",
            _ => null,
        };
        if (path is null)
            return null;
        var json = await RequestAsync(HttpMethod.Get, path, null).ConfigureAwait(false);
        if (json is null)
            return null;
        var images = kind switch { "track" => json["album"]?["images"], _ => json["images"] };
        var subtitle = kind switch
        {
            "playlist" => "Playlist" + (json["owner"]?["display_name"]?.GetValue<string>() is { } o ? " · " + o : ""),
            "album" => "Álbum · " + string.Join(", ", (json["artists"] as JsonArray ?? []).Select(a => a?["name"]?.GetValue<string>())),
            "artist" => "Artista",
            "track" => "Música · " + string.Join(", ", (json["artists"] as JsonArray ?? []).Select(a => a?["name"]?.GetValue<string>())),
            "show" => "Podcast",
            _ => "Episódio",
        };
        return new ListItem(id, json["name"]?.GetValue<string>() ?? "", subtitle, PickImage(images, 300), false, uri);
    }

    /// <summary>Transforma um link colado (open.spotify.com/..., spotify:...) em URI do Spotify.</summary>
    public static string? ParseLink(string text)
    {
        text = text.Trim();
        if (text.StartsWith("spotify:", StringComparison.OrdinalIgnoreCase))
            return text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var url) || !url.Host.EndsWith("spotify.com", StringComparison.OrdinalIgnoreCase))
            return null;
        var segments = url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Where(s => !s.StartsWith("intl-", StringComparison.OrdinalIgnoreCase)).ToArray();
        return segments.Length >= 2 && segments[0] is "playlist" or "album" or "artist" or "track" or "episode" or "show"
            ? $"spotify:{segments[0]}:{segments[1]}"
            : null;
    }

    /// <summary>É um link curto do app (spotify.link/..., "Compartilhar → Copiar link" no celular)?</summary>
    public static bool IsShortLink(string text) =>
        Uri.TryCreate(text.Trim(), UriKind.Absolute, out var url) &&
        (url.Host.Equals("spotify.link", StringComparison.OrdinalIgnoreCase) || url.Host.EndsWith(".app.link", StringComparison.OrdinalIgnoreCase));

    private static readonly HttpClient ShortLinkHttp = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(8) };

    /// <summary>
    /// Como <see cref="ParseLink"/>, mas também abre links curtos (spotify.link): segue o redirecionamento ou acha o
    /// endereço open.spotify.com dentro da página. <c>null</c> se não for playlist/álbum/artista/música.
    /// </summary>
    public static async Task<string?> ParseLinkAsync(string text)
    {
        if (ParseLink(text) is { } direct)
            return direct;
        if (!IsShortLink(text))
            return null;
        var target = text.Trim();
        try
        {
            for (var hop = 0; hop < 4; hop++)
            {
                using var response = await ShortLinkHttp.GetAsync(target, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
                if (response.Headers.Location is { } next)
                {
                    var nextUri = next.IsAbsoluteUri ? next : new Uri(new Uri(target), next);
                    if (ParseLink(nextUri.ToString()) is { } found)
                        return found;
                    if (nextUri.Scheme is not ("http" or "https"))
                        return null;
                    target = nextUri.ToString();
                    continue;
                }
                var html = (await response.Content.ReadAsStringAsync().ConfigureAwait(false)).Replace("\\/", "/", StringComparison.Ordinal);
                var m = System.Text.RegularExpressions.Regex.Match(html,
                    @"open\.spotify\.com/(?:intl-[a-z-]+/)?(playlist|album|artist|track|episode|show)/([A-Za-z0-9]{10,})");
                return m.Success ? $"spotify:{m.Groups[1].Value}:{m.Groups[2].Value}" : null;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or UriFormatException or InvalidOperationException)
        {
        }
        return null;
    }

    public async Task<string?> AddToPlaylistAsync(ListItem playlist)
    {
        if (Track is not { } track)
            return "Não achei a música no Spotify";
        var body = new JsonObject { ["uris"] = new JsonArray(track.Uri) };
        return await RunAsync(async () =>
        {
            try
            {
                await RequestAsync(HttpMethod.Post, $"playlists/{playlist.Id}/items", body).ConfigureAwait(false);
            }
            catch (SpotifyApiException ex) when (ex.Status == 404)
            {
                // API de antes de fevereiro de 2026
                await RequestAsync(HttpMethod.Post, $"playlists/{playlist.Id}/tracks", body).ConfigureAwait(false);
            }
        }, "Adicionada em " + playlist.Title).ConfigureAwait(false);
    }

    // ------------------------------------------------------------------ Salvar em (playlists e Curtidas)

    /// <summary>Snapshot de cada playlist (muda quando ela muda) e as músicas dela, para não baixar de novo à toa.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _snapshots = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Snapshot, HashSet<string> Uris)> _playlistUris = new();

    /// <summary>Onde dá para salvar: as Curtidas e as suas playlists (e as colaborativas), como no "Salvar em" do Spotify.</summary>
    public async Task<IReadOnlyList<SaveTarget>> GetSaveTargetsAsync()
    {
        var me = await UserIdAsync().ConfigureAwait(false);
        var list = new List<SaveTarget>();
        int? liked = null;
        try
        {
            liked = (await RequestAsync(HttpMethod.Get, "me/tracks?limit=1", null).ConfigureAwait(false))?["total"]?.GetValue<int>();
        }
        catch (SpotifyApiException)
        {
        }
        list.Add(new SaveTarget(LikedUri, "Músicas Curtidas", liked is { } n ? Count(n) : "Playlist", LikedImage, Liked: true));
        for (var offset = 0; offset < 500; offset += 50)
        {
            var page = await RequestAsync(HttpMethod.Get, $"me/playlists?limit=50&offset={offset}", null).ConfigureAwait(false);
            if (page?["items"] is not JsonArray items || items.Count == 0)
                break;
            foreach (var p in items)
            {
                if (p?["id"]?.GetValue<string>() is not { } id)
                    continue;
                var owner = p["owner"]?["id"]?.GetValue<string>();
                if (owner != me && p["collaborative"]?.GetValue<bool>() != true)
                    continue;
                if (p["snapshot_id"]?.GetValue<string>() is { } snapshot)
                    _snapshots[id] = snapshot;
                var count = (p["items"] ?? p["tracks"])?["total"]?.GetValue<int>() ?? 0;
                list.Add(new SaveTarget(id, p["name"]?.GetValue<string>() ?? "(sem nome)", Count(count), PickImage(p["images"], 64)));
            }
            if (page["next"] is null)
                break;
        }
        return list;

        static string Count(int n) => n == 1 ? "1 música" : $"{n} músicas";
    }

    /// <summary>A música já está aí? Nas playlists, guarda a lista até ela mudar (o snapshot do Spotify diz quando).</summary>
    public async Task<bool> ContainsAsync(SaveTarget target, string uri, bool fresh = false)
    {
        if (target.Liked)
            return await IsLikedAsync(uri).ConfigureAwait(false) == true;
        var snapshot = _snapshots.GetValueOrDefault(target.Id) ?? "";
        if (!fresh && snapshot.Length > 0 && _playlistUris.TryGetValue(target.Id, out var cached) && cached.Snapshot == snapshot)
            return cached.Uris.Contains(uri);
        var (rows, _) = await PagedAsync(o => $"playlists/{target.Id}/items?limit=50&offset={o}&fields=total,items(item(uri),track(uri))", 50)
            .ConfigureAwait(false);
        var uris = rows.Select(r => (r?["item"] ?? r?["track"])?["uri"]?.GetValue<string>()).OfType<string>().ToHashSet();
        _playlistUris[target.Id] = (snapshot, uris);
        return uris.Contains(uri);
    }

    /// <summary>
    /// Aplica o que mudou no "Salvar em": adiciona onde marcou e tira de onde desmarcou. Antes de adicionar confere de
    /// novo (a playlist pode ter mudado no celular): música que já está não entra de novo.
    /// </summary>
    public async Task<string?> ApplySaveAsync(string uri, IReadOnlyList<(SaveTarget Target, bool Add)> changes)
    {
        if (changes.Count == 0)
            return null;
        var added = new List<string>();
        var removed = new List<string>();
        var skipped = 0;
        var error = await RunAsync(async () =>
        {
            foreach (var (target, add) in changes)
            {
                if (target.Liked)
                {
                    await RequestAsync(add ? HttpMethod.Put : HttpMethod.Delete, "me/library?uris=" + Uri.EscapeDataString(uri), null).ConfigureAwait(false);
                    if (Player?.Track?.Uri == uri)
                    {
                        _likedUri = uri;
                        _liked = add;
                    }
                    (add ? added : removed).Add(target.Name);
                    continue;
                }
                if (add && await ContainsAsync(target, uri, fresh: true).ConfigureAwait(false))
                {
                    skipped++;
                    continue;
                }
                JsonNode? answer;
                if (add)
                    answer = await PlaylistEditAsync(HttpMethod.Post, target.Id, new JsonObject { ["uris"] = new JsonArray(uri) },
                        new JsonObject { ["uris"] = new JsonArray(uri) }).ConfigureAwait(false);
                else
                    answer = await PlaylistEditAsync(HttpMethod.Delete, target.Id,
                        new JsonObject { ["items"] = new JsonArray(new JsonObject { ["uri"] = uri }) },
                        new JsonObject { ["tracks"] = new JsonArray(new JsonObject { ["uri"] = uri }) }).ConfigureAwait(false);
                if (answer?["snapshot_id"]?.GetValue<string>() is { } snapshot)
                {
                    _snapshots[target.Id] = snapshot;
                    if (_playlistUris.TryGetValue(target.Id, out var cached))
                    {
                        var set = new HashSet<string>(cached.Uris);
                        if (add)
                            set.Add(uri);
                        else
                            set.Remove(uri);
                        _playlistUris[target.Id] = (snapshot, set);
                    }
                }
                (add ? added : removed).Add(target.Name);
            }
        }, null).ConfigureAwait(false);
        Changed?.Invoke();
        var parts = new List<string>();
        if (added.Count > 0)
            parts.Add("Salva em " + (added.Count == 1 ? added[0] : $"{added.Count} lugares"));
        if (removed.Count > 0)
            parts.Add((parts.Count > 0 ? "tirada de " : "Tirada de ") + (removed.Count == 1 ? removed[0] : $"{removed.Count} lugares"));
        if (skipped > 0 && added.Count == 0 && removed.Count == 0)
            parts.Add("Ela já estava lá");
        var done = string.Join(" e ", parts);
        return error is null ? done : done.Length > 0 ? done + ". " + error : error;
    }

    /// <summary>Mudança numa playlist: rota nova (/items) e, se o Spotify não conhecer, a de antes (/tracks).</summary>
    private async Task<JsonNode?> PlaylistEditAsync(HttpMethod method, string id, JsonNode body, JsonNode oldBody)
    {
        try
        {
            return await RequestAsync(method, $"playlists/{id}/items", body).ConfigureAwait(false);
        }
        catch (SpotifyApiException ex) when (ex.Status == 404)
        {
            return await RequestAsync(method, $"playlists/{id}/tracks", oldBody).ConfigureAwait(false);
        }
    }

    /// <summary>A menor imagem com pelo menos <paramref name="min"/> px (o Spotify manda de 64 a 640).</summary>
    private static string? PickImage(JsonNode? images, int min)
    {
        if (images is not JsonArray list || list.Count == 0)
            return null;
        var sized = list.Select(i => (Url: i?["url"]?.GetValue<string>(), W: i?["width"]?.GetValue<int?>() ?? 0)).Where(i => i.Url is not null).ToList();
        if (sized.Count == 0)
            return null;
        return (sized.Where(i => i.W >= min).OrderBy(i => i.W).FirstOrDefault().Url) ?? sized.OrderByDescending(i => i.W).First().Url;
    }

    // ------------------------------------------------------------------ HTTP

    private async Task<JsonNode?> RequestAsync(HttpMethod method, string path, JsonNode? body)
    {
        for (var attempt = 0; ; attempt++)
        {
            var access = await AccessTokenAsync(force: attempt > 0).ConfigureAwait(false)
                ?? throw new SpotifyApiException(401, "Conecte o Spotify na página do plugin");
            using var request = new HttpRequestMessage(method, "https://api.spotify.com/v1/" + path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
            if (body is not null)
                request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            else if (method == HttpMethod.Put || method == HttpMethod.Post)
                request.Content = new StringContent("", Encoding.UTF8, "application/json");
            using var response = await Http.SendAsync(request).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
                continue;
            var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var retry = response.Headers.RetryAfter?.Delta;
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                    _backoffUntil = DateTimeOffset.UtcNow + (retry ?? TimeSpan.FromSeconds(30));
                var described = Describe((int)response.StatusCode, text);
                if (described == NoPremiumText)
                    NotePremium(false);
                throw new SpotifyApiException((int)response.StatusCode, described) { RetryAfter = retry };
            }
            // Comando de player aceito: só conta Premium consegue.
            if (method != HttpMethod.Get && path.StartsWith("me/player", StringComparison.Ordinal))
                NotePremium(true);
            if (response.StatusCode == HttpStatusCode.NoContent || string.IsNullOrWhiteSpace(text))
                return null;
            try
            {
                return JsonNode.Parse(text);
            }
            catch (JsonException)
            {
                return null; // alguns comandos do player respondem com texto solto
            }
        }
    }

    internal static string Describe(int status, string body)
    {
        string? message = null;
        string? reason = null;
        try
        {
            var error = JsonNode.Parse(body)?["error"];
            message = error?["message"]?.GetValue<string>();
            reason = error?["reason"]?.GetValue<string>();
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
        }
        if (reason == "PREMIUM_REQUIRED" || message?.Contains("Premium", StringComparison.OrdinalIgnoreCase) == true)
            return NoPremiumText;
        if (reason == "NO_ACTIVE_DEVICE" || (status == 404 && message?.Contains("device", StringComparison.OrdinalIgnoreCase) == true))
            return "Nenhum aparelho tocando. Abra o Spotify";
        if (message?.Contains("not registered", StringComparison.OrdinalIgnoreCase) == true)
            return "Sua conta não está em User Management no app do Spotify";
        if (message?.Contains("scope", StringComparison.OrdinalIgnoreCase) == true
            || message?.Contains("permission", StringComparison.OrdinalIgnoreCase) == true)
            return "Conecte de novo na página do plugin para liberar isso";
        if (reason == "UNKNOWN" && status == 403)
            return "O aparelho não aceitou o comando";
        return status switch
        {
            403 => "Spotify recusou. Confira Premium e User Management no app",
            429 => "Spotify pediu para esperar um pouco",
            _ => $"Spotify: {message ?? "erro " + status}",
        };
    }

    private async Task<string?> AccessTokenAsync(bool force)
    {
        await _tokenGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var token = CurrentToken();
            if (token is null)
                return null;
            if (!force && DateTimeOffset.UtcNow < token.ExpiresAt - TimeSpan.FromMinutes(2))
                return token.Access;
            if (string.IsNullOrEmpty(ClientId))
            {
                // Não deu para ler o Client ID agora (arquivo preso): não desconecta, tenta de novo na próxima.
                return null;
            }
            try
            {
                var renewed = await RequestTokenAsync(new()
                {
                    ["client_id"] = ClientId,
                    ["grant_type"] = "refresh_token",
                    ["refresh_token"] = token.Refresh,
                }, token, CancellationToken.None).ConfigureAwait(false);
                SaveToken(renewed);
                return renewed.Access;
            }
            catch (SpotifyApiException ex) when (ex.Status is 400 or 401)
            {
                Disconnect();
                SetStatus("O Spotify desconectou o plugin. Conecte de novo.");
                return null;
            }
        }
        finally
        {
            _tokenGate.Release();
        }
    }

    private static async Task<Token> RequestTokenAsync(Dictionary<string, string> form, Token? old, CancellationToken ct)
    {
        using var response = await Http.PostAsync("https://accounts.spotify.com/api/token", new FormUrlEncodedContent(form), ct).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var json = JsonNode.Parse(text);
        if (!response.IsSuccessStatusCode)
        {
            var error = json?["error_description"]?.GetValue<string>() ?? json?["error"]?.GetValue<string>() ?? text;
            throw new SpotifyApiException((int)response.StatusCode, "Spotify recusou o login: " + error);
        }
        return new Token(
            json!["access_token"]!.GetValue<string>(),
            json["refresh_token"]?.GetValue<string>() ?? old?.Refresh ?? "",
            DateTimeOffset.UtcNow.AddSeconds(json["expires_in"]?.GetValue<int>() ?? 3600),
            json["scope"]?.GetValue<string>() ?? old?.Scope);
    }

    // ------------------------------------------------------------------ Arquivo

    private Token? CurrentToken()
    {
        lock (_lock)
        {
            if (!_loaded)
            {
                string? stored;
                try
                {
                    stored = Load().Token;
                }
                catch (IOException)
                {
                    return null; // arquivo preso agora: tenta de novo na próxima (não marca como lido)
                }
                _loaded = true;
                if (!string.IsNullOrEmpty(stored))
                {
                    try
                    {
                        var bytes = ProtectedData.Unprotect(Convert.FromBase64String(stored), Entropy, DataProtectionScope.CurrentUser);
                        _token = JsonSerializer.Deserialize<Token>(bytes);
                    }
                    catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException)
                    {
                        _token = null;
                    }
                }
            }
            return _token;
        }
    }

    private void SaveToken(Token token)
    {
        lock (_lock)
        {
            _token = token;
            _loaded = true;
            var bytes = JsonSerializer.SerializeToUtf8Bytes(token);
            Save(Load() with { Token = Convert.ToBase64String(ProtectedData.Protect(bytes, Entropy, DataProtectionScope.CurrentUser)) });
        }
        Changed?.Invoke();
    }

    private AccountFile? _file; // cópia em memória: só este Manager grava o arquivo, então basta ler uma vez

    /// <summary>
    /// O arquivo da conta (Client ID e token). Lido uma vez e guardado em memória. Se o arquivo estiver preso (antivírus,
    /// backup), tenta de novo em vez de fingir que está vazio: senão o próximo Save apagaria o Client ID.
    /// </summary>
    private AccountFile Load()
    {
        if (Volatile.Read(ref _file) is { } cached)
            return cached;
        lock (_fileLock)
        {
            if (_file is not null)
                return _file;
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    _file = File.Exists(_path) ? JsonSerializer.Deserialize<AccountFile>(File.ReadAllText(_path)) ?? new() : new();
                    return _file;
                }
                catch (JsonException)
                {
                    _file = new(); // estragado de vez: começa do zero
                    return _file;
                }
                catch (IOException) when (attempt < 6)
                {
                    Thread.Sleep(150);
                }
                catch (IOException ex)
                {
                    // Não guarda nada: a próxima leitura tenta de novo, e ninguém grava por cima com o arquivo vazio.
                    Logger?.LogWarning(ex, "Não deu para ler a conta do Spotify.");
                    throw;
                }
            }
        }
    }

    private void Save(AccountFile file)
    {
        lock (_fileLock)
        {
            _file = file;
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temp = _path + ".tmp";
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.WriteAllText(temp, JsonSerializer.Serialize(file, Json), Encoding.UTF8);
                    File.Move(temp, _path, overwrite: true);
                    return;
                }
                catch (IOException) when (attempt < 6)
                {
                    Thread.Sleep(150);
                }
            }
        }
    }

    private readonly Lock _fileLock = new();

    private void SetStatus(string? status)
    {
        Status = status;
        Changed?.Invoke();
    }

    // ------------------------------------------------------------------ Volta do navegador

    private static async Task<(string Path, Dictionary<string, string> Query)> ReadRequestAsync(TcpClient client, CancellationToken ct)
    {
        var stream = client.GetStream();
        var buffer = new byte[8192];
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false);
            if (n == 0)
                break;
            read += n;
            if (Encoding.ASCII.GetString(buffer, 0, read).Contains("\r\n\r\n", StringComparison.Ordinal))
                break;
        }
        if (read == 0)
            return ("", []); // conexão vazia
        var firstLine = Encoding.ASCII.GetString(buffer, 0, read).Split("\r\n")[0];
        var target = firstLine.Split(' ') is { Length: >= 2 } parts ? parts[1] : "/";
        var q = target.IndexOf('?');
        var path = q < 0 ? target : target[..q];
        var query = new Dictionary<string, string>();
        if (q >= 0)
            foreach (var pair in target[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                var k = Uri.UnescapeDataString(eq < 0 ? pair : pair[..eq]);
                var v = eq < 0 ? "" : Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
                query[k] = v;
            }
        return (path, query);
    }

    private static async Task RespondAsync(TcpClient client, int status, string message)
    {
        var html = $"<!doctype html><meta charset=utf-8><title>OpenWigiDash</title><body style=\"font-family:Segoe UI;background:#121212;color:#fff;display:grid;place-items:center;height:90vh\"><p style=\"font-size:20px\">{WebUtility.HtmlEncode(message)}</p>";
        var body = Encoding.UTF8.GetBytes(html);
        var head = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} OK\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
        var stream = client.GetStream();
        await stream.WriteAsync(head).ConfigureAwait(false);
        await stream.WriteAsync(body).ConfigureAwait(false);
    }

    private static string Query(Dictionary<string, string> values) =>
        string.Join('&', values.Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value)));

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed record Token(string Access, string Refresh, DateTimeOffset ExpiresAt, string? Scope = null);

    private sealed record AccountFile
    {
        public string? ClientId { get; init; }
        public string? Token { get; init; }
    }
}

public sealed class SpotifyApiException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
    public TimeSpan? RetryAfter { get; init; }
}

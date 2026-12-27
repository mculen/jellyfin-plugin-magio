using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Magio.Api;

/// <summary>Talks to the Magio GO API: signs in, and fetches channels, guide pages and stream addresses.</summary>
internal sealed class MagioClient : IDisposable
{
    /// <summary>The user agent of the web app, which both the API and the CDN expect.</summary>
    public const string UserAgent = "Mozilla/5.0 (Macintosh; Intel Mac OS X 10.15; rv:137.0) Gecko/20100101 Firefox/137.0";

    private const string SessionFileName = "session.json";
    private const string StreamProfile = "p4";
    private const int GuidePageSize = 100;
    private static readonly TimeSpan _requestTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan _playbackPatience = TimeSpan.FromSeconds(8);

    private readonly HttpClient _http;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly ApiGate _gate;
    private readonly string _sessionFile;
    private readonly SemaphoreSlim _loginLock = new(1, 1);
    private Session? _session;

    public MagioClient(MagioSettings settings, string stateDirectory, HttpMessageHandler handler, TimeProvider time, ILogger logger)
    {
        Settings = settings;
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        _time = time;
        _logger = logger;
        _gate = new ApiGate(time);
        _sessionFile = Path.Combine(stateDirectory, SessionFileName);
        _session = StateFile.Read<Session>(_sessionFile);
    }

    private enum Priority
    {
        /// <summary>Someone pressed play: fail fast rather than queue.</summary>
        Playback,

        /// <summary>Someone is waiting, but not in front of a black screen.</summary>
        Normal,

        /// <summary>The guide refresh.</summary>
        Background,
    }

    public MagioSettings Settings { get; }

    /// <summary>Makes the next client for this folder sign in with the password again.</summary>
    public static void ForgetSession(string stateDirectory)
    {
        if (Directory.Exists(stateDirectory))
        {
            File.Delete(Path.Combine(stateDirectory, SessionFileName));
        }
    }

    public async Task<IReadOnlyList<MagioChannel>> GetChannelsAsync(CancellationToken cancellationToken)
    {
        var response = await GetAsync(
            "/v2/television/channels",
            new() { ["list"] = "LIVE", ["queryScope"] = "LIVE" },
            Priority.Normal,
            cancellationToken).ConfigureAwait(false);
        var categories = await GetCategoriesAsync(cancellationToken).ConfigureAwait(false);

        var channels = new List<MagioChannel>();
        foreach (var item in response.Items("items"))
        {
            if (item.Prop("channel") is { } channel && channel.Text("channelId") is { Length: > 0 } id)
            {
                channels.Add(new MagioChannel(
                    id,
                    channels.Count + 1,
                    channel.Text("name") ?? id,
                    channel.Text("logoUrl"),
                    channel.Prop("hasArchive") is { ValueKind: JsonValueKind.True },
                    categories.GetValueOrDefault(id)));
            }
        }

        return channels;
    }

    /// <summary>Fetches every channel's airings that start on one UTC day.</summary>
    public async Task<IReadOnlyList<Programme>> GetGuideDayAsync(DateOnly day, bool background, CancellationToken cancellationToken)
    {
        var filter = string.Create(
            CultureInfo.InvariantCulture,
            $"startTime=ge={day:yyyy-MM-dd}T00:00:00.000Z;startTime=le={day:yyyy-MM-dd}T23:59:59.999Z");
        var programmes = new Dictionary<(string Channel, DateTime Start), Programme>();
        var offset = 0;
        while (true)
        {
            var page = await GetAsync(
                "/v2/television/epg",
                new()
                {
                    ["filter"] = filter,
                    ["limit"] = GuidePageSize.ToString(CultureInfo.InvariantCulture),
                    ["offset"] = offset.ToString(CultureInfo.InvariantCulture),
                    ["list"] = "LIVE",
                },
                background ? Priority.Background : Priority.Normal,
                cancellationToken).ConfigureAwait(false);

            var count = 0;
            foreach (var item in page.Items("items"))
            {
                count++;
                foreach (var airing in item.Items("programs"))
                {
                    if (ProgrammeParser.Parse(airing) is { } programme)
                    {
                        programmes[(programme.ChannelId, programme.Start)] = programme;
                    }
                }
            }

            offset += count;
            if (count == 0 || offset >= (page.Int("totalCount") ?? 0))
            {
                return programmes.Values.OrderBy(p => p.Start).ToList();
            }
        }
    }

    /// <summary>Asks Magio for the manifest address of a channel or a past airing.</summary>
    public async Task<string> GetStreamUrlAsync(StreamService service, string id, CancellationToken cancellationToken)
    {
        var response = await GetAsync(
            "/v2/television/stream-url",
            new()
            {
                ["service"] = service == StreamService.Live ? "LIVE" : "ARCHIVE",
                ["name"] = Settings.DeviceName,
                ["devtype"] = Settings.DeviceType,
                ["id"] = id,
                ["prof"] = StreamProfile,
                ["ecid"] = string.Empty,
                ["drm"] = "verimatrix",
            },
            Priority.Playback,
            cancellationToken).ConfigureAwait(false);
        return response.Text("url") ?? throw new MagioException("Magio did not return a stream address.");
    }

    public void Dispose()
    {
        _http.Dispose();
        _loginLock.Dispose();
    }

    private static TimeSpan? MaxWait(Priority priority) => priority == Priority.Playback ? _playbackPatience : null;

    /// <summary>Channel categories are decoration, so a failure only loses the grouping.</summary>
    private async Task<Dictionary<string, string>> GetCategoriesAsync(CancellationToken cancellationToken)
    {
        var categories = new Dictionary<string, string>();
        try
        {
            var response = await GetAsync("/home/categories", new() { ["language"] = "sk" }, Priority.Normal, cancellationToken).ConfigureAwait(false);
            foreach (var category in response.Items("categories"))
            {
                foreach (var channel in category.Items("channels"))
                {
                    if (channel.Text("channelId") is { } id && category.Text("name") is { } name)
                    {
                        categories.TryAdd(id, name);
                    }
                }
            }
        }
        catch (MagioException ex)
        {
            _logger.LogWarning("Magio channel categories are unavailable: {Reason}", ex.Message);
        }

        return categories;
    }

    private async Task<JsonElement> GetAsync(string path, Dictionary<string, string> query, Priority priority, CancellationToken cancellationToken)
    {
        var url = path + "?" + string.Join('&', query.Select(p => $"{p.Key}={Uri.EscapeDataString(p.Value)}"));
        var session = await GetSessionAsync(priority, rejected: null, cancellationToken).ConfigureAwait(false);
        try
        {
            return await SendAsync(HttpMethod.Get, url, null, session, priority, attempts: 3, cancellationToken).ConfigureAwait(false);
        }
        catch (MagioException ex) when (ex.Code == "HTTP_401")
        {
            // The token was revoked before it expired, for example because the device was removed.
            session = await GetSessionAsync(priority, rejected: session, cancellationToken).ConfigureAwait(false);
            return await SendAsync(HttpMethod.Get, url, null, session, priority, attempts: 1, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Returns a valid session, renewing the saved one where possible: every full sign-in registers a device.</summary>
    private async Task<Session> GetSessionAsync(Priority priority, Session? rejected, CancellationToken cancellationToken)
    {
        if (!Settings.IsConfigured)
        {
            throw new MagioException("The Magio GO user name and password are not set.");
        }

        await _loginLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_session is not null && _session.AccessToken != rejected?.AccessToken
                && _session.ExpiresAt > _time.GetUtcNow().AddSeconds(30).ToUnixTimeMilliseconds())
            {
                return _session;
            }

            JsonElement response;
            try
            {
                response = _session is null
                    ? await SignInAsync(priority, cancellationToken).ConfigureAwait(false)
                    : await SendAsync(HttpMethod.Post, "/v2/auth/tokens", new { refreshToken = _session.RefreshToken }, _session, priority, 1, cancellationToken).ConfigureAwait(false);
            }
            catch (MagioException ex) when (_session is not null && ex.IsRejection)
            {
                _logger.LogInformation("Magio rejected the saved session; signing in again");
                response = await SignInAsync(priority, cancellationToken).ConfigureAwait(false);
            }

            var session = ReadToken(response);
            if (session.RefreshToken.Length == 0 || session.ExpiresAt <= _time.GetUtcNow().ToUnixTimeMilliseconds())
            {
                throw new MagioException("Magio returned an incomplete sign-in response.");
            }

            _session = session;
            try
            {
                StateFile.Write(_sessionFile, session);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not save the Magio session; the next start will sign in again");
            }

            return session;
        }
        finally
        {
            _loginLock.Release();
        }
    }

    private async Task<JsonElement> SignInAsync(Priority priority, CancellationToken cancellationToken)
    {
        var query = new Dictionary<string, string>
        {
            ["dsid"] = string.Create(CultureInfo.InvariantCulture, $"Netscape.{_time.GetUtcNow().ToUnixTimeSeconds()}.{Random.Shared.NextDouble()}"),
            ["deviceName"] = Settings.DeviceName,
            ["deviceType"] = Settings.DeviceType,
            ["osVersion"] = "0.0.0",
            ["appVersion"] = Settings.AppVersion,
            ["language"] = "SK",
        };
        var initialized = await SendAsync(
            HttpMethod.Post,
            "/v2/auth/init?" + string.Join('&', query.Select(p => $"{p.Key}={Uri.EscapeDataString(p.Value)}")),
            null,
            null,
            priority,
            1,
            cancellationToken).ConfigureAwait(false);
        return await SendAsync(
            HttpMethod.Post,
            "/v2/auth/login",
            new { loginOrNickname = Settings.Username, password = Settings.Password },
            ReadToken(initialized),
            priority,
            1,
            cancellationToken).ConfigureAwait(false);
    }

    private static Session ReadToken(JsonElement response)
    {
        if (response.Prop("token") is not { } token
            || token.Text("accessToken") is not { Length: > 0 } access
            || token.Text("type") is not { Length: > 0 } type)
        {
            throw new MagioException("Magio returned an incomplete sign-in response.");
        }

        return new Session(access, token.Text("refreshToken") ?? string.Empty, type, token.Long("expiresIn") ?? 0);
    }

    private async Task<JsonElement> SendAsync(
        HttpMethod method, string url, object? body, Session? session, Priority priority, int attempts, CancellationToken cancellationToken)
    {
        var path = url.Split('?')[0];
        for (var attempt = 1; ; attempt++)
        {
            await _gate.WaitAsync(priority == Priority.Background, MaxWait(priority), cancellationToken).ConfigureAwait(false);

            using var request = new HttpRequestMessage(method, Settings.ApiUrl + url);
            request.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            request.Headers.TryAddWithoutValidation("X-ClientId", "-1");
            request.Headers.TryAddWithoutValidation("Origin", Settings.Origin);
            request.Headers.TryAddWithoutValidation("Referer", Settings.Origin + "/");
            request.Headers.TryAddWithoutValidation("Pragma", "no-cache");
            request.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "cors");
            request.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "cross-site");
            if (session is not null)
            {
                request.Headers.TryAddWithoutValidation("Authorization", $"{session.Type} {session.AccessToken}");
            }

            if (body is not null)
            {
                // Not JsonContent: that sends a chunked body without a length, which the official clients never do.
                request.Content = new StringContent(JsonSerializer.Serialize(body), new MediaTypeHeaderValue("application/json"));
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_requestTimeout);
            try
            {
                using var response = await _http.SendAsync(request, timeout.Token).ConfigureAwait(false);
                if (IsOverload(response.StatusCode))
                {
                    var delay = RetryAfter(response) ?? TimeSpan.FromSeconds(Math.Min(1 << attempt, 5));
                    _gate.Cooldown(delay, response.StatusCode == HttpStatusCode.TooManyRequests, brief: method == HttpMethod.Get);
                    _logger.LogWarning("Magio answered {Status} to {Path}", (int)response.StatusCode, path);
                    if (attempt < attempts)
                    {
                        continue;
                    }
                }

                return await ReadResponseAsync(response, path, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (attempt >= attempts)
                {
                    throw new MagioException($"Magio did not answer in time ({path}).");
                }
            }
            catch (HttpRequestException ex)
            {
                if (attempt >= attempts)
                {
                    throw new MagioException($"Magio could not be reached ({path}): {ex.Message}", inner: ex);
                }
            }
        }
    }

    private static bool IsOverload(HttpStatusCode status) => status
        is HttpStatusCode.TooManyRequests
        or HttpStatusCode.InternalServerError
        or HttpStatusCode.BadGateway
        or HttpStatusCode.ServiceUnavailable
        or HttpStatusCode.GatewayTimeout;

    private TimeSpan? RetryAfter(HttpResponseMessage response) =>
        response.Headers.RetryAfter?.Delta ?? (response.Headers.RetryAfter?.Date - _time.GetUtcNow());

    private static async Task<JsonElement> ReadResponseAsync(HttpResponseMessage response, string path, CancellationToken cancellationToken)
    {
        JsonElement json = default;
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            json = await JsonSerializer.DeserializeAsync<JsonElement>(stream, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException) when (!response.IsSuccessStatusCode)
        {
            // An error page; the status says enough.
        }
        catch (JsonException ex)
        {
            throw new MagioException($"Magio sent an unreadable answer ({path}).", inner: ex);
        }

        var code = json.Text("errorCode");
        var status = (int)response.StatusCode;
        if (code == "INVALID_CREDENTIALS")
        {
            throw new MagioException("Magio rejected the user name or password.", code) { IsRejection = true };
        }

        if (!response.IsSuccessStatusCode)
        {
            throw new MagioException($"Magio answered HTTP {status} ({path}{(code is null ? string.Empty : ", " + code)}).", "HTTP_" + status)
            {
                IsRejection = status is 401 or 403,
            };
        }

        if (json.Prop("success") is not { ValueKind: JsonValueKind.True })
        {
            throw new MagioException($"Magio refused the request ({path}): {json.Text("errorMessage") ?? code ?? "no reason given"}", code)
            {
                IsRejection = code != "RATE_LIMIT_EXCEEDED",
            };
        }

        return json;
    }

    /// <summary>Tokens as Magio issued them; <paramref name="ExpiresAt"/> is in Unix milliseconds.</summary>
    internal sealed record Session(string AccessToken, string RefreshToken, string Type, long ExpiresAt);
}

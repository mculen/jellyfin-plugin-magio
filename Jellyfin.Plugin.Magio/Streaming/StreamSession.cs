using System.Globalization;
using System.Net;
using System.Xml;
using Jellyfin.Plugin.Magio.Api;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Magio.Streaming;

/// <summary>
/// One channel or archived airing being played. It owns the CDN cookies, keeps the manifest fresh and
/// asks Magio for a new address when the CDN stops accepting the old one. All its viewers share it.
/// </summary>
internal sealed class StreamSession : IDisposable
{
    private const int MaxManifestBytes = 16 * 1024 * 1024;
    private const decimal LiveMargin = 120;
    private static readonly TimeSpan _responseTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan _manifestLifetime = TimeSpan.FromSeconds(2);

    private readonly Func<CancellationToken, Task<string>> _resolve;
    private readonly bool _live;
    private readonly int _maxHeight;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly Dictionary<int, (string Url, byte[] Data, long Timescale)> _inits = [];
    private string? _manifestUrl;
    private Loaded? _current;
    private decimal? _origin;
    private bool _warnedProtected;
    private long _lastUsed;

    /// <param name="resolve">Asks Magio for a fresh manifest address.</param>
    /// <param name="handler">A handler of its own: it holds this session's cookies.</param>
    public StreamSession(
        Func<CancellationToken, Task<string>> resolve, bool live, int maxHeight, HttpMessageHandler handler, TimeProvider time, ILogger logger)
    {
        _resolve = resolve;
        _live = live;
        _maxHeight = maxHeight;
        _time = time;
        _logger = logger;
        _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        Touch();
    }

    public TimeSpan IdleFor => TimeSpan.FromTicks(_time.GetUtcNow().Ticks - Volatile.Read(ref _lastUsed));

    /// <summary>Gets the manifest for FFmpeg and the signature of the streams in it.</summary>
    public async Task<(string Xml, string Signature)> GetManifestAsync(CancellationToken cancellationToken)
    {
        var current = await LoadAsync(null, cancellationToken).ConfigureAwait(false);
        return (current.Manifest.Render(current.Origin, _live), current.Manifest.Signature);
    }

    /// <summary>Gets the initialization segment of a track, or null if there is no such track.</summary>
    public async Task<byte[]?> GetInitAsync(int track, CancellationToken cancellationToken) =>
        (await LoadInitAsync(track, cancellationToken).ConfigureAwait(false))?.Data;

    /// <summary>
    /// Opens a media segment by its time in the rendered manifest, or returns null if it is not listed there yet.
    /// FFmpeg does ask for the segment after the last one. If it got it, it would play it once more after
    /// the next refresh, so it has to be turned away even when the CDN already has the segment.
    /// </summary>
    public async Task<MediaSegment?> OpenSegmentAsync(int track, long time, CancellationToken cancellationToken)
    {
        if (await LoadInitAsync(track, cancellationToken).ConfigureAwait(false) is not { } init)
        {
            return null;
        }

        var current = await CurrentAsync(cancellationToken).ConfigureAwait(false);
        var listed = current.Manifest.Tracks[track];
        if (time > listed.Segments[^1].Time - DashManifest.ToTicks(current.Origin, listed.Timescale))
        {
            return null;
        }

        decimal origin = 0;
        string Address(DashTrack t, decimal zero)
        {
            origin = zero;
            var original = time + DashManifest.ToTicks(zero, t.Timescale);
            return t.MediaUrl.Replace("$Time$", original.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        }

        var response = await SendAsync(track, Address, cancellationToken).ConfigureAwait(false);
        return response is null ? null : new MediaSegment(response, origin, init.Timescale);
    }

    public void Dispose()
    {
        _http.Dispose();
        _lock.Dispose();
    }

    private static HttpRequestMessage Request(string url)
    {
        // Send the address exactly as the CDN wrote it, since it may be signed.
        var request = new HttpRequestMessage(HttpMethod.Get, new Uri(url, new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true }));
        request.Headers.TryAddWithoutValidation("User-Agent", MagioClient.UserAgent);
        return request;
    }

    private static bool IsExpired(HttpStatusCode status) => status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Gone;

    private async Task<HttpResponseMessage> FetchAsync(string url, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_responseTimeout);
        using var request = Request(url);
        try
        {
            return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException("The Magio CDN did not answer in time.");
        }
    }

    private async Task<(string Url, byte[] Data, long Timescale)?> LoadInitAsync(int track, CancellationToken cancellationToken)
    {
        var manifest = (await CurrentAsync(cancellationToken).ConfigureAwait(false)).Manifest;
        if (track < 0 || track >= manifest.Tracks.Count)
        {
            return null;
        }

        lock (_inits)
        {
            if (_inits.TryGetValue(track, out var cached) && cached.Url == manifest.Tracks[track].InitUrl)
            {
                return cached;
            }
        }

        var url = string.Empty;
        using var response = await SendAsync(track, (t, _) => url = t.InitUrl, cancellationToken).ConfigureAwait(false);
        if (response is null)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        var data = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        var timescale = Mp4Rebaser.ReadTimescale(data);
        var init = (url, data, timescale > 0 ? timescale : manifest.Tracks[track].Timescale);
        lock (_inits)
        {
            _inits[track] = init;
        }

        return init;
    }

    /// <summary>
    /// Requests something that belongs to a track. If the CDN no longer accepts the session, renews it and
    /// tries again: FFmpeg reads an archive manifest only once, so nothing else would recover a long film.
    /// </summary>
    private async Task<HttpResponseMessage?> SendAsync(int track, Func<DashTrack, decimal, string> address, CancellationToken cancellationToken)
    {
        var current = await CurrentAsync(cancellationToken).ConfigureAwait(false);
        for (var attempt = 1; ; attempt++)
        {
            if (track < 0 || track >= current.Manifest.Tracks.Count)
            {
                return null;
            }

            try
            {
                var response = await FetchAsync(address(current.Manifest.Tracks[track], current.Origin), cancellationToken).ConfigureAwait(false);
                if (!IsExpired(response.StatusCode) || attempt > 1)
                {
                    return response;
                }

                response.Dispose();
                _logger.LogInformation("The Magio CDN rejected the stream session; requesting a new one");
                current = await LoadAsync(current, cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException) when (attempt == 1)
            {
                // Usually a kept-alive connection the CDN had already closed.
            }
        }
    }

    private void Touch() => Volatile.Write(ref _lastUsed, _time.GetUtcNow().Ticks);

    private async Task<Loaded> CurrentAsync(CancellationToken cancellationToken)
    {
        Touch();
        return Volatile.Read(ref _current) ?? await LoadAsync(null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Returns an up-to-date manifest, at most two seconds old for live streams.</summary>
    /// <param name="rejected">The manifest whose addresses the CDN has just turned down, if any.</param>
    private async Task<Loaded> LoadAsync(Loaded? rejected, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Touch();
            if (rejected is not null && ReferenceEquals(rejected, _current))
            {
                _manifestUrl = null;
                _current = null;
            }

            if (_current is { } current && (rejected is not null || !_live || _time.GetUtcNow() - current.At < _manifestLifetime))
            {
                return current;
            }

            DashManifest? manifest = null;
            if (_manifestUrl is not null)
            {
                try
                {
                    manifest = await DownloadAsync(_manifestUrl, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is HttpRequestException or InvalidDataException or XmlException)
                {
                    _logger.LogInformation("The Magio stream address stopped working ({Reason}); requesting a new one", ex.Message);
                }
            }

            manifest ??= await DownloadAsync(await _resolve(cancellationToken).ConfigureAwait(false), cancellationToken).ConfigureAwait(false);
            if (manifest.IsProtected && !_warnedProtected)
            {
                _warnedProtected = true;
                _logger.LogWarning("This Magio stream announces DRM protection, which the plugin does not support; it may not play");
            }

            // The zero point must not move while anything is playing, even when the address is renewed.
            // Live streams keep some room below it, because a renewed one may reach back a little further.
            var start = manifest.Tracks.Min(t => t.Start);
            if (_origin is not { } origin || start < origin)
            {
                _origin = origin = _live ? Math.Max(0, start - LiveMargin) : start;
            }

            return _current = new Loaded(manifest, origin, _time.GetUtcNow());
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task<DashManifest> DownloadAsync(string url, CancellationToken cancellationToken)
    {
        using var response = await FetchAsync(url, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > MaxManifestBytes)
        {
            throw new InvalidDataException("The stream is not a DASH manifest.");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_responseTimeout);
        string xml;
        try
        {
            xml = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new HttpRequestException("The Magio CDN did not answer in time.");
        }

        // Relative addresses and cookies belong to where the redirects ended.
        var final = response.RequestMessage?.RequestUri is { } uri && uri.OriginalString != url ? uri.AbsoluteUri : url;
        var manifest = DashManifest.Parse(xml, final, _maxHeight);
        _manifestUrl = final;
        return manifest;
    }

    private sealed record Loaded(DashManifest Manifest, decimal Origin, DateTimeOffset At);
}

/// <summary>An open media segment. Disposing it releases the CDN connection.</summary>
internal sealed class MediaSegment(HttpResponseMessage response, decimal origin, long timescale) : IDisposable
{
    private static readonly TimeSpan _stallTimeout = TimeSpan.FromSeconds(30);

    public HttpStatusCode Status => response.StatusCode;

    public long? Length => response.Content.Headers.ContentLength;

    public async Task CopyToAsync(Stream target, CancellationToken cancellationToken)
    {
        var body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var guarded = new StallGuardStream(body, _stallTimeout);
        await Mp4Rebaser.CopyAsync(guarded, target, origin, timescale, cancellationToken).ConfigureAwait(false);
    }

    public void Dispose() => response.Dispose();
}

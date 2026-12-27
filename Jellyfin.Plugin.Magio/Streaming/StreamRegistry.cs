using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.Magio.Api;
using MediaBrowser.Controller;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Magio.Streaming;

/// <summary>Hands out the local addresses FFmpeg plays from, and the sessions behind them.</summary>
internal sealed class StreamRegistry : IDisposable
{
    private static readonly TimeSpan _idleTimeout = TimeSpan.FromMinutes(30);

    // Addresses are only good until the server restarts; FFmpeg does not outlive it either.
    private readonly byte[] _secret = RandomNumberGenerator.GetBytes(32);
    private readonly ConcurrentDictionary<(StreamService Service, string Id), Lazy<StreamSession>> _sessions = new();
    private readonly MagioService _magio;
    private readonly IServerApplicationHost _host;
    private readonly ILogger<StreamRegistry> _logger;
    private readonly Timer _cleanup;

    public StreamRegistry(MagioService magio, IServerApplicationHost host, ILogger<StreamRegistry> logger)
    {
        _magio = magio;
        _host = host;
        _logger = logger;
        _magio.Changed += Clear;
        _cleanup = new Timer(_ => Remove(s => s.IdleFor > _idleTimeout), null, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5));
    }

    public string GetUrl(StreamService service, string id) =>
        $"{_host.GetApiUrlForLocalAccess()}/Magio/Stream/{service}/{Uri.EscapeDataString(id)}/{Sign(service, id)}/manifest.mpd";

    /// <summary>Finds the session for an address, or null if the server did not hand it out.</summary>
    public StreamSession? Find(StreamService service, string id, string token) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Sign(service, id)), Encoding.ASCII.GetBytes(token))
            ? Get(service, id)
            : null;

    public StreamSession Get(StreamService service, string id) =>
        _sessions.GetOrAdd((service, id), key => new Lazy<StreamSession>(() => new StreamSession(
            ct => _magio.Client.GetStreamUrlAsync(key.Service, key.Id, ct),
            key.Service == StreamService.Live,
            Plugin.Instance?.Configuration.MaxHeight ?? 0,
            new SocketsHttpHandler { UseCookies = true, CookieContainer = new CookieContainer(), PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60) },
            TimeProvider.System,
            _logger))).Value;

    public void Dispose()
    {
        _magio.Changed -= Clear;
        _cleanup.Dispose();
        Clear();
    }

    private void Clear() => Remove(_ => true);

    private void Remove(Func<StreamSession, bool> condition)
    {
        foreach (var (key, session) in _sessions)
        {
            if (condition(session.Value) && _sessions.TryRemove(key, out _))
            {
                session.Value.Dispose();
            }
        }
    }

    private string Sign(StreamService service, string id) =>
        Convert.ToHexString(HMACSHA256.HashData(_secret, Encoding.UTF8.GetBytes($"{service}/{id}")));
}

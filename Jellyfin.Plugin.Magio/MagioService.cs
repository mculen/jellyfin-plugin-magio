using System.Net;
using Jellyfin.Plugin.Magio.Api;
using Jellyfin.Plugin.Magio.Configuration;
using Jellyfin.Plugin.Magio.Guide;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Magio;

/// <summary>Holds the signed-in client, channel list and guide for the account that is currently configured.</summary>
internal sealed class MagioService : IDisposable
{
    private readonly Lock _lock = new();
    private readonly string _root;
    private readonly ILogger<MagioService> _logger;
    private readonly SocketsHttpHandler _handler = new()
    {
        AutomaticDecompression = DecompressionMethods.All,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    };

    private Account? _account;
    private int _maxHeight = Plugin.Instance?.Configuration.MaxHeight ?? 0;

    public MagioService(IApplicationPaths paths, ILogger<MagioService> logger)
    {
        _root = Path.Combine(paths.DataPath, "magio");
        _logger = logger;
    }

    /// <summary>Raised after a setting changed that makes the running streams obsolete.</summary>
    public event Action? Changed;

    public bool IsConfigured => Current.Client.Settings.IsConfigured;

    public MagioClient Client => Current.Client;

    public ChannelStore Channels => Current.Channels;

    public GuideStore Guide => Current.Guide;

    private Account Current
    {
        get
        {
            lock (_lock)
            {
                return _account ??= Open(MagioSettings.From(Plugin.Instance?.Configuration ?? new PluginConfiguration()));
            }
        }
    }

    /// <summary>Applies the saved settings.</summary>
    public void Reload()
    {
        var configuration = Plugin.Instance?.Configuration ?? new PluginConfiguration();
        var settings = MagioSettings.From(configuration);
        lock (_lock)
        {
            if (_account?.Client.Settings == settings && _maxHeight == configuration.MaxHeight)
            {
                return;
            }

            _maxHeight = configuration.MaxHeight;
            if (_account?.Client.Settings != settings)
            {
                if (_account is { } old && old.Client.Settings.StateKey == settings.StateKey && old.Client.Settings.Password != settings.Password)
                {
                    // The saved session would keep working for weeks and hide a mistyped password.
                    MagioClient.ForgetSession(Path.Combine(_root, settings.StateKey));
                }

                // The old client is left to finish what it is doing; it holds nothing but memory.
                _account = Open(settings);
            }
        }

        RemoveOtherAccounts(settings.StateKey);
        Changed?.Invoke();
    }

    public void Dispose() => _handler.Dispose();

    private Account Open(MagioSettings settings)
    {
        var directory = Path.Combine(_root, settings.StateKey);
        var client = new MagioClient(settings, directory, new SharedHandler(_handler), TimeProvider.System, _logger);
        return new Account(client, new ChannelStore(client, directory, TimeProvider.System, _logger), new GuideStore(client, directory, TimeProvider.System, _logger));
    }

    private void RemoveOtherAccounts(string keep)
    {
        try
        {
            foreach (var directory in Directory.Exists(_root) ? Directory.GetDirectories(_root) : [])
            {
                if (Path.GetFileName(directory) != keep)
                {
                    Directory.Delete(directory, true);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not remove the saved state of the previous Magio account");
        }
    }

    private sealed record Account(MagioClient Client, ChannelStore Channels, GuideStore Guide);

    /// <summary>Lets clients come and go without closing the shared connections.</summary>
    private sealed class SharedHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override void Dispose(bool disposing)
        {
            // The inner handler belongs to the service.
        }
    }
}

using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.LiveTv;
using MediaBrowser.Model.Plugins;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Magio.LiveTv;

/// <summary>
/// Adds the Magio tuner and guide to Live TV once an account is set, and removes them when it is not.
/// The dashboard can only add the tuner and guide types it knows itself.
/// </summary>
internal sealed class LiveTvSetup(
    MagioService magio,
    IConfigurationManager configuration,
    ITunerHostManager tuners,
    IListingsManager listings,
    IHostApplicationLifetime lifetime,
    ILogger<LiveTvSetup> logger) : IHostedService
{
    private readonly SemaphoreSlim _lock = new(1, 1);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        // The server is still putting itself together at this point.
        lifetime.ApplicationStarted.Register(() => _ = ApplyAsync(settingsChanged: false));
        if (Plugin.Instance is { } plugin)
        {
            plugin.ConfigurationChanged += OnConfigurationChanged;
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (Plugin.Instance is { } plugin)
        {
            plugin.ConfigurationChanged -= OnConfigurationChanged;
        }

        return Task.CompletedTask;
    }

    private void OnConfigurationChanged(object? sender, BasePluginConfiguration e)
    {
        magio.Reload();
        _ = Task.Run(() => ApplyAsync(settingsChanged: true));
    }

    private async Task ApplyAsync(bool settingsChanged)
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            var options = (LiveTvOptions)configuration.GetConfiguration("livetv");
            var tuner = options.TunerHosts.FirstOrDefault(t => t.Type == MagioTunerHost.TunerType);
            var guide = options.ListingProviders.FirstOrDefault(p => p.Type == MagioListingsProvider.ProviderType);

            if (!magio.IsConfigured || Plugin.Instance?.Configuration.EnableLiveTv != true)
            {
                if (tuner is not null)
                {
                    // Jellyfin 10.11 has no service method for this; its own API edits the settings too.
                    options.TunerHosts = options.TunerHosts.Where(t => t.Type != MagioTunerHost.TunerType).ToArray();
                    configuration.SaveConfiguration("livetv", options);
                }

                if (guide is not null)
                {
                    // Also refreshes the guide, which clears out the channels.
                    listings.DeleteListingsProvider(guide.Id);
                }

                return;
            }

            if (tuner is null || settingsChanged)
            {
                // Saving also starts a guide refresh.
                tuner = await tuners.SaveTunerHost(tuner ?? new TunerHostInfo
                {
                    Type = MagioTunerHost.TunerType,
                    Url = "Magio GO",
                    FriendlyName = "Magio GO",
                }).ConfigureAwait(false);
            }

            if (guide is null || !guide.EnabledTuners.Contains(tuner.Id))
            {
                guide ??= new ListingsProviderInfo { Type = MagioListingsProvider.ProviderType };
                guide.EnableAllTuners = false;
                guide.EnabledTuners = [tuner.Id];
                await listings.SaveListingProvider(guide, false, false).ConfigureAwait(false);
                logger.LogInformation("Added Magio GO to Live TV");
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not set up Magio GO in Live TV");
        }
        finally
        {
            _lock.Release();
        }
    }
}

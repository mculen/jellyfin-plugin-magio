using Jellyfin.Plugin.Magio.Catchup;
using Jellyfin.Plugin.Magio.LiveTv;
using Jellyfin.Plugin.Magio.Streaming;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Magio;

/// <summary>Adds the plugin's services to the server.</summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<MagioService>();
        serviceCollection.AddSingleton<StreamRegistry>();
        serviceCollection.AddSingleton<MediaSourceBuilder>();
        serviceCollection.AddSingleton<ITunerHost, MagioTunerHost>();
        serviceCollection.AddSingleton<IListingsProvider, MagioListingsProvider>();
        serviceCollection.AddSingleton<IChannel, CatchupChannel>();
        serviceCollection.AddHostedService<LiveTvSetup>();
    }
}

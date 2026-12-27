using Jellyfin.Plugin.Magio.Api;
using Jellyfin.Plugin.Magio.Streaming;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.LiveTv;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Magio.LiveTv;

/// <summary>Offers the Magio channels as a tuner, which gives them Jellyfin's own guide, recordings and stream sharing.</summary>
internal sealed class MagioTunerHost(
    MagioService magio, MediaSourceBuilder sources, IConfigurationManager configuration, ILogger<MagioTunerHost> logger) : ITunerHost
{
    public const string TunerType = "magio";

    private const string IdPrefix = "magio_";

    public string Name => "Magio GO";

    public string Type => TunerType;

    public bool IsSupported => true;

    public async Task<List<ChannelInfo>> GetChannels(bool enableCache, CancellationToken cancellationToken)
    {
        if (FindTuner() is not { } tuner || !magio.IsConfigured)
        {
            return [];
        }

        var channels = await magio.Channels.GetAsync(!enableCache, cancellationToken).ConfigureAwait(false);
        return channels.Select(c => ToChannelInfo(c, tuner.Id)).ToList();
    }

    public async Task<ILiveStream> GetChannelStream(
        string channelId, string streamId, IList<ILiveStream> currentLiveStreams, CancellationToken cancellationToken)
    {
        // Jellyfin asks every tuner in turn and takes this exception to mean "not mine".
        var channel = await FindAsync(channelId, cancellationToken).ConfigureAwait(false) ?? throw new FileNotFoundException();
        var stream = new MagioLiveStream(sources.Live(channel), channel.Id, FindTuner()?.Id, sources);
        try
        {
            await stream.Open(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Could not open Magio channel {Name}", channel.Name);
            throw new LiveTvConflictException($"Magio channel {channel.Name} is not available: {ex.Message}");
        }

        return stream;
    }

    public async Task<List<MediaSourceInfo>> GetChannelStreamMediaSources(string channelId, CancellationToken cancellationToken) =>
        await FindAsync(channelId, cancellationToken).ConfigureAwait(false) is { } channel ? [sources.Live(channel)] : [];

    public Task<List<TunerHostInfo>> DiscoverDevices(int discoveryDurationMs, CancellationToken cancellationToken) =>
        Task.FromResult(new List<TunerHostInfo>());

    internal static string ToJellyfinId(string channelId) => IdPrefix + channelId;

    internal static string FromJellyfinId(string id) =>
        id.StartsWith(IdPrefix, StringComparison.OrdinalIgnoreCase) ? id[IdPrefix.Length..] : id;

    internal static ChannelInfo ToChannelInfo(MagioChannel channel, string? tunerHostId) => new()
    {
        Id = ToJellyfinId(channel.Id),
        TunerChannelId = ToJellyfinId(channel.Id),
        TunerHostId = tunerHostId,
        Number = channel.Number.ToString(System.Globalization.CultureInfo.InvariantCulture),
        Name = channel.Name,
        ChannelType = ChannelType.TV,
        ChannelGroup = channel.Category,
        ImageUrl = channel.Logo,
        HasImage = !string.IsNullOrEmpty(channel.Logo),
    };

    private TunerHostInfo? FindTuner() =>
        ((LiveTvOptions)configuration.GetConfiguration("livetv")).TunerHosts.FirstOrDefault(t => t.Type == TunerType);

    private async Task<MagioChannel?> FindAsync(string channelId, CancellationToken cancellationToken)
    {
        if (!channelId.StartsWith(IdPrefix, StringComparison.OrdinalIgnoreCase) || !magio.IsConfigured)
        {
            return null;
        }

        var id = FromJellyfinId(channelId);
        return (await magio.Channels.GetAsync(false, cancellationToken).ConfigureAwait(false)).FirstOrDefault(c => c.Id == id);
    }
}

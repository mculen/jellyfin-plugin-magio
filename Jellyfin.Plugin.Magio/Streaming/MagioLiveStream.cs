using System.Globalization;
using Jellyfin.Plugin.Magio.Api;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;

namespace Jellyfin.Plugin.Magio.Streaming;

/// <summary>A channel Jellyfin has opened. Everyone watching or recording it shares this instance.</summary>
internal sealed class MagioLiveStream(MediaSourceInfo source, string channelId, string? tunerHostId, MediaSourceBuilder builder) : ILiveStream
{
    public int ConsumerCount { get; set; } = 1;

    public string? OriginalStreamId { get; set; }

    public string? TunerHostId { get; } = tunerHostId;

    public bool EnableStreamSharing { get; private set; } = true;

    public MediaSourceInfo MediaSource { get; set; } = source;

    public string UniqueId { get; } = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);

    public Task Open(CancellationToken openCancellationToken) =>
        builder.ProbeAsync(MediaSource, StreamService.Live, channelId, openCancellationToken);

    public Task Close()
    {
        // The CDN session is dropped once it has been idle for a while; nothing is held open until then.
        EnableStreamSharing = false;
        return Task.CompletedTask;
    }

    public Stream GetStream() => throw new NotSupportedException("Magio streams are read through their manifest.");

    public void Dispose()
    {
    }
}

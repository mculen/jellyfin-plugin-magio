using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.Magio.Api;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Magio.Streaming;

/// <summary>Describes Magio streams to Jellyfin.</summary>
internal sealed class MediaSourceBuilder(StreamRegistry streams, IMediaEncoder encoder, ILogger<MediaSourceBuilder> logger)
{
    private static readonly TimeSpan _probeTimeout = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<string, Task<MediaInfo>> _probes = new();

    public MediaSourceInfo Live(MagioChannel channel) => new()
    {
        Id = StableId("live", channel.Id),
        Name = channel.Name,
        Path = streams.GetUrl(StreamService.Live, channel.Id),
        Protocol = MediaProtocol.Http,
        IsInfiniteStream = true,
        RequiresOpening = true,
        RequiresClosing = true,

        // The manifest is only readable by the server itself, so clients get a remux or a transcode.
        SupportsDirectPlay = false,
        SupportsDirectStream = true,
        SupportsTranscoding = true,
        UseMostCompatibleTranscodingProfile = true,

        // Placeholders until the stream is opened and probed.
        MediaStreams =
        [
            new MediaStream { Type = MediaStreamType.Video, Index = -1, IsInterlaced = true },
            new MediaStream { Type = MediaStreamType.Audio, Index = -1 },
        ],
    };

    public MediaSourceInfo Archive(string scheduleId, TimeSpan? duration) => new()
    {
        Id = StableId("archive", scheduleId),
        Path = streams.GetUrl(StreamService.Archive, scheduleId),
        Protocol = MediaProtocol.Http,
        RunTimeTicks = duration?.Ticks,
        SupportsDirectPlay = false,
        SupportsDirectStream = true,
        SupportsTranscoding = true,
    };

    /// <summary>
    /// Opens the stream and lists its tracks. Jellyfin's own live probe waits three seconds and then keeps
    /// only one nameless audio track; doing it here starts faster and leaves the choice of language.
    /// </summary>
    public async Task ProbeAsync(MediaSourceInfo source, StreamService service, string id, CancellationToken cancellationToken)
    {
        var (_, signature) = await streams.Get(service, id).GetManifestAsync(cancellationToken).ConfigureAwait(false);

        // Streams with the same manifest description also look the same to FFmpeg, whichever airing it is.
        if (_probes.Count > 1000)
        {
            _probes.Clear();
        }

        var probe = _probes.GetOrAdd(signature, _ => RunProbeAsync(source));
        try
        {
            var info = await probe.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (info.MediaStreams is not { Count: > 0 })
            {
                throw new InvalidDataException("no streams found");
            }

            source.Container = info.Container;
            source.Bitrate = info.Bitrate;
            source.MediaStreams = info.MediaStreams.Select(Describe).ToList();
            source.InferTotalBitrate();
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Jellyfin can still probe or transcode without the details.
            _probes.TryRemove(new(signature, probe));
            logger.LogWarning("Could not probe the Magio stream: {Reason}", ex.Message);
        }
    }

    private static string StableId(string kind, string id) =>
        Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes($"magio/{kind}/{id}"))).ToLowerInvariant();

    /// <summary>Copies a probed stream, since Jellyfin edits them in place, and names Magio's special audio tracks.</summary>
    private static MediaStream Describe(MediaStream stream)
    {
        var copy = System.Text.Json.JsonSerializer.Deserialize<MediaStream>(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(stream))!;
        if (copy.Type == MediaStreamType.Audio && string.IsNullOrEmpty(copy.Title))
        {
            copy.Title = copy.Language switch
            {
                "ads" => "Audio description",
                "qaa" or "mul" or "mis" => "Original",
                _ => copy.Title,
            };
        }

        return copy;
    }

    private async Task<MediaInfo> RunProbeAsync(MediaSourceInfo source)
    {
        using var timeout = new CancellationTokenSource(_probeTimeout);
        return await encoder.GetMediaInfo(
            new MediaInfoRequest
            {
                MediaSource = new MediaSourceInfo { Path = source.Path, Protocol = source.Protocol, AnalyzeDurationMs = 3000 },
                MediaType = DlnaProfileType.Video,
            },
            timeout.Token).ConfigureAwait(false);
    }
}

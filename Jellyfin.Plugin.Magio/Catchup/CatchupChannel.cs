using System.Globalization;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.Magio.Api;
using Jellyfin.Plugin.Magio.Guide;
using Jellyfin.Plugin.Magio.Streaming;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.Magio.Catchup;

/// <summary>Magio's seven-day archive, browsed as channel, day and programme.</summary>
internal sealed class CatchupChannel(MagioService magio, MediaSourceBuilder sources) : IChannel, IRequiresMediaInfoCallback, IHasCacheKey
{
    private static readonly CultureInfo _slovak = GetSlovak();

    // Days and times are shown as broadcast, whatever time zone the server's container is in.
    private static readonly TimeZoneInfo _zone = TimeZoneInfo.TryFindSystemTimeZoneById("Europe/Bratislava", out var zone) ? zone : TimeZoneInfo.Local;

    public string Name => "Magio GO Archive";

    public string Description => "The last seven days on Magio GO.";

    public string DataVersion => "1";

    public string HomePageUrl => "https://www.magiogo.sk";

    public ChannelParentalRating ParentalRating => ChannelParentalRating.GeneralAudience;

    private static DateTime Today => TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, _zone).Date;

    public InternalChannelFeatures GetChannelFeatures() => new()
    {
        MediaTypes = [ChannelMediaType.Video],
        ContentTypes = [ChannelMediaContentType.Clip, ChannelMediaContentType.Movie, ChannelMediaContentType.Episode],
    };

    public bool IsEnabledFor(string userId) => IsEnabled();

    /// <summary>Jellyfin keeps folder contents for three hours; a new key every half hour lets finished programmes appear sooner.</summary>
    public string? GetCacheKey(string? userId) =>
        (DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 1800).ToString(CultureInfo.InvariantCulture) + (IsEnabled() ? "on" : "off");

    public async Task<ChannelItemResult> GetChannelItems(InternalChannelItemQuery query, CancellationToken cancellationToken)
    {
        if (!IsEnabled())
        {
            return new ChannelItemResult();
        }

        var parts = (query.FolderId ?? string.Empty).Split('/');
        IReadOnlyList<ChannelItemInfo> items = parts switch
        {
            ["channel", var channelId] => GetDays(channelId),
            ["day", var channelId, var date] => await GetProgrammesAsync(
                channelId, DateTime.ParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false),
            _ => await GetChannelsAsync(cancellationToken).ConfigureAwait(false),
        };
        return new ChannelItemResult { Items = items, TotalRecordCount = items.Count };
    }

    public async Task<IEnumerable<MediaSourceInfo>> GetChannelItemMediaInfo(string id, CancellationToken cancellationToken)
    {
        if (!IsEnabled() || id.Split('/') is not ["programme", var scheduleId])
        {
            return [];
        }

        var source = sources.Archive(scheduleId, null);
        await sources.ProbeAsync(source, StreamService.Archive, scheduleId, cancellationToken).ConfigureAwait(false);
        return [source];
    }

    public Task<DynamicImageResponse> GetChannelImage(ImageType type, CancellationToken cancellationToken) =>
        Task.FromResult(new DynamicImageResponse { HasImage = false });

    public IEnumerable<ImageType> GetSupportedChannelImages() => [];

    internal static ChannelItemInfo ToItem(Programme programme)
    {
        var start = TimeZoneInfo.ConvertTimeFromUtc(programme.Start, _zone);
        var episode = (programme.Season, programme.Episode) switch
        {
            ({ } s, { } e) => $" S{s:00}E{e:00}",
            (null, { } e) => $" ({e})",
            _ => string.Empty,
        };
        return new ChannelItemInfo
        {
            Id = "programme/" + programme.ScheduleId,
            Name = $"{start:HH:mm} {programme.Title}{episode}",
            Type = ChannelItemType.Media,
            MediaType = ChannelMediaType.Video,
            ContentType = programme.Kind switch
            {
                ProgrammeKind.Movie => ChannelMediaContentType.Movie,
                ProgrammeKind.Episode => ChannelMediaContentType.Episode,
                _ => ChannelMediaContentType.Clip,
            },
            SeriesName = programme.Kind == ProgrammeKind.Episode ? programme.Title : null,
            ParentIndexNumber = programme.Season,
            IndexNumber = programme.Episode,
            OriginalTitle = programme.OriginalTitle,
            Overview = string.Join("\n\n", new[] { programme.EpisodeTitle, programme.Description }.Where(t => !string.IsNullOrEmpty(t))),
            Genres = programme.Genres.ToList(),
            People =
            [
                .. programme.Directors.Select(n => new PersonInfo { Name = n, Type = PersonKind.Director }),
                .. programme.Actors.Select(n => new PersonInfo { Name = n, Type = PersonKind.Actor }),
            ],
            ImageUrl = programme.Thumbnail ?? programme.Poster,
            ProductionYear = programme.Year,
            RunTimeTicks = (programme.End - programme.Start).Ticks,
            DateCreated = programme.Start,
            StartDate = programme.Start,
            EndDate = programme.End,
        };
    }

    private static CultureInfo GetSlovak()
    {
        try
        {
            return CultureInfo.GetCultureInfo("sk-SK");
        }
        catch (CultureNotFoundException)
        {
            return CultureInfo.InvariantCulture;
        }
    }

    private static List<ChannelItemInfo> GetDays(string channelId) =>
        Enumerable.Range(0, GuideStore.ArchiveLength.Days + 1).Select(ago => Today.AddDays(-ago)).Select(day => new ChannelItemInfo
        {
            Id = string.Create(CultureInfo.InvariantCulture, $"day/{channelId}/{day:yyyy-MM-dd}"),
            Name = day.ToString("yyyy-MM-dd dddd", _slovak),
            Type = ChannelItemType.Folder,
            FolderType = ChannelFolderType.Container,
            DateCreated = day,
        }).ToList();

    private bool IsEnabled() => magio.IsConfigured && Plugin.Instance?.Configuration.EnableCatchup == true;

    private async Task<List<ChannelItemInfo>> GetChannelsAsync(CancellationToken cancellationToken) =>
        (await magio.Channels.GetAsync(false, cancellationToken).ConfigureAwait(false)).Where(c => c.HasArchive).Select(c => new ChannelItemInfo
        {
            Id = "channel/" + c.Id,
            Name = c.Name,
            Type = ChannelItemType.Folder,
            FolderType = ChannelFolderType.Container,
            ImageUrl = c.Logo,
        }).ToList();

    private async Task<List<ChannelItemInfo>> GetProgrammesAsync(string channelId, DateTime date, CancellationToken cancellationToken)
    {
        var start = TimeZoneInfo.ConvertTimeToUtc(date, _zone);
        var end = TimeZoneInfo.ConvertTimeToUtc(date.AddDays(1), _zone);
        var now = DateTime.UtcNow;
        var programmes = await magio.Guide.GetAsync(channelId, start, end, background: false, cancellationToken).ConfigureAwait(false);
        return programmes
            .Where(p => p.ScheduleId is not null && p.Start >= start && p.End <= now && p.Start > now - GuideStore.ArchiveLength)
            .Select(ToItem)
            .ToList();
    }
}

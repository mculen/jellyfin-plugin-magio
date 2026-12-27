using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Jellyfin.Plugin.Magio.Api;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.LiveTv;

namespace Jellyfin.Plugin.Magio.LiveTv;

/// <summary>Supplies Magio's programme guide.</summary>
internal sealed class MagioListingsProvider(MagioService magio) : IListingsProvider
{
    public const string ProviderType = "magio";

    public string Name => "Magio GO";

    public string Type => ProviderType;

    public async Task<IEnumerable<ProgramInfo>> GetProgramsAsync(
        ListingsProviderInfo info, string channelId, DateTime startDateUtc, DateTime endDateUtc, CancellationToken cancellationToken)
    {
        var programmes = await magio.Guide
            .GetAsync(MagioTunerHost.FromJellyfinId(channelId), startDateUtc, endDateUtc, background: true, cancellationToken)
            .ConfigureAwait(false);
        return programmes.Select(p => ToProgramInfo(p, channelId)).ToList();
    }

    public Task Validate(ListingsProviderInfo info, bool validateLogin, bool validateListings) => Task.CompletedTask;

    public Task<List<NameIdPair>> GetLineups(ListingsProviderInfo info, string country, string location) =>
        Task.FromResult(new List<NameIdPair>());

    public async Task<List<ChannelInfo>> GetChannels(ListingsProviderInfo info, CancellationToken cancellationToken) =>
        magio.IsConfigured
            ? (await magio.Channels.GetAsync(false, cancellationToken).ConfigureAwait(false)).Select(c => MagioTunerHost.ToChannelInfo(c, null)).ToList()
            : [];

    internal static ProgramInfo ToProgramInfo(Programme programme, string channelId)
    {
        var series = programme.Kind == ProgrammeKind.Episode;
        var program = new ProgramInfo
        {
            Id = $"magio_{programme.ScheduleId ?? programme.Start.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture)}",
            ChannelId = channelId,
            Name = programme.Title,
            EpisodeTitle = series ? programme.EpisodeTitle : null,
            Overview = programme.Description,
            StartDate = programme.Start,
            EndDate = programme.End,
            Genres = programme.Genres.ToList(),
            ProductionYear = programme.Year,
            IsMovie = programme.Kind == ProgrammeKind.Movie,
            IsSeries = series,
            IsNews = programme.IsNews,
            IsSports = programme.IsSports,
            IsKids = programme.IsKids,
            SeasonNumber = programme.Season,
            EpisodeNumber = programme.Episode,
            ImageUrl = programme.Poster ?? programme.Thumbnail,
            ThumbImageUrl = programme.Thumbnail,
            HasImage = (programme.Poster ?? programme.Thumbnail) is not null,

            // Magio's own series ids are not used, because the season is part of the title there.
            SeriesId = series ? Hash(programme.Title) : null,
            Etag = Hash(JsonSerializer.Serialize(programme)),
        };

        // Series recordings skip airings that share a show id, so set it only for a known episode.
        if (series && programme.Episode is not null)
        {
            program.ShowId = Hash($"{programme.Title}/{programme.Season}/{programme.Episode}");
        }

        return program;
    }

    private static string Hash(string text) => Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
}

using System.Text.Json;
using Jellyfin.Plugin.Magio.Api;
using Jellyfin.Plugin.Magio.Catchup;
using Jellyfin.Plugin.Magio.LiveTv;

namespace Jellyfin.Plugin.Magio.Tests;

public class ProgrammeParserTests
{
    [Theory]
    [InlineData("Kosti X.", "Kosti", 10)]
    [InlineData("Poirot VIII", "Poirot", 8)]
    [InlineData("Simpsonovci XXXIV.", "Simpsonovci", 34)]
    [InlineData("Alžbetin dvor", "Alžbetin dvor", null)]
    [InlineData("Dr. House", "Dr. House", null)]
    public void Season_is_read_from_the_title(string title, string name, int? season) =>
        Assert.Equal((name, season), ProgrammeParser.SplitSeason(title));

    // The categories and expected kinds match magiogo-iptv-server's own test data.
    [Theory]
    [InlineData("MSEPGC_MV", "Film", null, null, "Movie", null)]
    [InlineData("MSEPGC_Series", "Kosti III.", "s", "5", "Episode", 3)]
    [InlineData("MSEPGC_Kids", "Rozprávka II", "s", "5", "Episode", 2)]
    [InlineData("MSEPGC_News", "Správy", "s", "5", "Other", null)]
    [InlineData("EPG_CATEGORIES_V2_ID.14", "Film", "s", null, "Movie", null)]
    [InlineData("EPG_CATEGORIES_V2_ID.1G", "Poirot VIII.", "s", "5", "Episode", 8)]
    [InlineData("EPG_CATEGORIES_V2_ID.2G", "Peniaze", "s", "5", "Other", null)]
    public void Kind_follows_the_category(string code, string title, string? series, string? episode, string kind, int? season)
    {
        var programme = Parse(code, title, series, episode)!;
        Assert.Equal(kind, programme.Kind.ToString());
        Assert.Equal(season, programme.Season);
    }

    [Fact]
    public void Episode_maps_to_a_recordable_series()
    {
        var programme = Parse("MSEPGC_Series", "Kosti III.", "s", "5")!;
        var program = MagioListingsProvider.ToProgramInfo(programme, "magio_1");
        Assert.Equal(("Kosti", 3, 5, true, false), (program.Name, program.SeasonNumber, program.EpisodeNumber, program.IsSeries, program.IsMovie));
        Assert.Equal("Pilot", program.EpisodeTitle);
        Assert.Equal("Popis", program.Overview);
        Assert.Equal("p_VERT.jpg", program.ImageUrl);
        Assert.Equal("t.jpg", program.ThumbImageUrl);
        Assert.Equal(program.SeriesId, MagioListingsProvider.ToProgramInfo(Parse("MSEPGC_Series", "Kosti IV.", "s2", "1")!, "magio_1").SeriesId);

        // 11:00 UTC in December is noon in Bratislava.
        Assert.Equal("12:00 Kosti S03E05", CatchupChannel.ToItem(programme).Name);
    }

    [Fact]
    public void Sparse_and_broken_entries_do_not_throw()
    {
        Assert.Null(ProgrammeParser.Parse(JsonSerializer.Deserialize<JsonElement>("""{"program":null}""")));
        var sparse = ProgrammeParser.Parse(JsonSerializer.Deserialize<JsonElement>(
            """{"channel":{"id":1},"startTimeUTC":0,"endTimeUTC":5,"program":{"title":"A","programCategory":null,"programValue":null,"images":null}}"""));
        Assert.Equal("A", sparse!.Title);
    }

    private static Programme? Parse(string code, string title, string? series, string? episode)
    {
        var json = JsonSerializer.Serialize(new
        {
            channel = new { id = 1 },
            scheduleId = 99,
            startTimeUTC = DateTimeOffset.Parse("2026-12-27T11:00:00Z").ToUnixTimeMilliseconds(),
            endTimeUTC = DateTimeOffset.Parse("2026-12-27T12:00:00Z").ToUnixTimeMilliseconds(),
            program = new
            {
                title,
                description = "Pilot\nPopis",
                episodeTitle = "Pilot",
                programValue = new { episodeId = episode, seasonNumber = (string?)null, creationYear = "2019", seriesId = series },
                images = new[] { "t.jpg", "p_VERT.jpg" },
                programRole = new { directors = Array.Empty<object>(), actors = new[] { new { fullName = "Emily" } } },
                programCategory = new { mscname = code, subCategories = new[] { new { desc = "Krimi" } } },
            },
        });
        return ProgrammeParser.Parse(JsonSerializer.Deserialize<JsonElement>(json));
    }
}

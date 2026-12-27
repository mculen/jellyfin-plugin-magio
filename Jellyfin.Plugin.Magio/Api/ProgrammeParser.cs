using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.Magio.Api;

/// <summary>Turns Magio guide entries into programmes.</summary>
internal static partial class ProgrammeParser
{
    public static Programme? Parse(JsonElement airing)
    {
        if (airing.Prop("program") is not { } program
            || airing.Prop("channel")?.Text("id") is not { } channelId
            || airing.Long("startTimeUTC") is not { } start
            || airing.Long("endTimeUTC") is not { } end
            || end <= start)
        {
            return null;
        }

        var title = (program.Text("title") ?? string.Empty).Trim();
        var value = program.Prop("programValue") ?? default;
        var category = program.Prop("programCategory") ?? default;
        var episode = value.Int("episodeId");
        var season = value.Int("seasonNumber");
        var code = category.Text("mscname") ?? string.Empty;
        var kids = code == "MSEPGC_Kids" || IsGroup(code, '5');
        var kind = KindOf(code, kids, episode, value.Text("seriesId"));
        if (kind == ProgrammeKind.Episode)
        {
            // Magio leaves the season number empty and writes it into the title instead.
            var (name, parsed) = SplitSeason(title);
            title = name;
            season ??= parsed;
        }

        var episodeTitle = program.Text("episodeTitle");
        var description = program.Text("description");
        if (!string.IsNullOrEmpty(episodeTitle) && description?.StartsWith(episodeTitle + "\n", StringComparison.Ordinal) == true)
        {
            description = description[(episodeTitle.Length + 1)..];
        }

        var images = program.Items("images").Select(i => i.GetString()).OfType<string>().ToList();
        var roles = program.Prop("programRole") ?? default;
        return new Programme
        {
            ChannelId = channelId,
            ScheduleId = airing.Text("scheduleId"),
            Start = DateTimeOffset.FromUnixTimeMilliseconds(start).UtcDateTime,
            End = DateTimeOffset.FromUnixTimeMilliseconds(end).UtcDateTime,
            Title = title,
            OriginalTitle = program.Text("originalTitle"),
            EpisodeTitle = episodeTitle,
            Description = description,
            Kind = kind,
            Season = kind == ProgrammeKind.Episode ? season : null,
            Episode = kind == ProgrammeKind.Episode ? episode : null,
            Year = value.Int("creationYear"),
            IsKids = kids,
            IsNews = code == "MSEPGC_News" || IsGroup(code, '2'),
            IsSports = code == "MSEPGC_Sports" || IsGroup(code, '4'),
            Genres = category.Items("subCategories").Select(c => c.Text("desc")).OfType<string>().ToList(),
            Directors = roles.Items("directors").Select(p => p.Text("fullName")).OfType<string>().ToList(),
            Actors = roles.Items("actors").Select(p => p.Text("fullName")).OfType<string>().ToList(),
            Poster = images.FirstOrDefault(i => i.Contains("_VERT", StringComparison.Ordinal)),
            Thumbnail = images.FirstOrDefault(),
        };
    }

    /// <summary>Splits "Kosti X." into "Kosti" and 10.</summary>
    internal static (string Title, int? Season) SplitSeason(string title)
    {
        var match = SeasonNumber().Match(title);
        return match.Success && match.Groups["n"].Length > 0
            ? (title[..match.Index], FromRoman(match.Groups["n"].Value))
            : (title, null);
    }

    private static ProgrammeKind KindOf(string code, bool kids, int? episode, string? seriesId)
    {
        var fiction = IsGroup(code, '1');
        if (code == "MSEPGC_MV")
        {
            return ProgrammeKind.Movie;
        }

        if (code == "MSEPGC_Series" || ((fiction || kids) && !string.IsNullOrEmpty(seriesId) && episode is not null))
        {
            return ProgrammeKind.Episode;
        }

        return fiction && episode is null ? ProgrammeKind.Movie : ProgrammeKind.Other;
    }

    /// <summary>The first digit follows the DVB content groups: 1 fiction, 2 news, 4 sports, 5 children's.</summary>
    private static bool IsGroup(string code, char group)
    {
        const string Prefix = "EPG_CATEGORIES_V2_ID.";
        return code.Length > Prefix.Length && code.StartsWith(Prefix, StringComparison.Ordinal) && code[Prefix.Length] == group;
    }

    private static int FromRoman(string roman)
    {
        static int Digit(char c) => c switch { 'M' => 1000, 'D' => 500, 'C' => 100, 'L' => 50, 'X' => 10, 'V' => 5, _ => 1 };
        var total = 0;
        for (var i = 0; i < roman.Length; i++)
        {
            var digit = Digit(roman[i]);
            total += i + 1 < roman.Length && Digit(roman[i + 1]) > digit ? -digit : digit;
        }

        return total;
    }

    [GeneratedRegex(@" (?<n>M{0,3}(CM|CD|D?C{0,3})(XC|XL|L?X{0,3})(IX|IV|V?I{0,3}))\.?$", RegexOptions.ExplicitCapture)]
    private static partial Regex SeasonNumber();
}

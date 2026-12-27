namespace Jellyfin.Plugin.Magio.Api;

internal sealed record MagioChannel(string Id, int Number, string Name, string? Logo, bool HasArchive, string? Category);

internal enum ProgrammeKind
{
    Other,
    Movie,
    Episode,
}

/// <summary>One airing of a programme.</summary>
internal sealed record Programme
{
    public required string ChannelId { get; init; }

    /// <summary>Gets the id of this airing, which is what the archive plays; null when it cannot be replayed.</summary>
    public string? ScheduleId { get; init; }

    public required DateTime Start { get; init; }

    public required DateTime End { get; init; }

    public required string Title { get; init; }

    public string? OriginalTitle { get; init; }

    public string? EpisodeTitle { get; init; }

    public string? Description { get; init; }

    public ProgrammeKind Kind { get; init; }

    public int? Season { get; init; }

    public int? Episode { get; init; }

    public int? Year { get; init; }

    public bool IsNews { get; init; }

    public bool IsSports { get; init; }

    public bool IsKids { get; init; }

    public IReadOnlyList<string> Genres { get; init; } = [];

    public IReadOnlyList<string> Directors { get; init; } = [];

    public IReadOnlyList<string> Actors { get; init; } = [];

    public string? Poster { get; init; }

    public string? Thumbnail { get; init; }
}

internal enum StreamService
{
    /// <summary>A channel, addressed by channel id.</summary>
    Live,

    /// <summary>A finished airing, addressed by schedule id.</summary>
    Archive,
}

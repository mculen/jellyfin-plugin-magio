using System.Globalization;
using Jellyfin.Plugin.Magio.Api;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Magio.Guide;

/// <summary>
/// Keeps the guide by UTC day, for all channels at once. Fetching it channel by channel, the way
/// Jellyfin asks for it, would run into Magio's rate limit.
/// </summary>
internal sealed class GuideStore
{
    /// <summary>How far back Magio's archive reaches.</summary>
    public static readonly TimeSpan ArchiveLength = TimeSpan.FromDays(7);

    private static readonly TimeSpan _lifetime = TimeSpan.FromHours(3);
    private static readonly TimeSpan _retryAfterFailure = TimeSpan.FromMinutes(5);

    // A guide refresh walks through every day once per channel, so the days stay in memory while it runs.
    // A hundred thousand programmes should not stay there for the rest of the day, though.
    private static readonly TimeSpan _memoryLifetime = TimeSpan.FromMinutes(10);

    private readonly MagioClient _client;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly string _directory;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly Dictionary<DateOnly, Day> _days = [];
    private readonly ITimer _forget;

    public GuideStore(MagioClient client, string stateDirectory, TimeProvider time, ILogger logger)
    {
        _client = client;
        _time = time;
        _logger = logger;
        _directory = Path.Combine(stateDirectory, "guide");
        _forget = time.CreateTimer(_ => Forget(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Gets a channel's programmes that overlap a period.</summary>
    /// <param name="channelId">The channel.</param>
    /// <param name="start">The start of the period, in UTC.</param>
    /// <param name="end">The end of the period, in UTC.</param>
    /// <param name="background">Whether to let everything else go first.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task<IReadOnlyList<Programme>> GetAsync(string channelId, DateTime start, DateTime end, bool background, CancellationToken cancellationToken)
    {
        var programmes = new SortedDictionary<DateTime, Programme>();

        // Programmes are filed under the day they start, so look back far enough to catch a long one.
        var last = DateOnly.FromDateTime(end);
        for (var date = DateOnly.FromDateTime(start.AddHours(-4)); date <= last; date = date.AddDays(1))
        {
            var day = await GetDayAsync(date, background, cancellationToken).ConfigureAwait(false);
            foreach (var programme in day.Programmes.GetValueOrDefault(channelId, []))
            {
                if (programme.End > start && programme.Start < end)
                {
                    programmes[programme.Start] = programme;
                }
            }
        }

        return programmes.Values.ToList();
    }

    private async Task<Day> GetDayAsync(DateOnly date, bool background, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = _time.GetUtcNow();
            var file = Path.Combine(_directory, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".json");
            if (!_days.TryGetValue(date, out var day) && StateFile.Read<Saved>(file) is { } saved)
            {
                day = new Day(saved);
            }

            if (day is null || IsStale(date, day.FetchedAt, now))
            {
                try
                {
                    var programmes = await _client.GetGuideDayAsync(date, background, cancellationToken).ConfigureAwait(false);
                    var fetched = new Saved(_time.GetUtcNow(), programmes);
                    day = new Day(fetched);
                    Save(file, fetched);
                }
                catch (MagioException ex) when (day is not null)
                {
                    _logger.LogWarning("Using the saved Magio guide for {Date}: {Reason}", date, ex.Message);
                    day.FetchedAt = now - _lifetime + _retryAfterFailure;
                }
            }

            _days[date] = day;
            _forget.Change(_memoryLifetime, Timeout.InfiniteTimeSpan);
            return day;
        }
        finally
        {
            _lock.Release();
        }
    }

    private void Forget()
    {
        // If someone is reading right now, the timer has already been set again.
        if (_lock.Wait(0))
        {
            _days.Clear();
            _lock.Release();
        }
    }

    /// <summary>A day that was over when it was fetched never changes; any other is refreshed every few hours.</summary>
    private static bool IsStale(DateOnly date, DateTimeOffset fetchedAt, DateTimeOffset now)
    {
        var over = new DateTimeOffset(date.AddDays(1).ToDateTime(new TimeOnly(2, 0)), TimeSpan.Zero);
        return fetchedAt < over && now - fetchedAt > _lifetime;
    }

    private void Save(string file, Saved saved)
    {
        try
        {
            StateFile.Write(file, saved);
            var oldest = DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime - ArchiveLength).AddDays(-2)
                .ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            foreach (var old in Directory.GetFiles(_directory, "*.json"))
            {
                if (string.CompareOrdinal(Path.GetFileNameWithoutExtension(old), oldest) < 0)
                {
                    File.Delete(old);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not save the Magio guide");
        }
    }

    internal sealed record Saved(DateTimeOffset FetchedAt, IReadOnlyList<Programme> Programmes);

    private sealed class Day(Saved saved)
    {
        public DateTimeOffset FetchedAt { get; set; } = saved.FetchedAt;

        public Dictionary<string, List<Programme>> Programmes { get; } =
            saved.Programmes.GroupBy(p => p.ChannelId).ToDictionary(g => g.Key, g => g.ToList());
    }
}

namespace Jellyfin.Plugin.Magio.Api;

/// <summary>
/// Spaces requests to the Magio API, which rate-limits aggressively. Playback goes first; the guide
/// uses the gaps and slows down further each time Magio answers 429.
/// </summary>
internal sealed class ApiGate(TimeProvider time)
{
    private static readonly TimeSpan _spacing = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan _maxGuideSpacing = TimeSpan.FromSeconds(60);

    // Magio asks for a minute after a 429, although it clears within seconds.
    private static readonly TimeSpan _playbackCooldown = TimeSpan.FromSeconds(4);

    private readonly Lock _lock = new();
    private TimeSpan _guideSpacing = TimeSpan.FromSeconds(6);
    private DateTimeOffset _next;
    private DateTimeOffset _nextGuide;
    private int _foregroundWaiting;

    /// <summary>Waits for a turn. Throws instead of waiting longer than <paramref name="maxWait"/>.</summary>
    public async Task WaitAsync(bool background, TimeSpan? maxWait, CancellationToken cancellationToken)
    {
        if (!background)
        {
            Interlocked.Increment(ref _foregroundWaiting);
        }

        try
        {
            while (true)
            {
                TimeSpan delay;
                lock (_lock)
                {
                    var now = time.GetUtcNow();
                    delay = _next - now;
                    if (background)
                    {
                        delay = Max(delay, _nextGuide - now);
                        if (Volatile.Read(ref _foregroundWaiting) > 0)
                        {
                            delay = Max(delay, TimeSpan.FromMilliseconds(250));
                        }
                    }

                    if (delay <= TimeSpan.Zero)
                    {
                        _next = now + _spacing;
                        _nextGuide = Max(_nextGuide, now + _guideSpacing);
                        return;
                    }
                }

                if (delay > maxWait)
                {
                    throw new MagioException($"Magio is rate-limiting this server; try again in {Math.Ceiling(delay.TotalSeconds)} s.", "COOLDOWN");
                }

                await Task.Delay(delay, time, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            if (!background)
            {
                Interlocked.Decrement(ref _foregroundWaiting);
            }
        }
    }

    /// <summary>Holds everyone back after an overload answer.</summary>
    public void Cooldown(TimeSpan delay, bool rateLimited, bool brief)
    {
        lock (_lock)
        {
            var now = time.GetUtcNow();

            // Only the guide waits out the whole period, so that it never blocks someone pressing play.
            var shared = rateLimited && brief && delay > _playbackCooldown ? _playbackCooldown : delay;
            _next = Max(_next, now + shared);
            if (rateLimited)
            {
                _guideSpacing = _guideSpacing * 2 > _maxGuideSpacing ? _maxGuideSpacing : _guideSpacing * 2;
                _nextGuide = Max(_nextGuide, now + delay);
            }
        }
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;
}

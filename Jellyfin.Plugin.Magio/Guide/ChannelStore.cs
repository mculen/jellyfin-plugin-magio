using Jellyfin.Plugin.Magio.Api;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Magio.Guide;

/// <summary>Remembers the channel list, across restarts too.</summary>
internal sealed class ChannelStore(MagioClient client, string stateDirectory, TimeProvider time, ILogger logger)
{
    private static readonly TimeSpan _lifetime = TimeSpan.FromHours(12);
    private static readonly TimeSpan _refreshGrace = TimeSpan.FromMinutes(1);

    private readonly string _file = Path.Combine(stateDirectory, "channels.json");
    private readonly SemaphoreSlim _lock = new(1, 1);
    private Saved? _saved;

    /// <param name="refresh">Whether to ask Magio even though the saved list is recent.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task<IReadOnlyList<MagioChannel>> GetAsync(bool refresh, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _saved ??= StateFile.Read<Saved>(_file);

            // One guide refresh asks several times in a row.
            var age = time.GetUtcNow() - (_saved?.At ?? DateTimeOffset.MinValue);
            if (_saved is not null && age < (refresh ? _refreshGrace : _lifetime))
            {
                return _saved.Channels;
            }

            try
            {
                var channels = await client.GetChannelsAsync(cancellationToken).ConfigureAwait(false);
                if (channels.Count == 0)
                {
                    throw new MagioException("Magio returned an empty channel list.");
                }

                _saved = new Saved(time.GetUtcNow(), channels);
                StateFile.Write(_file, _saved);
            }
            catch (MagioException ex) when (_saved is not null)
            {
                // Without a list Jellyfin would drop every channel, along with its recording timers.
                logger.LogWarning("Keeping the previous Magio channel list: {Reason}", ex.Message);
            }
            catch (Exception ex) when (_saved is not null && ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "Could not save the Magio channel list");
            }

            return _saved!.Channels;
        }
        finally
        {
            _lock.Release();
        }
    }

    internal sealed record Saved(DateTimeOffset At, IReadOnlyList<MagioChannel> Channels);
}

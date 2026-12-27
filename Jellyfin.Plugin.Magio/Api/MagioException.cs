namespace Jellyfin.Plugin.Magio.Api;

/// <summary>A failure reported by, or while talking to, Magio. The message is safe to log and to show.</summary>
public class MagioException : Exception
{
    public MagioException(string message, string? code = null, Exception? inner = null)
        : base(message, inner)
    {
        Code = code;
    }

    public string? Code { get; }

    /// <summary>Gets a value indicating whether Magio turned the credentials or token down, as opposed to being unreachable.</summary>
    public bool IsRejection { get; init; }
}

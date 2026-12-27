using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Magio.Configuration;

/// <summary>Settings edited on the plugin's dashboard page.</summary>
public class PluginConfiguration : BasePluginConfiguration
{
    public const string DefaultApiUrl = "https://skgo.magio.tv";

    public string Username { get; set; } = string.Empty;

    public string Password { get; set; } = string.Empty;

    /// <summary>Gets or sets the name this server is listed under among the account's devices.</summary>
    public string DeviceName { get; set; } = "Jellyfin";

    /// <summary>Gets or sets the Magio device profile, OTT_STB or OTT_ANDROID.</summary>
    public string DeviceType { get; set; } = "OTT_STB";

    /// <summary>Gets or sets the tallest video to pick, in lines. 0 picks the best there is.</summary>
    public int MaxHeight { get; set; }

    /// <summary>Gets or sets a value indicating whether the plugin keeps a Magio tuner and guide in Live TV.</summary>
    public bool EnableLiveTv { get; set; } = true;

    /// <summary>Gets or sets a value indicating whether the seven-day archive is offered as a channel.</summary>
    public bool EnableCatchup { get; set; } = true;

    public string ApiUrl { get; set; } = DefaultApiUrl;
}

using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.Magio.Configuration;

namespace Jellyfin.Plugin.Magio.Api;

/// <summary>An immutable snapshot of the account settings.</summary>
internal sealed record MagioSettings(string Username, string Password, string DeviceName, string DeviceType, string ApiUrl)
{
    public bool IsConfigured => !string.IsNullOrWhiteSpace(Username) && !string.IsNullOrWhiteSpace(Password);

    /// <summary>Gets the web app's address, which the API expects as the request origin.</summary>
    public string Origin => "https://www.magiogo.sk";

    public string AppVersion => DeviceType == "OTT_ANDROID" ? "5.0.0" : "0.0.0";

    /// <summary>Gets a folder name that separates the saved state of different accounts without naming them.</summary>
    public string StateKey => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(string.Join('\n', Username, DeviceName, DeviceType, ApiUrl))))[..16].ToLowerInvariant();

    public static MagioSettings From(PluginConfiguration config) => new(
        config.Username.Trim(),
        config.Password,
        string.IsNullOrWhiteSpace(config.DeviceName) ? "Jellyfin" : config.DeviceName.Trim(),
        string.IsNullOrWhiteSpace(config.DeviceType) ? "OTT_STB" : config.DeviceType.Trim(),
        (string.IsNullOrWhiteSpace(config.ApiUrl) ? PluginConfiguration.DefaultApiUrl : config.ApiUrl.Trim()).TrimEnd('/'));
}

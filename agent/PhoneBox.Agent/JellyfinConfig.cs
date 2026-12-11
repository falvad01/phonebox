using System.Net;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace PhoneBox.Agent;

/// <summary>
/// The Jellyfin server of the Jellyfin widget (Settings › General › Jellyfin). Off by default. The address, the API key and
/// the chosen user stay on this computer: none of them is in <see cref="AgentConfig.ToPublic"/> or the log, and the key is
/// write-only even for the settings page, which gets "apiKeySet" instead.
/// </summary>
public sealed class JellyfinConfig
{
    internal const int MaxUrl = 2048, MaxKey = 128, MaxUserName = 200;

    /// <summary>Only <c>true</c> turns it on; any other value a hand edit leaves turns it off.</summary>
    [JsonConverter(typeof(OptInBoolJsonConverter))]
    public bool Enabled { get; set; }
    /// <summary>https to any server, or http to a private or loopback address (a name is checked when it connects).</summary>
    public string? Url { get; set; }
    /// <summary>An API key (Jellyfin › Dashboard › API Keys). Settings may write it but never read it.</summary>
    public string? ApiKey { get; set; }
    /// <summary>The user whose Continue watching and Latest additions are shown.</summary>
    public string? UserId { get; set; }
    /// <summary>That user's name, only for the settings page's list before it is loaded again.</summary>
    public string? UserName { get; set; }

    /// <summary>
    /// The server address as a base for relative calls; null unless the API key may be sent there: https, or http to an
    /// address on the local network, without a login, a query or a fragment.
    /// </summary>
    internal static Uri? ParseServer(string? url)
    {
        var text = (url ?? "").Trim();
        if (text.Length is 0 or > MaxUrl || text.Any(c => c <= ' ' || c is '?' or '#' or '\\')) return null;
        if (!Uri.TryCreate(text.TrimEnd('/') + "/", UriKind.Absolute, out var u)) return null;
        if (u.Scheme is not ("http" or "https") || u.Host.Length == 0 || u.UserInfo.Length > 0) return null;
        return u.Scheme == "http" && IPAddress.TryParse(u.IdnHost, out var ip) && !KlipperConfig.IsLocal(ip) ? null : u;
    }

    /// <summary>A key that can be sent in the header's quotes as it is. Jellyfin's own are 32 hex digits.</summary>
    internal static bool UsableKey(string? key) => key is { Length: > 0 and <= MaxKey } && key.All(char.IsAsciiLetterOrDigit);

    internal static string? CleanId(string? id) => Guid.TryParse(id, out var g) ? g.ToString("N") : null;

    /// <summary>
    /// What is wrong with a typed address or key, for the save to refuse; null when both are usable or empty. One that is
    /// stored already (a hand edit) is refused only when Jellyfin is turned on, so it does not block saving other settings.
    /// </summary>
    internal static string? Invalid(JellyfinConfig? c, JellyfinConfig stored)
    {
        if (c is null) return null;
        var turnedOn = c.Enabled && !stored.Enabled;
        if (Trimmed(c.Url) is { } url && (turnedOn || url != Trimmed(stored.Url)) && ParseServer(url) is null)
            return "The Jellyfin address must start with https://, or with http:// for a server on your local network";
        if (Trimmed(c.ApiKey) is { } key && (turnedOn || key != Trimmed(stored.ApiKey)) && !UsableKey(key))
            return "The Jellyfin API key can only have letters and digits";
        return null;
    }

    /// <summary>Trims only: an address or key a hand edit got wrong stays to be corrected, and is never used (see <see cref="ParseServer"/>).</summary>
    internal static JellyfinConfig Normalized(JellyfinConfig? c)
    {
        c ??= new();
        c.Url = Trimmed(c.Url);
        c.ApiKey = Trimmed(c.ApiKey);
        c.UserId = CleanId(c.UserId);
        c.UserName = c.UserId is null ? null : JellyfinMonitor.Clean(c.UserName, MaxUserName);
        return c;
    }

    private static string? Trimmed(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>The settings page's copy: "apiKeySet" instead of the key.</summary>
    internal static void Redact(JsonObject config)
    {
        if (config["jellyfin"] is not JsonObject j) return;
        var set = j["apiKey"] is JsonValue v && v.TryGetValue<string>(out var key) && key.Length > 0;
        j.Remove("apiKey");
        j["apiKeySet"] = set;
    }

    /// <summary>
    /// A save without a key (the page never had it) keeps the stored one, but only for the address it was saved for, so it
    /// cannot be sent to another server; "" clears it.
    /// </summary>
    internal static bool KeepApiKey(AgentConfig? proposed, JellyfinConfig stored)
    {
        if (proposed?.Jellyfin is not { ApiKey: null } j || KeyFor(j, stored) is not { } key) return false;
        j.ApiKey = key;
        return true;
    }

    /// <summary>The key to use for what the settings page sent: the typed one, or the stored one for the same address.</summary>
    internal static string? KeyFor(JellyfinConfig sent, JellyfinConfig stored) =>
        sent.ApiKey is not null ? Trimmed(sent.ApiKey) : SettingsSecrets.SameAddress(sent.Url, stored.Url) ? stored.ApiKey : null;
}

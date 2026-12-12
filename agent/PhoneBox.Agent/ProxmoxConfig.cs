using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace PhoneBox.Agent;

/// <summary>One Proxmox VE server polled over its REST API using an API token.</summary>
public sealed class ProxmoxServer
{
    public string? Name { get; set; }
    public string? Host { get; set; }
    public string? TokenId { get; set; }
    public string? TokenSecret { get; set; }
    public bool AllowInsecureTls { get; set; } = true;
    public bool Enabled { get; set; } = true;
}

/// <summary>Proxmox VE servers (Settings -> Connections -> Proxmox VE). Off by default.</summary>
public sealed class ProxmoxConfig
{
    public const int MaxServers = 6;
    public const int DefaultPort = 8006;
    internal const int MaxName = 32;

    [JsonConverter(typeof(OptInBoolJsonConverter))]
    public bool Enabled { get; set; }
    public List<ProxmoxServer> Servers { get; set; } = [];

    [JsonIgnore] public bool Configured => Enabled && Servers.Any(s => s.Enabled && !string.IsNullOrWhiteSpace(s.Host));

    internal static ProxmoxConfig Normalized(ProxmoxConfig? c)
    {
        c ??= new();
        var list = new List<ProxmoxServer>();
        foreach (var s in c.Servers ?? [])
        {
            if (list.Count >= MaxServers) break;
            if (s is not null && NormalizeServer(s) is { } n) list.Add(n);
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in list)
        {
            var baseName = s.Name ?? "Proxmox";
            var name = baseName;
            if (!names.Add(name))
            {
                for (var i = 2; ; i++)
                {
                    var suffix = $" {i}";
                    name = baseName[..Math.Min(baseName.Length, MaxName - suffix.Length)].TrimEnd() + suffix;
                    if (names.Add(name)) break;
                }
            }
            s.Name = name;
        }

        c.Servers = list;
        return c;
    }

    internal static ProxmoxServer? NormalizeServer(ProxmoxServer s)
    {
        var rawHost = s.Host?.Trim();
        if (string.IsNullOrEmpty(rawHost)) return null;

        string normalizedHost;
        if (rawHost.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || rawHost.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            normalizedHost = rawHost.TrimEnd('/');
        }
        else
        {
            normalizedHost = rawHost.Contains(':')
                ? $"https://{rawHost.TrimEnd('/')}"
                : $"https://{rawHost.TrimEnd('/')}:{DefaultPort}";
        }

        if (!Uri.TryCreate(normalizedHost, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
            return null;

        var rawName = s.Name?.Trim();
        if (string.IsNullOrEmpty(rawName)) rawName = uri.Host;
        if (rawName.Length > MaxName) rawName = rawName[..MaxName].TrimEnd();

        return new ProxmoxServer
        {
            Name = rawName,
            Host = normalizedHost,
            TokenId = s.TokenId?.Trim(),
            TokenSecret = string.IsNullOrWhiteSpace(s.TokenSecret) ? null : s.TokenSecret.Trim(),
            AllowInsecureTls = s.AllowInsecureTls,
            Enabled = s.Enabled,
        };
    }

    internal static void Redact(JsonObject config)
    {
        if (config["proxmox"] is not JsonObject proxmox) return;
        if (proxmox["servers"] is not JsonArray arr) return;
        foreach (var node in arr)
        {
            if (node is not JsonObject srv) continue;
            var set = srv["tokenSecret"] is JsonValue v && v.TryGetValue<string>(out var sec) && sec.Length > 0;
            srv.Remove("tokenSecret");
            srv["tokenSecretSet"] = set;
        }
    }

    internal static bool KeepSecrets(AgentConfig? proposed, ProxmoxConfig stored)
    {
        if (proposed?.Proxmox?.Servers is not { Count: > 0 } next || stored.Servers.Count == 0) return false;
        var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in stored.Servers)
            if (!string.IsNullOrWhiteSpace(s.Name) && !string.IsNullOrWhiteSpace(s.TokenSecret))
                byName[s.Name] = s.TokenSecret;

        var kept = false;
        foreach (var s in next)
        {
            if (string.IsNullOrWhiteSpace(s.TokenSecret)
                && !string.IsNullOrWhiteSpace(s.Name)
                && byName.TryGetValue(s.Name, out var secret))
            {
                s.TokenSecret = secret;
                kept = true;
            }
        }
        return kept;
    }
}

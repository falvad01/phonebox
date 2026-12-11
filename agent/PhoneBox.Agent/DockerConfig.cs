namespace PhoneBox.Agent;

/// <summary>A remote Docker Engine host queried via <c>docker -H &lt;host&gt;</c> (TCP, TLS or SSH).</summary>
public sealed class DockerRemoteHost
{
    public string? Name { get; set; }
    public string? Host { get; set; }
    public bool Enabled { get; set; } = true;
    public string? TlsCa { get; set; }
    public string? TlsCert { get; set; }
    public string? TlsKey { get; set; }
}

/// <summary>Docker / Podman sources for the Docker widget (local plus optional remote hosts).</summary>
public sealed class DockerConfig
{
    public const int MaxRemotes = 8;
    internal const int MaxName = 32;

    public bool IncludeLocal { get; set; } = true;
    public List<DockerRemoteHost> Remotes { get; set; } = [];

    internal static DockerConfig Normalized(DockerConfig? c)
    {
        c ??= new();
        var list = new List<DockerRemoteHost>();
        foreach (var r in c.Remotes ?? [])
        {
            if (list.Count >= MaxRemotes) break;
            if (r is not null && NormalizeHost(r) is { } n) list.Add(n);
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in list)
        {
            var baseName = r.Name ?? "Remote";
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
            r.Name = name;
        }

        c.Remotes = list;
        return c;
    }

    internal static DockerRemoteHost? NormalizeHost(DockerRemoteHost r)
    {
        var rawHost = r.Host?.Trim();
        if (string.IsNullOrEmpty(rawHost)) return null;

        string normalizedHost;
        if (rawHost.StartsWith("tcp://", StringComparison.OrdinalIgnoreCase)
            || rawHost.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase)
            || rawHost.StartsWith("unix://", StringComparison.OrdinalIgnoreCase))
        {
            normalizedHost = rawHost;
        }
        else if (rawHost.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            normalizedHost = "tcp://" + rawHost["https://".Length..];
        }
        else if (rawHost.StartsWith("tls://", StringComparison.OrdinalIgnoreCase))
        {
            normalizedHost = "tcp://" + rawHost["tls://".Length..];
        }
        else if (rawHost.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            normalizedHost = "tcp://" + rawHost["http://".Length..];
        }
        else
        {
            normalizedHost = rawHost.Contains(':') ? $"tcp://{rawHost}" : $"tcp://{rawHost}:2375";
        }

        var rawName = r.Name?.Trim();
        if (string.IsNullOrEmpty(rawName))
        {
            rawName = Uri.TryCreate(normalizedHost, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host)
                ? uri.Host
                : normalizedHost;
        }
        if (rawName.Length > MaxName) rawName = rawName[..MaxName].TrimEnd();

        return new DockerRemoteHost
        {
            Name = rawName,
            Host = normalizedHost,
            Enabled = r.Enabled,
            TlsCa = NullIfBlank(r.TlsCa),
            TlsCert = NullIfBlank(r.TlsCert),
            TlsKey = NullIfBlank(r.TlsKey),
        };
    }

    private static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}

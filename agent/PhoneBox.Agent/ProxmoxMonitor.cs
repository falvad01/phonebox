using System.Net.Http.Headers;
using System.Text.Json;

namespace PhoneBox.Agent;

public sealed record ProxmoxNode(
    string Server,
    string Node,
    string Status,
    double? CpuPct,
    long? MemUsed,
    long? MemTotal,
    long? UptimeSec);

public sealed record ProxmoxGuest(
    string Id,
    string Server,
    string Node,
    string Type,
    int Vmid,
    string Name,
    string Status,
    double? CpuPct,
    long? MemUsed,
    long? MemTotal,
    long? UptimeSec);

public sealed record ProxmoxSnapshot(
    bool Available,
    string? Error,
    IReadOnlyList<ProxmoxNode> Nodes,
    IReadOnlyList<ProxmoxGuest> Guests,
    long Updated);

/// <summary>
/// Polls configured Proxmox VE servers over their REST API (<c>/api2/json</c>) every 5 seconds while a widget asks.
/// Optional start / shutdown / stop / reboot actions require a Proxmox widget with "Allow start / stop" enabled.
/// </summary>
public sealed class ProxmoxMonitor(ConfigStore config, ILogger<ProxmoxMonitor> log) : BackgroundService
{
    private static readonly HttpClient StrictClient = new() { Timeout = TimeSpan.FromSeconds(8) };
    private static readonly HttpClient InsecureClient = new(new HttpClientHandler
    {
        ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
    }) { Timeout = TimeSpan.FromSeconds(8) };

    private volatile ProxmoxSnapshot _snap = new(false, null, [], [], 0);
    private long _lastRequest;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public ProxmoxSnapshot Snapshot()
    {
        Interlocked.Exchange(ref _lastRequest, Environment.TickCount64);
        return _snap;
    }

    public async Task<ProxmoxSnapshot> SnapshotAsync(CancellationToken ct = default)
    {
        Interlocked.Exchange(ref _lastRequest, Environment.TickCount64);
        if (_snap.Updated == 0)
            await Task.WhenAny(RefreshColdCacheAsync(), Task.Delay(2500, ct));
        return _snap;
    }

    public bool ControlAllowed() =>
        config.Get().Widgets(enabledPagesOnly: true).Any(w => w.Type == "proxmox" && w.Bool("control") == true);

    private async Task RefreshColdCacheAsync()
    {
        if (!await _gate.WaitAsync(TimeSpan.FromSeconds(2))) return;
        try
        {
            if (_snap.Updated == 0)
                await RefreshCore(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _snap = _snap with { Error = ex.Message, Updated = Now() };
        }
        finally
        {
            _gate.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (Environment.TickCount64 - Interlocked.Read(ref _lastRequest) < 30_000)
            {
                try { await Refresh(ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    _snap = _snap with { Error = ex.Message, Updated = Now() };
                }
                await Task.Delay(5000, ct);
            }
            else
            {
                await Task.Delay(500, ct);
            }
        }
    }

    private async Task Refresh(CancellationToken ct)
    {
        if (!await _gate.WaitAsync(0, ct)) return;
        try { await RefreshCore(ct); }
        finally { _gate.Release(); }
    }

    private async Task RefreshCore(CancellationToken ct)
    {
        var pve = config.Get().Proxmox;
        if (!pve.Configured)
        {
            _snap = new(false, "Proxmox is not configured", [], [], Now());
            return;
        }

        var enabled = pve.Servers.Where(s => s.Enabled && !string.IsNullOrWhiteSpace(s.Host)).ToList();
        var results = await Task.WhenAll(enabled.Select(s => PollServerAsync(s, ct)));

        var nodes = new List<ProxmoxNode>();
        var guests = new List<ProxmoxGuest>();
        var errors = new List<string>();
        var anyOk = false;

        foreach (var (srv, srvNodes, srvGuests, err) in results)
        {
            if (err is null)
            {
                anyOk = true;
                nodes.AddRange(srvNodes);
                guests.AddRange(srvGuests);
            }
            else
            {
                errors.Add($"{srv.Name}: {err}");
            }
        }

        var sortedGuests = guests
            .OrderBy(g => g.Status == "running" ? 0 : 1)
            .ThenBy(g => g.Vmid)
            .ToList();

        _snap = new(
            anyOk,
            errors.Count > 0 ? string.Join(" · ", errors) : null,
            nodes,
            sortedGuests,
            Now());
    }

    private static async Task<(ProxmoxServer Server, List<ProxmoxNode> Nodes, List<ProxmoxGuest> Guests, string? Error)>
        PollServerAsync(ProxmoxServer server, CancellationToken ct)
    {
        var nodes = new List<ProxmoxNode>();
        var guests = new List<ProxmoxGuest>();
        try
        {
            using var nodesDoc = await GetJsonAsync(server, "/api2/json/nodes", ct);
            if (!nodesDoc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                return (server, nodes, guests, "invalid /nodes response");

            var onlineNodes = new List<string>();
            foreach (var n in data.EnumerateArray())
            {
                var nodeName = Str(n, "node") ?? "";
                if (string.IsNullOrEmpty(nodeName)) continue;
                var status = Str(n, "status") ?? "unknown";
                var cpu = Num(n, "cpu") is { } c ? Math.Round(c * 100.0, 1) : (double?)null;
                var mem = Long(n, "mem");
                var maxmem = Long(n, "maxmem");
                var uptime = Long(n, "uptime");
                nodes.Add(new ProxmoxNode(server.Name!, nodeName, status, cpu, mem, maxmem, uptime));
                if (status == "online") onlineNodes.Add(nodeName);
            }

            foreach (var nodeName in onlineNodes)
            {
                foreach (var kind in new[] { "qemu", "lxc" })
                {
                    try
                    {
                        using var doc = await GetJsonAsync(server, $"/api2/json/nodes/{Uri.EscapeDataString(nodeName)}/{kind}", ct);
                        if (!doc.RootElement.TryGetProperty("data", out var arr) || arr.ValueKind != JsonValueKind.Array)
                            continue;
                        foreach (var g in arr.EnumerateArray())
                        {
                            var vmid = Int(g, "vmid");
                            if (vmid <= 0) continue;
                            var name = Str(g, "name") ?? $"{kind}-{vmid}";
                            var status = Str(g, "status") ?? "unknown";
                            var cpu = Num(g, "cpu") is { } c ? Math.Round(c * 100.0, 1) : (double?)null;
                            var mem = Long(g, "mem");
                            var maxmem = Long(g, "maxmem");
                            var uptime = Long(g, "uptime");
                            var id = $"{server.Name}:{nodeName}:{kind}:{vmid}";
                            guests.Add(new ProxmoxGuest(id, server.Name!, nodeName, kind, vmid, name, status, cpu, mem, maxmem, uptime));
                        }
                    }
                    catch (Exception) when (!ct.IsCancellationRequested) { }
                }
            }
            return (server, nodes, guests, null);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return (server, nodes, guests, ex.Message);
        }
    }

    public async Task<string?> ActAsync(string id, string action)
    {
        if (!ControlAllowed()) return "starting and stopping VMs is turned off in the widget's settings";
        if (action is not ("start" or "shutdown" or "stop" or "reboot")) return "unknown action";

        var parts = id.Split(':');
        if (parts.Length != 4 || !int.TryParse(parts[3], out var vmid) || parts[2] is not ("qemu" or "lxc"))
            return "invalid Proxmox guest id";

        var (serverName, nodeName, kind) = (parts[0], parts[1], parts[2]);
        var server = config.Get().Proxmox.Servers.FirstOrDefault(s =>
            s.Enabled && string.Equals(s.Name, serverName, StringComparison.OrdinalIgnoreCase));
        if (server is null) return $"unknown Proxmox server: {serverName}";

        try
        {
            var path = $"/api2/json/nodes/{Uri.EscapeDataString(nodeName)}/{kind}/{vmid}/status/{action}";
            using var req = CreateRequest(HttpMethod.Post, server, path);
            using var res = await ClientFor(server).SendAsync(req);
            if (!res.IsSuccessStatusCode)
                return $"Proxmox HTTP {(int)res.StatusCode}";

            log.LogInformation("proxmox {Action} {Id}: ok", action, id);
            Interlocked.Exchange(ref _lastRequest, Environment.TickCount64);
            if (await _gate.WaitAsync(TimeSpan.FromSeconds(5)))
            {
                try { await RefreshCore(CancellationToken.None); }
                catch { }
                finally { _gate.Release(); }
            }
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    public async Task<(bool Ok, string Message)> TestAsync(ProxmoxServer raw, CancellationToken ct = default)
    {
        var server = ProxmoxConfig.NormalizeServer(raw);
        if (server is null) return (false, "Invalid host");

        if (string.IsNullOrWhiteSpace(server.TokenSecret))
        {
            var stored = config.Get().Proxmox.Servers.FirstOrDefault(s =>
                string.Equals(s.Name, server.Name, StringComparison.OrdinalIgnoreCase));
            if (stored is not null) server.TokenSecret = stored.TokenSecret;
        }

        if (string.IsNullOrWhiteSpace(server.TokenId) || string.IsNullOrWhiteSpace(server.TokenSecret))
            return (false, "Token ID and Token Secret are required");

        try
        {
            using var doc = await GetJsonAsync(server, "/api2/json/nodes", ct);
            var count = doc.RootElement.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Array
                ? d.GetArrayLength()
                : 0;
            return (true, $"OK ({count} node{(count == 1 ? "" : "s")})");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static HttpClient ClientFor(ProxmoxServer server) =>
        server.AllowInsecureTls ? InsecureClient : StrictClient;

    private static HttpRequestMessage CreateRequest(HttpMethod method, ProxmoxServer server, string path)
    {
        var req = new HttpRequestMessage(method, $"{server.Host!.TrimEnd('/')}{path}");
        if (!string.IsNullOrWhiteSpace(server.TokenId) && !string.IsNullOrWhiteSpace(server.TokenSecret))
            req.Headers.TryAddWithoutValidation("Authorization", $"PVEAPIToken={server.TokenId}={server.TokenSecret}");
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return req;
    }

    private static async Task<JsonDocument> GetJsonAsync(ProxmoxServer server, string path, CancellationToken ct)
    {
        using var req = CreateRequest(HttpMethod.Get, server, path);
        using var res = await ClientFor(server).SendAsync(req, ct);
        res.EnsureSuccessStatusCode();
        await using var stream = await res.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
    }

    private static string? Str(JsonElement j, string name) =>
        j.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double? Num(JsonElement j, string name) =>
        j.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) ? d : null;

    private static long? Long(JsonElement j, string name) =>
        j.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l) ? l : null;

    private static int Int(JsonElement j, string name) =>
        j.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : 0;

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}

using System.Net.Http.Headers;
using System.Text.Json;
namespace Ithaca.Executor;

public record ProxyHost(long Id, string[] Domains, string ForwardHost, int ForwardPort);

/// Creates and updates proxy hosts in Nginx Proxy Manager. Only ever touches hosts that point to a Ithaca container.
public class Npm(Config cfg)
{
    readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(20) };
    (string Value, DateTimeOffset Until)? token;

    public bool Enabled => cfg.NpmLogin.Length == 2 && cfg.BaseDomain.Length > 0;

    async Task<string> Token()
    {
        if (token is { } t && t.Until > DateTimeOffset.UtcNow.AddMinutes(5)) return t.Value;
        using var res = await Raw(HttpMethod.Post, "/api/tokens", new { identity = cfg.NpmLogin[0], secret = cfg.NpmLogin[1] }, null);
        if (!res.IsSuccessStatusCode) throw new UserError("Nginx Proxy Manager rejected the login in secrets/npm_login.", 502);
        var j = await res.Content.ReadFromJsonAsync<JsonElement>();
        if (!j.TryGetProperty("token", out var v) || !j.TryGetProperty("expires", out var e)) throw new UserError("The Nginx Proxy Manager user for Ithaca must not have two-factor login.", 502);
        token = (v.GetString()!, e.GetDateTimeOffset()); return token.Value.Value;
    }

    async Task<HttpResponseMessage> Raw(HttpMethod m, string path, object? body, string? bearer)
    {
        using var req = new HttpRequestMessage(m, cfg.NpmUrl + path);
        if (bearer is not null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (body is not null) { req.Content = JsonContent.Create(body); await req.Content.LoadIntoBufferAsync(); }
        try { return await http.SendAsync(req); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { throw new UserError("Nginx Proxy Manager did not answer.", 502); }
    }

    async Task<JsonElement> Call(HttpMethod m, string path, object? body = null)
    {
        using var res = await Raw(m, path, body, await Token());
        if (res.IsSuccessStatusCode) return await res.Content.ReadFromJsonAsync<JsonElement>();
        if (res.StatusCode == System.Net.HttpStatusCode.Unauthorized) token = null;
        string? msg = null;
        try { msg = (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetProperty("message").GetString(); } catch { }
        if (msg?.Contains("already in use") == true) throw new UserError($"Public address: {msg}.", 409);
        throw new UserError($"Nginx Proxy Manager refused the request ({(int)res.StatusCode}{(msg is null ? "" : ": " + (msg.Length > 200 ? msg[..200] : msg))}).", 502);
    }

    static ProxyHost Parse(JsonElement h) => new(h.GetProperty("id").GetInt64(), h.GetProperty("domain_names").EnumerateArray().Select(d => d.GetString()!.ToLowerInvariant()).ToArray(),
        h.GetProperty("forward_host").GetString() ?? "", h.GetProperty("forward_port").GetInt32());
    async Task<List<ProxyHost>> Hosts() => (await Call(HttpMethod.Get, "/api/nginx/proxy-hosts")).EnumerateArray().Select(Parse).ToList();

    static void Check(List<ProxyHost> hosts, AppEntry app, string domain)
    {
        if (hosts.FirstOrDefault(h => h.Domains.Contains(domain) && h.ForwardHost != app.Slug) is { } h)
            throw new UserError($"Public address: {domain} is already used in Nginx Proxy Manager by {h.ForwardHost}:{h.ForwardPort}.", 409);
    }
    public async Task EnsureFree(AppEntry app, string domain) => Check(await Hosts(), app, domain);

    public async Task<long> Publish(AppEntry app, string domain)
    {
        var hosts = await Hosts(); Check(hosts, app, domain);
        var port = app.RunningPort ?? app.Port;
        // Reuses a host made by hand for the same container, keeping its other settings.
        var mine = hosts.FirstOrDefault(h => h.Id == app.ProxyHostId && h.ForwardHost == app.Slug) ?? hosts.FirstOrDefault(h => h.ForwardHost == app.Slug && h.Domains.Contains(domain));
        if (mine is null)
            return Parse(await Call(HttpMethod.Post, "/api/nginx/proxy-hosts", new
            {
                domain_names = new[] { domain }, forward_scheme = "http", forward_host = app.Slug, forward_port = port,
                block_exploits = true, allow_websocket_upgrade = true
            })).Id;
        var domains = mine.Domains.Where(d => d != app.PublicDomain).Append(domain).Distinct().ToArray();
        if (mine.ForwardPort != port || !domains.ToHashSet().SetEquals(mine.Domains))
            await Call(HttpMethod.Put, $"/api/nginx/proxy-hosts/{mine.Id}", new { domain_names = domains, forward_scheme = "http", forward_host = app.Slug, forward_port = port });
        return mine.Id;
    }

    public async Task Unpublish(AppEntry app)
    {
        if (!Enabled || app.ProxyHostId is null) return;
        if ((await Hosts()).Any(h => h.Id == app.ProxyHostId && h.ForwardHost == app.Slug)) await Call(HttpMethod.Delete, $"/api/nginx/proxy-hosts/{app.ProxyHostId}");
    }
}

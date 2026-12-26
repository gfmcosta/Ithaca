using System.Collections.Concurrent;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
namespace Ithaca.Executor;

public record RepoInfo(long Id, string FullName, bool Private, string DefaultBranch, DateTimeOffset? PushedAt);
public record Head(string Sha, string Message, string Author);

/// Read-only access with one-hour GitHub App tokens, limited to the accounts in GITHUB_OWNERS.
public class GitHub(Config cfg)
{
    readonly HttpClient http = new() { Timeout = TimeSpan.FromMinutes(5) };
    readonly ConcurrentDictionary<long, (string Token, DateTimeOffset Until)> tokens = new();
    (Dictionary<string, Install> Map, DateTimeOffset At)? installs;
    record Install(long Id, bool CanWrite);
    readonly SemaphoreSlim installGate = new(1);

    string Jwt()
    {
        static string B(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var body = B("""{"alg":"RS256","typ":"JWT"}"""u8.ToArray()) + "." +
                   B(JsonSerializer.SerializeToUtf8Bytes(new { iat = now - 60, exp = now + 540, iss = cfg.ClientId }));
        using var rsa = RSA.Create(); rsa.ImportFromPem(cfg.PrivateKey);
        return body + "." + B(rsa.SignData(Encoding.ASCII.GetBytes(body), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
    }

    async Task<HttpResponseMessage> Send(HttpMethod m, string path, string token, object? body = null)
    {
        var req = new HttpRequestMessage(m, cfg.GitHubApi + path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.UserAgent.ParseAdd("ithaca"); req.Headers.Accept.ParseAdd("application/vnd.github+json");
        req.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        if (body is not null) { req.Content = JsonContent.Create(body); await req.Content.LoadIntoBufferAsync(); }
        var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        if (res.IsSuccessStatusCode) return res;
        var code = res.StatusCode; res.Dispose();
        throw new UserError(code switch
        {
            HttpStatusCode.NotFound => "GitHub cannot find the repository or branch, or the app has no access to it.",
            HttpStatusCode.Unauthorized => "GitHub rejected the app key. Check the Client ID and the private key.",
            HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests => "GitHub refused the request (permissions or rate limit).",
            _ => $"GitHub answered with error {(int)code}."
        }, 502);
    }
    async Task<JsonElement> Get(string path, string token)
    { using var r = await Send(HttpMethod.Get, path, token); return await r.Content.ReadFromJsonAsync<JsonElement>(); }

    async Task<Dictionary<string, Install>> Installations(bool fresh = false)
    {
        await installGate.WaitAsync();
        try
        {
            if (!fresh && installs is { } c && c.At > DateTimeOffset.UtcNow.AddMinutes(-10)) return c.Map;
            var map = new Dictionary<string, Install>(StringComparer.OrdinalIgnoreCase); var jwt = Jwt();
            for (var page = 1; page <= 10; page++)
            {
                var list = await Get($"/app/installations?per_page=100&page={page}", jwt);
                foreach (var i in list.EnumerateArray())
                {
                    var login = i.GetProperty("account").GetProperty("login").GetString()!;
                    // Anyone can install a public GitHub App on their own account: only the ones on our list count.
                    if (cfg.Owners.Contains(login) && i.GetProperty("suspended_at").ValueKind == JsonValueKind.Null) map[login] = new(i.GetProperty("id").GetInt64(), i.TryGetProperty("permissions", out var pm) && Granted(pm, "contents") && Granted(pm, "pull_requests"));
                }
                if (list.GetArrayLength() < 100) break;
            }
            installs = (map, DateTimeOffset.UtcNow); return map;
        }
        finally { installGate.Release(); }
    }

    static bool Granted(JsonElement p, string what) => p.TryGetProperty(what, out var v) && v.GetString() == "write";

    async Task<string> Token(long installation)
    {
        if (tokens.TryGetValue(installation, out var t) && t.Until > DateTimeOffset.UtcNow.AddMinutes(5)) return t.Token;
        using var r = await Send(HttpMethod.Post, $"/app/installations/{installation}/access_tokens", Jwt(), new { permissions = new { contents = "read", metadata = "read" } });
        var j = await r.Content.ReadFromJsonAsync<JsonElement>();
        var token = j.GetProperty("token").GetString()!;
        tokens[installation] = (token, j.GetProperty("expires_at").GetDateTimeOffset());
        return token;
    }

    public async Task<List<RepoInfo>> Repos()
    {
        var all = new List<RepoInfo>();
        foreach (var (owner, inst) in await Installations(true))
        {
            var token = await Token(inst.Id);
            for (var page = 1; page <= 20; page++)
            {
                var repos = (await Get($"/installation/repositories?per_page=100&page={page}", token)).GetProperty("repositories");
                foreach (var r in repos.EnumerateArray())
                {
                    var name = r.GetProperty("full_name").GetString()!;
                    if (r.GetProperty("archived").GetBoolean() || !Rules.IsRepo(name) || !name.StartsWith(owner + "/", StringComparison.OrdinalIgnoreCase)) continue;
                    all.Add(new(r.GetProperty("id").GetInt64(), name, r.GetProperty("private").GetBoolean(), r.GetProperty("default_branch").GetString()!,
                        r.GetProperty("pushed_at").ValueKind == JsonValueKind.String ? r.GetProperty("pushed_at").GetDateTimeOffset() : null));
                }
                if (repos.GetArrayLength() < 100) break;
            }
        }
        return all.OrderByDescending(r => r.PushedAt).ToList();
    }

    /// Token for the repo owner, after checking that the owner is allowed and the name still belongs to the same repository.
    async Task<string> TokenFor(AppEntry app)
    {
        var owner = app.FullName.Split('/')[0];
        if (!Rules.IsRepo(app.FullName) || !cfg.Owners.Contains(owner)) throw new UserError($"{owner} is not on the list of allowed accounts.", 403);
        if (!(await Installations()).TryGetValue(owner, out var inst)) throw new UserError($"The GitHub App is not installed on {owner}.");
        var token = await Token(inst.Id);
        var repo = await Get($"/repos/{app.FullName}", token);
        if (repo.GetProperty("id").GetInt64() != app.Id) throw new UserError("This name now belongs to a different repository. Remove the app and add it again.", 409);
        return token;
    }

    public async Task<Head> Latest(AppEntry app)
    {
        var c = (await Get($"/repos/{app.FullName}/branches/{Uri.EscapeDataString(app.Branch)}", await TokenFor(app))).GetProperty("commit");
        var sha = c.GetProperty("sha").GetString()!; var commit = c.GetProperty("commit");
        if (!Rules.IsSha(sha)) throw new UserError("Unexpected SHA.");
        return new(sha, Cut(commit.GetProperty("message").GetString() ?? "", 2000), Cut(commit.GetProperty("author").GetProperty("name").GetString() ?? "", 100));
    }

    /// Accounts where the owner chose to give the GitHub App write access, only needed for one-click pull requests.
    public async Task<bool> CanOpenPullRequest(AppEntry app) => (await Installations()).TryGetValue(app.FullName.Split('/')[0], out var i) && i.CanWrite;

    /// Uses a separate token that can write to this one repository, and never touches the base branch directly.
    public async Task<string> OpenPullRequest(AppEntry app, string text)
    {
        await TokenFor(app); var inst = (await Installations())[app.FullName.Split('/')[0]];
        if (!inst.CanWrite) throw new UserError("The GitHub App has no permission to open pull requests on this account.", 403);
        string token;
        using (var r = await Send(HttpMethod.Post, $"/app/installations/{inst.Id}/access_tokens", Jwt(), new { repository_ids = new[] { app.Id }, permissions = new { contents = "write", pull_requests = "write" } }))
            token = (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
        var repo = $"/repos/{app.FullName}"; var head = await Latest(app);
        var branch = "ithaca/dockerfile-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(3));
        string? old = null;
        if ((await Files(app, head.Sha)).Tree.Contains(app.Dockerfile)) old = (await Get($"{repo}/contents/{app.Dockerfile}?ref={head.Sha}", token)).GetProperty("sha").GetString();
        (await Send(HttpMethod.Post, $"{repo}/git/refs", token, new { @ref = "refs/heads/" + branch, sha = head.Sha })).Dispose();
        var verb = old is null ? "Add" : "Update";
        var file = new Dictionary<string, object> { ["message"] = $"{verb} Dockerfile", ["content"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(text)), ["branch"] = branch };
        if (old is not null) file["sha"] = old;
        (await Send(HttpMethod.Put, $"{repo}/contents/{app.Dockerfile}", token, file)).Dispose();
        using var pr = await Send(HttpMethod.Post, $"{repo}/pulls", token, new { title = $"{verb} Dockerfile", head = branch, @base = app.Branch, body = "Dockerfile used to deploy this project, prepared with Ithaca." });
        return (await pr.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("html_url").GetString()!;
    }

    /// File names at a commit, and a reader for single files.
    public async Task<(IReadOnlyList<string> Tree, Func<string, Task<string?>> Read)> Files(AppEntry app, string sha)
    {
        var token = await TokenFor(app);
        var j = await Get($"/repos/{app.FullName}/git/trees/{sha}?recursive=1", token);
        var tree = j.GetProperty("tree").EnumerateArray().Where(e => e.GetProperty("type").GetString() == "blob" && e.GetProperty("mode").GetString() != "120000").Select(e => e.GetProperty("path").GetString()!).ToList();
        var known = tree.ToHashSet(); var cache = new Dictionary<string, string?>();
        return (tree, async path =>
        {
            if (!known.Contains(path)) return null;
            if (cache.TryGetValue(path, out var hit)) return hit;
            var c = await Get($"/repos/{app.FullName}/contents/{string.Join('/', path.Split('/').Select(Uri.EscapeDataString))}?ref={sha}", token);
            var text = c.TryGetProperty("content", out var b) && b.GetString() is { Length: < 700_000 } s ? Encoding.UTF8.GetString(Convert.FromBase64String(s.Replace("\n", ""))) : null;
            return cache[path] = text;
        });
    }

    public async Task<(int Commits, List<ChangedFile> Files)> Compare(AppEntry app, string from, string to)
    {
        var j = await Get($"/repos/{app.FullName}/compare/{from}...{to}", await TokenFor(app));
        return (j.GetProperty("total_commits").GetInt32(), j.GetProperty("files").EnumerateArray().Select(f => new ChangedFile(Cut(f.GetProperty("filename").GetString()!, 300),
            f.GetProperty("status").GetString()!, f.GetProperty("additions").GetInt32(), f.GetProperty("deletions").GetInt32())).ToList());
    }

    /// Makes sure the commit really is on the branch. GitHub also serves commits made in forks from the same address.
    public async Task EnsureOnBranch(AppEntry app, string sha)
    {
        var j = await Get($"/repos/{app.FullName}/compare/{sha}...{Uri.EscapeDataString(app.Branch)}?per_page=1", await TokenFor(app));
        if (j.GetProperty("status").GetString() is not ("identical" or "ahead"))
            throw new UserError("This commit is no longer on the branch. The history was rewritten, or the commit comes from a fork.", 409);
    }

    /// Downloads and extracts the code. Symbolic links are skipped, so a build can never point outside its folder.
    public async Task<int> Download(AppEntry app, string sha, string target, CancellationToken ct)
    {
        const long maxBytes = 500L << 20; const int maxEntries = 50_000;
        using var res = await Send(HttpMethod.Get, $"/repos/{app.FullName}/tarball/{sha}", await TokenFor(app));
        await using var gz = new GZipStream(await res.Content.ReadAsStreamAsync(ct), CompressionMode.Decompress);
        await using var tar = new TarReader(gz);
        var root = Path.GetFullPath(target) + "/"; Directory.CreateDirectory(root);
        long bytes = 0; int count = 0, skipped = 0;
        while (await tar.GetNextEntryAsync(cancellationToken: ct) is { } e)
        {
            if (++count > maxEntries) throw new UserError("The repository has too many files.");
            var cut = e.Name.IndexOf('/'); if (cut < 0 || cut == e.Name.Length - 1) continue;
            var path = Path.GetFullPath(Path.Combine(root, e.Name[(cut + 1)..]));
            if (!path.StartsWith(root, StringComparison.Ordinal)) throw new UserError("The archive contains invalid paths.");
            if (e.EntryType == TarEntryType.Directory) Directory.CreateDirectory(path);
            else if (e.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile)
            {
                if ((bytes += e.Length) > maxBytes) throw new UserError("The repository is larger than 500 MB.");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await using (var f = new FileStream(path, FileMode.Create)) if (e.DataStream is not null) await e.DataStream.CopyToAsync(f, ct);
                File.SetUnixFileMode(path, (e.Mode & UnixFileMode.UserExecute) != 0 ? (UnixFileMode)0b111_101_101 : (UnixFileMode)0b110_100_100);
            }
            else if (e.EntryType is TarEntryType.SymbolicLink or TarEntryType.HardLink) skipped++;
        }
        return skipped;
    }

    static string Cut(string s, int n) => s.Length > n ? s[..n] : s;
}

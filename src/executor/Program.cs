using Ithaca.Executor;
using Microsoft.AspNetCore.Diagnostics;

var cfg = new Config();
var builder = WebApplication.CreateSlimBuilder(args);
builder.Logging.AddFilter("Microsoft", LogLevel.Warning);
builder.Services.AddSingleton(cfg).AddSingleton<Store>().AddSingleton<Totp>().AddSingleton<GitHub>().AddSingleton<Docker>().AddSingleton<Npm>().AddSingleton<Metrics>().AddSingleton<Engine>();
builder.Services.AddHostedService(s => s.GetRequiredService<Engine>());
builder.Services.ConfigureHttpJsonOptions(o => { foreach (var c in Store.Json.Converters) o.SerializerOptions.Converters.Add(c); });
// No network port: only a Unix socket, shared with the panel.
File.Delete(cfg.Socket);
builder.WebHost.ConfigureKestrel(k => { k.ListenUnixSocket(cfg.Socket); k.Limits.MaxRequestBodySize = 256 * 1024; });

var app = builder.Build();
app.UseExceptionHandler(new ExceptionHandlerOptions { SuppressDiagnosticsCallback = c => c.Exception is UserError, ExceptionHandler = async ctx =>
{
    var ex = ctx.Features.Get<IExceptionHandlerFeature>()?.Error;
    ctx.Response.StatusCode = ex switch { UserError u => u.Status, BadHttpRequestException b => b.StatusCode, _ => 500 };
    await ctx.Response.WriteAsJsonAsync(new { error = ex is UserError ? ex.Message : "Invalid request or internal error." });
} });

var store = app.Services.GetRequiredService<Store>(); var totp = app.Services.GetRequiredService<Totp>(); var gh = app.Services.GetRequiredService<GitHub>();
var docker = app.Services.GetRequiredService<Docker>(); var engine = app.Services.GetRequiredService<Engine>(); var npm = app.Services.GetRequiredService<Npm>(); var metrics = app.Services.GetRequiredService<Metrics>();

string Who(HttpContext c) => c.Request.Headers["X-Ithaca-User"].ToString() is { Length: > 0 and < 100 } u ? u : "?";
AppEntry App(long id) => store.Read(db => db.Apps.FirstOrDefault(a => a.Id == id)) ?? throw new UserError("App not found.", 404);
void Code(HttpContext c, string? code, string action, string target)
{ try { totp.Verify(code); } catch (UserError) { store.Audit(Who(c), action + " (code rejected)", target, false); throw; } }

string Suggest(Database db, string fullName, long id) => Rules.SuggestSubdomain(fullName, id, s => db.Apps.Any(a => a.Id != id && a.Subdomain == s));

app.MapGet("/state", () => store.Read(db => new
{
    apps = db.Apps.OrderBy(a => a.FullName).Select(a => new { a.Id, a.FullName, a.Slug, a.Branch, a.Dockerfile, a.Context, a.Port, a.MemoryMb, a.DataPath, a.Subdomain, a.PublicDomain, a.RunningPort, savedDockerfile = a.SavedDockerfile is not null, suggestedSubdomain = a.Subdomain ?? Suggest(db, a.FullName, a.Id), env = a.Env.Keys.Order().ToList(), a.CurrentSha, a.CheckError, a.CheckedAt, a.State, lastEvent = store.Events(db, a).FirstOrDefault(e => !e.Action.EndsWith("(code rejected)") && e.Action != "deploy approved") }).ToList(),
    deployments = db.Deployments.Take(100).ToList(),
    maxMemoryMb = cfg.MaxAppMemoryMb,
    vmMemoryMb = Metrics.MemTotalMb,
    baseDomain = npm.Enabled ? cfg.BaseDomain : null
}));
app.MapGet("/repos", async () => { var added = store.Read(db => db.Apps.Select(a => a.Id).ToHashSet()); return (await gh.Repos()).Select(r => new { r.Id, r.FullName, r.Private, r.DefaultBranch, r.PushedAt, added = added.Contains(r.Id) }); });
app.MapGet("/audit", () => store.AuditTail(300));
app.MapGet("/metrics", () => metrics.Read());
app.MapGet("/apps/{id:long}/events", (long id) => { App(id); return store.Read(db => store.Events(db, db.Apps.First(a => a.Id == id)).Take(100).ToList()); });

app.MapPost("/apps", async (AddBody b, HttpContext c) =>
{
    if (b.RepoIds is not { Length: > 0 and <= 50 }) throw new UserError("Choose between 1 and 50 repositories.");
    // Details always come from GitHub, never from the panel.
    var repos = (await gh.Repos()).Where(r => b.RepoIds.Contains(r.Id)).ToList();
    var added = store.Write(db =>
    {
        var l = new List<AppEntry>();
        foreach (var r in repos.Where(r => db.Apps.All(a => a.Id != r.Id)))
        {
            var slug = Rules.Slug(r.FullName); if (db.Apps.Any(a => a.Slug == slug)) slug += "-" + r.Id;
            var a = new AppEntry { Id = r.Id, FullName = r.FullName, Slug = slug, Branch = r.DefaultBranch, AddedAt = DateTimeOffset.UtcNow, MemoryMb = Math.Min(128, cfg.MaxAppMemoryMb) };
            Rules.Branch(a.Branch); if (npm.Enabled) a.Subdomain = Suggest(db, r.FullName, r.Id); db.Apps.Add(a); l.Add(a);
        }
        return l;
    });
    foreach (var a in added) store.Audit(Who(c), "repository added", a.FullName);
    _ = Task.Run(async () => { foreach (var a in added) await engine.Check(a.Id); });
    return new { added = added.Count };
});

app.MapPut("/apps/{id:long}", async (long id, SettingsBody b, HttpContext c) =>
{
    App(id); Rules.Branch(b.Branch); Rules.RelPath(b.Dockerfile, "Dockerfile"); Rules.RelPath(b.Context, "Project folder");
    if (b.Port is < 1 or > 65535) throw new UserError("Port: must be between 1 and 65535.");
    if (b.Port == 81) throw new UserError("Port 81 is reserved for the Nginx Proxy Manager panel.");
    if (b.MemoryMb < 64 || b.MemoryMb > cfg.MaxAppMemoryMb) throw new UserError($"Memory: must be between 64 and {cfg.MaxAppMemoryMb} MB.");
    var data = string.IsNullOrWhiteSpace(b.DataPath) ? null : b.DataPath.Trim(); if (data is not null) Rules.Data(data);
    var set = b.SetEnv ?? []; foreach (var (k, v) in set) { Rules.EnvName(k); Rules.EnvValue(v); }
    var sub = b.Subdomain?.Trim().ToLowerInvariant() ?? App(id).Subdomain;
    if (!string.IsNullOrEmpty(sub))
    {
        Rules.Subdomain(sub);
        // Counts every app, whether it is running, queued or still waiting for approval.
        void Unique(Database db) { if (db.Apps.FirstOrDefault(x => x.Id != id && x.Subdomain == sub) is { } other) throw new UserError($"Public address: already used by {other.FullName}.", 409); }
        store.Read(db => { Unique(db); return 0; });
        // Another proxy host may already use it. If NPM is down, the same check runs again when publishing.
        if (npm.Enabled) try { await npm.EnsureFree(App(id), $"{sub}.{cfg.BaseDomain}"); } catch (UserError e) when (e.Status != 409) { }
    }
    // Variables can change what an approved app runs, so a stolen session alone must not be able to set them.
    if (set.Count > 0) Code(c, b.Code, "set variables", App(id).FullName);
    var branchChanged = store.Write(db =>
    {
        var a = db.Apps.First(a => a.Id == id); var ch = a.Branch != b.Branch;
        a.Branch = b.Branch; a.Dockerfile = b.Dockerfile; a.Context = b.Context; a.Port = b.Port; a.MemoryMb = b.MemoryMb; a.DataPath = data;
        if (!string.IsNullOrEmpty(sub) && db.Apps.FirstOrDefault(x => x.Id != id && x.Subdomain == sub) is { } other) throw new UserError($"Public address: already used by {other.FullName}.", 409);
        a.Subdomain = sub;
        foreach (var k in b.RemoveEnv ?? []) a.Env.Remove(k);
        foreach (var (k, v) in set) a.Env[k] = store.Encrypt(id, k, v);
        if (a.Env.Count > 100) throw new UserError("Too many variables.");
        if (ch) { a.LastSeenSha = null; foreach (var d in db.Deployments.Where(d => d.AppId == id && d.Status == DeployStatus.Pending)) { d.Status = DeployStatus.Superseded; d.FinishedAt = DateTimeOffset.UtcNow; } }
        return ch;
    });
    store.Audit(Who(c), "settings changed", App(id).FullName);
    if (branchChanged) await engine.Check(id);
    return Results.NoContent();
});

app.MapPost("/apps/{id:long}/check", async (long id) => { App(id); await engine.Check(id); return Results.NoContent(); });
// Dockerfile kept in Ithaca. GitHub access stays read-only, so it is never written to the repository.
app.MapGet("/apps/{id:long}/dockerfile", async (long id) => new { text = App(id).SavedDockerfile, oneClick = await gh.CanOpenPullRequest(App(id)) });
app.MapPost("/apps/{id:long}/dockerfile/draft", async (long id, DraftBody b) =>
{
    var a = App(id); var (tree, read) = await gh.Files(a, (await gh.Latest(a)).Sha);
    var d = await new Templates(tree, read, a.Port).Write(b.Project);
    return new { d.Candidates, d.Chosen, d.Dockerfile, d.DataPath, d.MemoryMb, d.Notes, inRepository = tree.Contains(a.Dockerfile) };
});
app.MapPost("/apps/{id:long}/dockerfile", async (long id, DockerfileBody b, HttpContext c) =>
{
    var a = App(id); var text = b.Text?.ReplaceLineEndings("\n").Trim();
    if (string.IsNullOrEmpty(text) || text.Length > 32_000 || text.Contains('\0')) throw new UserError("The Dockerfile must have between 1 and 32000 characters.");
    if (!text.Split('\n').Any(l => l.TrimStart().StartsWith("FROM ", StringComparison.OrdinalIgnoreCase))) throw new UserError("A Dockerfile needs at least one FROM line.");
    if (b.DataPath is not null) Rules.Data(b.DataPath);
    Code(c, b.Code, "save Dockerfile", a.FullName);
    Guid? queued = null;
    store.Write(db =>
    {
        var x = db.Apps.First(x => x.Id == id); x.SavedDockerfile = text + "\n";
        if (b.DataPath is not null) x.DataPath ??= b.DataPath;
        if (b.MemoryMb is { } m) x.MemoryMb = Math.Clamp(Math.Max(m, x.MemoryMb), 64, cfg.MaxAppMemoryMb);
        // The same code also approves the newest commit, the one named in the dialog.
        if (!b.Deploy || db.Deployments.FirstOrDefault(d => d.AppId == id) is not { } last || last.Sha != b.Sha || last.Branch != x.Branch) { if (b.Deploy) throw new UserError("There is a newer commit. Reload the page.", 409); return; }
        if (last.Status is DeployStatus.Queued or DeployStatus.Building or DeployStatus.Starting) throw new UserError("A deploy of this app is already running.", 409);
        if (last.Status != DeployStatus.Pending) db.Deployments.Insert(0, last = new() { Id = Guid.NewGuid(), AppId = id, FullName = x.FullName, Branch = last.Branch, Sha = last.Sha, BaseSha = x.CurrentSha, Message = last.Message, Author = last.Author, CreatedAt = DateTimeOffset.UtcNow });
        last.Status = DeployStatus.Queued; last.DecidedAt = DateTimeOffset.UtcNow; last.DecidedBy = Who(c); queued = last.Id;
    });
    store.Audit(Who(c), "Dockerfile saved", a.FullName);
    if (queued is { } q) { store.Audit(Who(c), "deploy approved", $"{a.FullName}@{b.Sha![..12]}"); engine.Enqueue(q); }
    string? url = null, warning = null;
    if (b.PullRequest)
        try { url = await gh.OpenPullRequest(App(id), text + "\n"); store.Audit(Who(c), "pull request opened", url); }
        catch (Exception e) { warning = "The Dockerfile was saved, but the pull request was not opened. " + (e is UserError ? e.Message : "GitHub did not answer."); }
    return Results.Ok(new { url, warning });
});
app.MapPost("/apps/{id:long}/dockerfile/pull-request", async (long id, CodeBody b, HttpContext c) =>
{
    var a = App(id); if (a.SavedDockerfile is null) throw new UserError("Save a Dockerfile first.");
    Code(c, b.Code, "open pull request", a.FullName);
    var url = await gh.OpenPullRequest(a, a.SavedDockerfile); store.Audit(Who(c), "pull request opened", url); return new { url };
});
app.MapPost("/apps/{id:long}/dockerfile/forget", (long id, HttpContext c) => { var a = App(id); store.Write(db => db.Apps.First(x => x.Id == id).SavedDockerfile = null); store.Audit(Who(c), "saved Dockerfile removed", a.FullName); return Results.NoContent(); });

app.MapGet("/apps/{id:long}/logs", async (long id) => new { text = await docker.Logs(App(id), 300) });
app.MapPost("/apps/{id:long}/stop", async (long id, HttpContext c) => { var a = App(id); await engine.WithDocker(async () => { await docker.Stop(a); return 0; }); store.Audit(Who(c), "app stopped", a.FullName); return Results.NoContent(); });

app.MapPost("/apps/{id:long}/start", async (long id, CodeBody b, HttpContext c) =>
{
    var a = App(id); Code(c, b.Code, "start app", a.FullName);
    await engine.WithDocker(async () => { await docker.Start(a); return 0; }); store.Audit(Who(c), "app started", a.FullName); return Results.NoContent();
});
app.MapPost("/apps/{id:long}/remove", async (long id, RemoveBody b, HttpContext c) =>
{
    var a = App(id); Code(c, b.Code, "remove app", a.FullName);
    await engine.WithDocker(async () =>
    {
        // Best effort: a leftover proxy host would only answer with an error page.
        try { await npm.Unpublish(a); } catch (Exception e) { store.Audit(Who(c), "proxy host not removed: " + (e is UserError ? e.Message : "no answer"), a.FullName, false); }
        await docker.Remove(a, b.DeleteData);
        store.Write(db => { db.Apps.RemoveAll(x => x.Id == id); foreach (var d in db.Deployments.Where(d => d.AppId == id && d.Status is (DeployStatus.Pending or DeployStatus.Queued))) { d.Status = DeployStatus.Superseded; d.FinishedAt = DateTimeOffset.UtcNow; } });
        return 0;
    });
    store.Audit(Who(c), b.DeleteData ? "app and data removed" : "app removed", a.FullName); return Results.NoContent();
});

// Puts the app on the internet (or moves it to a new address) without rebuilding it.
app.MapPost("/apps/{id:long}/publish", async (long id, CodeBody b, HttpContext c) =>
{
    var a = App(id);
    if (!npm.Enabled) throw new UserError("Automatic publishing is off. Run install.sh again to set it up.");
    if (string.IsNullOrEmpty(a.Subdomain)) throw new UserError("Set a public address in Settings first.");
    if (a.State != "running") throw new UserError("The app is not running.", 409);
    Code(c, b.Code, "publish address", a.FullName);
    var url = await engine.WithDocker(async () => { await docker.ConnectProxy(a); return await engine.SyncAddress(id); });
    store.Audit(Who(c), "address published", $"{a.FullName} at {url}"); return Results.NoContent();
});
app.MapPost("/apps/{id:long}/unpublish", async (long id, HttpContext c) =>
{
    var a = App(id); store.Write(db => db.Apps.First(x => x.Id == id).Subdomain = "");
    await engine.WithDocker(() => engine.SyncAddress(id)); store.Audit(Who(c), "address removed", a.FullName); return Results.NoContent();
});

// Approve: the panel must name the exact commit the user saw, and the code is checked here.
app.MapPost("/deployments/approve", (ApproveBody b, HttpContext c) =>
{
    if (b.Items is not { Length: > 0 and <= 50 }) throw new UserError("Choose at least one request.");
    void Validate(Database db)
    {
        foreach (var i in b.Items)
        {
            var d = db.Deployments.FirstOrDefault(d => d.Id == i.Id) ?? throw new UserError("Request not found.", 404);
            if (d.Status != DeployStatus.Pending) throw new UserError($"The request for {d.FullName} is no longer waiting. Reload the page.", 409);
            if (d.Sha != i.Sha) throw new UserError("This is not the commit that was shown. Reload the page.", 409);
        }
    }
    store.Read(db => { Validate(db); return 0; });
    var target = string.Join(", ", b.Items.Select(i => store.Read(db => db.Deployments.First(d => d.Id == i.Id).FullName) + "@" + i.Sha[..12]));
    Code(c, b.Code, "approve deploy", target);
    store.Write(db => { Validate(db); foreach (var i in b.Items) { var d = db.Deployments.First(d => d.Id == i.Id); d.Status = DeployStatus.Queued; d.DecidedAt = DateTimeOffset.UtcNow; d.DecidedBy = Who(c); } });
    store.Audit(Who(c), "deploy approved", target);
    foreach (var i in b.Items) engine.Enqueue(i.Id);
    return Results.NoContent();
});
app.MapPost("/deployments/{id:guid}/reject", (Guid id, HttpContext c) =>
{
    var n = store.Write(db =>
    {
        var d = db.Deployments.FirstOrDefault(d => d.Id == id && d.Status == DeployStatus.Pending) ?? throw new UserError("This request is no longer waiting.", 409);
        d.Status = DeployStatus.Rejected; d.DecidedAt = d.FinishedAt = DateTimeOffset.UtcNow; d.DecidedBy = Who(c); return d.FullName + "@" + d.Sha[..12];
    });
    store.Audit(Who(c), "deploy rejected", n); return Results.NoContent();
});
// Repeat an earlier deploy (to roll back, or to apply new variables).
app.MapPost("/deployments/{id:guid}/repeat", (Guid id, CodeBody b, HttpContext c) =>
{
    var s = store.Read(db => db.Deployments.FirstOrDefault(d => d.Id == id)) ?? throw new UserError("Deploy not found.", 404);
    if (s.Status is not (DeployStatus.Succeeded or DeployStatus.Failed or DeployStatus.Rejected)) throw new UserError("This deploy cannot be repeated.", 409);
    var a = App(s.AppId); var target = $"{s.FullName}@{s.Sha[..12]}"; Code(c, b.Code, "repeat deploy", target);
    var d = new Deployment { Id = Guid.NewGuid(), AppId = a.Id, FullName = a.FullName, Branch = s.Branch, Sha = s.Sha, BaseSha = a.CurrentSha, Message = s.Message, Author = s.Author, CreatedAt = DateTimeOffset.UtcNow, DecidedAt = DateTimeOffset.UtcNow, DecidedBy = Who(c), Status = DeployStatus.Queued };
    store.Write(db => db.Deployments.Insert(0, d)); store.Audit(Who(c), "deploy repeated", target); engine.Enqueue(d.Id); return Results.NoContent();
});
app.MapGet("/deployments/{id:guid}/log", async (Guid id) =>
{
    var f = engine.LogFile(id); if (!File.Exists(f)) return new { text = "" };
    await using var s = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite); using var r = new StreamReader(s); return new { text = await r.ReadToEndAsync() };
});

await app.StartAsync();
File.SetUnixFileMode(cfg.Socket, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.GroupWrite);
await app.WaitForShutdownAsync();

record AddBody(long[]? RepoIds);
record SettingsBody(string? Code, string Branch, string Dockerfile, string Context, int Port, int MemoryMb, string? DataPath, string? Subdomain, Dictionary<string, string>? SetEnv, string[]? RemoveEnv);
record DraftBody(string? Project);
record DockerfileBody(string? Code, string? Text, string? DataPath, int? MemoryMb, bool Deploy, string? Sha, bool PullRequest);
record CodeBody(string? Code);
record RemoveBody(string? Code, bool DeleteData);
record ApproveItem(Guid Id, string Sha);
record ApproveBody(ApproveItem[]? Items, string? Code);

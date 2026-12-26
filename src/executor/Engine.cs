using System.Threading.Channels;
namespace Ithaca.Executor;

/// Watches branches (creates requests) and runs approved requests only, one at a time.
public class Engine(Config cfg, Store store, GitHub gh, Docker docker, Npm npm, Metrics metrics, ILogger<Engine> log) : BackgroundService
{
    readonly Channel<Guid> queue = Channel.CreateUnbounded<Guid>();
    DateTimeOffset quietSince = DateTimeOffset.UtcNow;   // when Ithaca last touched a container
    readonly Dictionary<long, DateTimeOffset> restartNoted = [];
    readonly SemaphoreSlim dockerGate = new(1), checkGate = new(1);

    public string LogFile(Guid id) => Path.Combine(cfg.DataDir, "logs", id.ToString("N") + ".log");
    public void Enqueue(Guid id) => queue.Writer.TryWrite(id);

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        Directory.CreateDirectory(Path.Combine(cfg.DataDir, "logs"));
        var work = Path.Combine(cfg.DataDir, "work"); if (Directory.Exists(work)) Directory.Delete(work, true);
        store.Write(db =>
        {
            foreach (var d in db.Deployments.Where(d => d.Status is DeployStatus.Building or DeployStatus.Starting))
            { d.Status = DeployStatus.Failed; d.Error = "The executor restarted in the middle of this deploy."; d.FinishedAt = DateTimeOffset.UtcNow; }
        });
        foreach (var a in store.Read(db => db.Apps.ToList())) await Safe(() => docker.Recover(a));
        foreach (var id in store.Read(db => db.Deployments.Where(d => d.Status == DeployStatus.Queued).OrderBy(d => d.DecidedAt).Select(d => d.Id).ToList())) Enqueue(id);
        await Task.WhenAll(Worker(stop), Poller(stop), Watcher(stop));
    }

    async Task Safe(Func<Task> f) { try { await f(); } catch (Exception e) { log.LogWarning("{Msg}", e.Message); } }

    public async Task<T> WithDocker<T>(Func<Task<T>> f)
    {
        if (!await dockerGate.WaitAsync(TimeSpan.FromSeconds(5))) throw new UserError("A deploy is running. Try again when it finishes.", 409);
        try { return await f(); } finally { Release(); }
    }
    void Release() { quietSince = DateTimeOffset.UtcNow; dockerGate.Release(); }

    async Task Worker(CancellationToken stop) { await foreach (var id in queue.Reader.ReadAllAsync(stop)) await Safe(() => Deploy(id, stop)); }

    async Task Poller(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            foreach (var id in store.Read(db => db.Apps.Select(a => a.Id).ToList())) await Safe(() => Check(id));
            await Task.Delay(TimeSpan.FromSeconds(cfg.PollSeconds), stop);
        }
    }

    async Task Watcher(CancellationToken stop)
    {
        for (var n = 0; !stop.IsCancellationRequested; n++)
        {
            await Safe(async () =>
            {
                var apps = store.Read(db => db.Apps.ToList()); var st = await docker.States(apps);
                string State(AppEntry a) => st.TryGetValue(a.Id, out var s) ? s.State : "none";
                if (apps.Any(a => a.State != State(a))) store.Write(db => { foreach (var a in db.Apps.Where(a => apps.Any(x => x.Id == a.Id))) a.State = State(a); });
                metrics.Add(await docker.Use(apps), st.Where(s => s.Value.Up is not null).ToDictionary(s => s.Key, s => s.Value.Up!));
                if (!dockerGate.Wait(0)) return;
                try
                {
                    await NoteRestarts(apps, st);
                    // A recreated proxy container loses its links to the app networks: reconnect them.
                    if (n % 6 == 0) foreach (var a in store.Read(db => db.Apps.Where(a => a.State == "running").ToList())) await Safe(() => docker.ConnectProxy(a));
                }
                finally { dockerGate.Release(); }
            });
            await Task.Delay(TimeSpan.FromSeconds(10), stop);
        }
    }

    /// Writes to the log when an app dies by itself and Docker brings it back. Deploys and stops made here do not count.
    async Task NoteRestarts(List<AppEntry> apps, Dictionary<long, (string State, string? Up)> st)
    {
        var now = DateTimeOffset.UtcNow; var deaths = await docker.Deaths(quietSince, now); quietSince = now;
        foreach (var a in apps)
        {
            if (!deaths.TryGetValue(a.Slug, out var d) || !st.TryGetValue(a.Id, out var s) || s.State is not ("running" or "restarting")) continue;
            // An app in a crash loop would fill the log.
            if (restartNoted.TryGetValue(a.Id, out var t) && t > now.AddMinutes(-30)) continue;
            restartNoted[a.Id] = now; store.Audit("Docker", d.Died ? "app restarted" : "process killed", $"{a.FullName} {d.Why}", false);
        }
    }

    /// Looks for a new commit on the branch. Only creates a request, never deploys.
    public async Task Check(long appId)
    {
        await checkGate.WaitAsync();
        try
        {
            var app = store.Read(db => db.Apps.FirstOrDefault(a => a.Id == appId)); if (app is null) return;
            try
            {
                var head = await gh.Latest(app);
                Deployment? d = null;
                if (head.Sha != app.LastSeenSha)
                {
                    d = new() { Id = Guid.NewGuid(), AppId = app.Id, FullName = app.FullName, Branch = app.Branch, Sha = head.Sha, BaseSha = app.CurrentSha, Message = head.Message, Author = head.Author, CreatedAt = DateTimeOffset.UtcNow };
                    if (app.CurrentSha is { } cur && cur != head.Sha) try { (d.CommitCount, d.Files) = await gh.Compare(app, cur, head.Sha); } catch (UserError) { }
                    try { d.MissingDockerfile = !(await gh.Files(app, head.Sha)).Tree.Contains(app.Dockerfile); } catch (UserError) { }
                }
                store.Write(db =>
                {
                    var a = db.Apps.FirstOrDefault(a => a.Id == appId); if (a is null || a.Branch != app.Branch) return;
                    a.CheckedAt = DateTimeOffset.UtcNow; a.CheckError = null; if (d is null) return;
                    a.LastSeenSha = head.Sha;
                    foreach (var p in db.Deployments.Where(x => x.AppId == appId && x.Status == DeployStatus.Pending)) { p.Status = DeployStatus.Superseded; p.FinishedAt = DateTimeOffset.UtcNow; }
                    if (head.Sha == a.CurrentSha) return;
                    db.Deployments.Insert(0, d);
                    foreach (var x in db.Deployments.Skip(500).Where(x => x.Status is not (DeployStatus.Pending or DeployStatus.Queued or DeployStatus.Building or DeployStatus.Starting)).ToList()) { db.Deployments.Remove(x); try { File.Delete(LogFile(x.Id)); } catch { } }
                });
            }
            catch (Exception e)
            {
                var msg = e is UserError ? e.Message : "Could not reach GitHub."; log.LogWarning("{Repo}: {Msg}", app.FullName, e.Message);
                store.Write(db => { if (db.Apps.FirstOrDefault(a => a.Id == appId) is { } a) { a.CheckError = msg; a.CheckedAt = DateTimeOffset.UtcNow; } });
            }
        }
        finally { checkGate.Release(); }
    }

    /// Makes Nginx Proxy Manager match the app's settings. Returns the live address, if there is one.
    public async Task<string?> SyncAddress(long appId)
    {
        if (!npm.Enabled) return null;
        var app = store.Read(db => db.Apps.First(a => a.Id == appId));
        var domain = string.IsNullOrEmpty(app.Subdomain) ? null : $"{app.Subdomain}.{cfg.BaseDomain}";
        long? host = null;
        if (domain is not null) host = await npm.Publish(app, domain); else if (app.ProxyHostId is not null) await npm.Unpublish(app);
        store.Write(db => { var a = db.Apps.First(a => a.Id == appId); a.PublicDomain = domain; a.ProxyHostId = host; });
        return domain;
    }

    void Set(Guid id, Action<Database, Deployment> f) => store.Write(db => f(db, db.Deployments.First(d => d.Id == id)));

    async Task Deploy(Guid id, CancellationToken stop)
    {
        var dep = store.Read(db => db.Deployments.FirstOrDefault(d => d.Id == id && d.Status == DeployStatus.Queued)); if (dep is null) return;
        await dockerGate.WaitAsync(stop);
        var dir = Path.Combine(cfg.DataDir, "work", id.ToString("N"));
        await using var logFile = new StreamWriter(LogFile(id), false) { AutoFlush = true }; long size = 0;
        void Log(string l) { lock (logFile) { if (size > 2_000_000) return; size += l.Length + 1; logFile.WriteLine(size > 2_000_000 ? "(log cut at 2 MB)" : l); } }
        try
        {
            var app = store.Read(db => db.Apps.FirstOrDefault(a => a.Id == dep.AppId)) ?? throw new UserError("The app was removed.");
            if (app.Branch != dep.Branch) throw new UserError("The app's branch changed after this request.");
            Set(id, (_, d) => d.Status = DeployStatus.Building);
            Log($"{dep.FullName} @ {dep.Sha} (branch {dep.Branch}), approved by {dep.DecidedBy}");
            await gh.EnsureOnBranch(app, dep.Sha);
            Log("Downloading the code…");
            var skipped = await gh.Download(app, dep.Sha, dir, stop);
            if (skipped > 0) Log($"Warning: {skipped} symbolic links skipped for safety.");
            if (app.SavedDockerfile is { } saved && Path.Combine(dir, app.Dockerfile) is var own && File.Exists(own) && (await File.ReadAllTextAsync(own, stop)).ReplaceLineEndings("\n").Trim() == saved.Trim())
            {
                // The pull request was merged: the repository is the only source again.
                store.Write(db => db.Apps.First(a => a.Id == app.Id).SavedDockerfile = null); app.SavedDockerfile = null;
            }
            await docker.Build(app, dep.Sha, dir, Log);
            Set(id, (_, d) => d.Status = DeployStatus.Starting);
            app = store.Read(db => db.Apps.First(a => a.Id == dep.AppId));
            await docker.Swap(app, dep.Sha, app.Env.ToDictionary(e => e.Key, e => store.Decrypt(app.Id, e.Key, e.Value)), Log);
            store.Write(db => db.Apps.First(a => a.Id == dep.AppId).RunningPort = app.Port);
            string? warning = null;
            try { if (await SyncAddress(app.Id) is { } url) Log($"Public at https://{url}"); }
            catch (Exception e) { warning = "The app is running, but its public address was not set. " + (e is UserError ? e.Message : "Nginx Proxy Manager did not answer."); Log("WARNING: " + warning); }
            Log("Done.");
            Set(id, (db, d) => { d.Warning = warning; d.Status = DeployStatus.Succeeded; d.FinishedAt = DateTimeOffset.UtcNow; var a = db.Apps.First(a => a.Id == d.AppId); a.CurrentSha = d.Sha; a.State = "running"; });
            store.Audit(dep.DecidedBy ?? "?", "deploy finished", $"{dep.FullName}@{dep.Sha[..12]}");
        }
        catch (Exception e)
        {
            var msg = e is UserError ? e.Message : "Unexpected error: " + e.GetType().Name; Log("ERROR: " + msg);
            if (e is not UserError) log.LogError(e, "Deploy {Id}", id);
            Set(id, (_, d) => { d.Status = DeployStatus.Failed; d.Error = msg; d.FinishedAt = DateTimeOffset.UtcNow; });
            store.Audit(dep.DecidedBy ?? "?", "deploy failed", $"{dep.FullName}@{dep.Sha[..12]}", false);
        }
        finally { try { File.Delete(dir + ".Dockerfile"); if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { } Release(); }
    }
}

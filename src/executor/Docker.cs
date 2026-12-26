using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
namespace Ithaca.Executor;

/// Always calls Docker with separate arguments, never through a shell.
public class Docker(Config cfg)
{
    public async Task<(int Code, string Out)> Run(IEnumerable<string> args, Action<string>? line = null, TimeSpan? timeout = null)
    {
        var psi = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var sb = new StringBuilder();
        void On(object _, DataReceivedEventArgs e)
        {
            if (e.Data is null) return;
            if (line is not null) line(e.Data); else lock (sb) if (sb.Length < 1_000_000) sb.AppendLine(e.Data);
        }
        p.OutputDataReceived += On; p.ErrorDataReceived += On; p.BeginOutputReadLine(); p.BeginErrorReadLine();
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromMinutes(2));
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } return (-1, "Timed out."); }
        lock (sb) return (p.ExitCode, sb.ToString().Trim());
    }
    async Task Must(string what, params string[] args)
    { var (c, o) = await Run(args); if (c != 0) throw new UserError($"{what}: {Last(o)}", 500); }
    static string Last(string s) => s.Split('\n').LastOrDefault(l => l.Trim().Length > 0)?.Trim() ?? "unknown error";

    /// Short network interface name. The installer's firewall rules match every interface starting with "ithaca".
    static string Bridge(string slug) => "ithaca" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(slug)))[..8];

    async Task EnsureNetwork(string name, string bridge)
    {
        if ((await Run(["network", "inspect", name])).Code == 0) return;
        await Must("Could not create the network", "network", "create", "--label", "ithaca.managed=1", "-o", $"com.docker.network.bridge.name={bridge}", name);
    }

    /// Dedicated builder with a memory limit and its own network: repository code never runs on the default builder.
    public async Task EnsureBuilder()
    {
        if (cfg.Builder == "default") return;
        await EnsureNetwork("ithaca-build", "ithacabuild0");
        if ((await Run(["buildx", "inspect", cfg.Builder])).Code == 0) return;
        await Must("Could not create the builder", "buildx", "create", "--name", cfg.Builder, "--driver", "docker-container",
            "--driver-opt", "network=ithaca-build", "--driver-opt", $"memory={cfg.BuildMemoryMb}m", "--driver-opt", $"memory-swap={cfg.BuildMemoryMb * 2}m");
    }

    public async Task Build(AppEntry app, string sha, string dir, Action<string> log)
    {
        await EnsureBuilder();
        var context = Path.GetFullPath(Path.Combine(dir, app.Context)); var file = Path.GetFullPath(Path.Combine(dir, app.Dockerfile));
        if (!(context + "/").StartsWith(dir + "/") || !file.StartsWith(dir + "/")) throw new UserError("Path outside the repository.");
        if (!Directory.Exists(context)) throw new UserError($"Folder {app.Context} does not exist in the repository.");
        if (app.SavedDockerfile is { } saved)
        {
            log(File.Exists(file) ? "Using the Dockerfile saved in Ithaca. The one in the repository is ignored." : "Using the Dockerfile saved in Ithaca.");
            file = dir + ".Dockerfile"; await File.WriteAllTextAsync(file, saved);
        }
        if (!File.Exists(file)) throw new UserError($"No {app.Dockerfile} found in the repository. Set its path in Settings, or let Ithaca write one.");
        List<string> args = ["buildx", "build", "--builder", cfg.Builder, "--load", "--progress", "plain", "--provenance=false"];
        if (cfg.Builder != "default") args.Add("--pull");
        args.AddRange(["--label", "ithaca.managed=1", "-t", Image(app, sha), "-f", file, context]);
        var (code, _) = await Run(args, log, TimeSpan.FromMinutes(cfg.BuildMinutes));
        if (code == -1) throw new UserError($"The build took longer than {cfg.BuildMinutes} minutes and was cancelled.");
        if (code != 0) throw new UserError("The build failed. See the log.");
    }

    public static string Image(AppEntry app, string sha) => $"ithaca/{(app.Slug.StartsWith("ithaca-") ? app.Slug["ithaca-".Length..] : app.Slug)}:{sha[..12]}";

    /// Swaps the container. If the new one does not hold up, the previous one comes back.
    public async Task Swap(AppEntry app, string sha, IReadOnlyDictionary<string, string> env, Action<string> log)
    {
        var old = app.Slug + "-old";
        await EnsureNetwork(app.Slug, Bridge(app.Slug));
        await Recover(app);
        var hadOld = await Exists(app.Slug);
        var envFile = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        await using (var f = new FileStream(envFile, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite }))
        await using (var w = new StreamWriter(f))
        {
            if (!env.ContainsKey("PORT")) await w.WriteLineAsync($"PORT={app.Port}");
            foreach (var (k, v) in env) await w.WriteLineAsync($"{k}={v}");
        }
        try
        {
            if (hadOld) { await Must("Could not stop the previous version", "rename", app.Slug, old); await Must("Could not stop the previous version", "stop", "-t", "10", old); }
            try
            {
                List<string> args = ["run", "-d", "--name", app.Slug, "--hostname", app.Slug, "--network", app.Slug, "--pull", "never",
                    "--restart", "unless-stopped", "--memory", $"{app.MemoryMb}m", "--memory-swap", $"{app.MemoryMb}m", "--cpus", "1", "--pids-limit", "256",
                    "--cap-drop", "ALL", "--cap-add", "CHOWN", "--cap-add", "SETUID", "--cap-add", "SETGID", "--cap-add", "NET_BIND_SERVICE",
                    "--security-opt", "no-new-privileges", "--log-driver", "json-file", "--log-opt", "max-size=10m", "--log-opt", "max-file=3",
                    "--label", "ithaca.managed=1", "--label", $"ithaca.app={app.Id}", "--label", $"ithaca.sha={sha}", "--env-file", envFile];
                if (app.DataPath is { } d) args.AddRange(["-v", $"{app.Slug}-data:{d}"]);
                args.Add(Image(app, sha));
                log("Starting the container…");
                var (c, o) = await Run(args); if (c != 0) throw new UserError("The container did not start: " + Last(o));
                for (var i = 0; i < cfg.ObserveSeconds; i++)
                {
                    await Task.Delay(1000);
                    var (_, st) = await Run(["inspect", "-f", "{{.State.Running}} {{.RestartCount}}", app.Slug]);
                    if (st != "true 0")
                    {
                        log("--- Last lines from the container ---"); foreach (var l in (await Logs(app, 60)).Split('\n')) log(l);
                        throw new UserError("The app started and then crashed. See the log.");
                    }
                }
                await ConnectProxy(app);
                await WaitForPort(app, sha, log);
            }
            catch
            {
                await Run(["rm", "-f", app.Slug]);
                if (hadOld) { log("Restoring the previous version…"); await Recover(app); }
                throw;
            }
            if (hadOld) await Run(["rm", "-f", old]);
        }
        finally { File.Delete(envFile); }
        // Keeps only the two most recent images of each app.
        var (_, tags) = await Run(["image", "ls", "--format", "{{.Repository}}:{{.Tag}}", Image(app, sha).Split(':')[0]]);
        foreach (var t in tags.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(t => t != Image(app, sha)).Skip(1)) await Run(["rmi", t.Trim()]);
    }

    /// Every app has its own network and no host port, so two apps on 8080 never clash. What can go wrong is
    /// the app listening on a different port than the one in Settings: that is checked here, from the proxy's side.
    async Task WaitForPort(AppEntry app, string sha, Action<string> log)
    {
        log($"Waiting for an answer on port {app.Port}…");
        for (var end = DateTime.UtcNow.AddSeconds(cfg.PortWaitSeconds); ; await Task.Delay(1000))
        {
            var (c, o) = await Run(["exec", cfg.ProxyContainer, "bash", "-c", "exec 3<>/dev/tcp/$0/$1", app.Slug, app.Port.ToString()], null, TimeSpan.FromSeconds(5));
            if (c == 0) return;
            if (c is 126 or 127 || o.Contains("No such container") || o.Contains("is not running")) { log("Port check skipped: Nginx Proxy Manager is not available."); return; }
            if ((await Run(["inspect", "-f", "{{.State.Running}} {{.RestartCount}}", app.Slug])).Out == "true 0" && DateTime.UtcNow < end) continue;
            log("--- Last lines from the container ---"); foreach (var l in (await Logs(app, 60)).Split('\n')) log(l);
            var (_, ports) = await Run(["image", "inspect", "-f", "{{range $p, $_ := .Config.ExposedPorts}}{{$p}} {{end}}", Image(app, sha)]);
            throw new UserError($"Nothing answered on port {app.Port}." + (ports.Trim() is { Length: > 0 } p ? $" The image declares {p.Replace("/tcp", "")}." : "") + " Check the port in Settings.");
        }
    }

    public async Task<bool> Exists(string name) => (await Run(["container", "inspect", "-f", "x", name])).Code == 0;

    /// If the executor died halfway through a swap, puts the old container back.
    public async Task Recover(AppEntry app)
    {
        var old = app.Slug + "-old";
        if (!await Exists(old)) return;
        if (await Exists(app.Slug)) { await Run(["rm", "-f", old]); return; }
        await Run(["rename", old, app.Slug]); await Run(["start", app.Slug]); await ConnectProxy(app);
    }

    public async Task ConnectProxy(AppEntry app)
    {
        var (c, o) = await Run(["network", "connect", "--gw-priority=-1", app.Slug, cfg.ProxyContainer]);
        if (c != 0 && !o.Contains("already exists") && !o.Contains("No such container")) throw new UserError("Could not connect the app to Nginx Proxy Manager: " + Last(o));
    }

    static IEnumerable<string[]> Rows(string o, int columns) => o.Split('\n').Select(l => l.Trim().Split('|')).Where(p => p.Length == columns);

    /// State and uptime of every app, found by container name.
    public async Task<Dictionary<long, (string State, string? Up)>> States(IReadOnlyCollection<AppEntry> apps)
    {
        var (c, o) = await Run(["ps", "-a", "--format", "{{.Names}}|{{.State}}|{{.Status}}"]); if (c != 0) throw new UserError("Docker did not answer.", 500);
        var found = Rows(o, 3).ToDictionary(p => p[0]);
        return apps.Where(a => found.ContainsKey(a.Slug)).ToDictionary(a => a.Id, a => (found[a.Slug][1], found[a.Slug][2].StartsWith("Up ") ? found[a.Slug][2][3..].Split(" (")[0] : null));
    }

    /// CPU as a share of the whole VM, memory without the file cache.
    public async Task<Dictionary<long, AppUse>> Use(IReadOnlyCollection<AppEntry> apps)
    {
        var (_, o) = await Run(["stats", "--no-stream", "--format", "{{.Name}}|{{.CPUPerc}}|{{.MemUsage}}"], null, TimeSpan.FromSeconds(20));
        var found = Rows(o, 3).ToDictionary(p => p[0]); var r = new Dictionary<long, AppUse>();
        foreach (var a in apps)
            if (found.TryGetValue(a.Slug, out var p) && double.TryParse(p[1].TrimEnd('%'), CultureInfo.InvariantCulture, out var cpu) && Megabytes(p[2].Split('/')[0].Trim()) is { } mb)
                r[a.Id] = new(cpu / Environment.ProcessorCount, (int)Math.Round(mb));
        return r;
    }
    static double? Megabytes(string s)
    {
        foreach (var (unit, factor) in new[] { ("GiB", 1024.0), ("MiB", 1.0), ("KiB", 1 / 1024.0), ("B", 1 / 1048576.0) })
            if (s.EndsWith(unit)) return double.TryParse(s[..^unit.Length], CultureInfo.InvariantCulture, out var v) ? v * factor : null;
        return null;
    }

    /// Containers that died or ran out of memory between two moments. With enough memory missing, Linux may kill
    /// only one process of the app, so running out of memory does not always end the container.
    public async Task<Dictionary<string, (bool Died, string Why)>> Deaths(DateTimeOffset since, DateTimeOffset until)
    {
        static string T(DateTimeOffset t) => (t.ToUnixTimeMilliseconds() / 1000.0).ToString("F3", CultureInfo.InvariantCulture);
        var (_, o) = await Run(["events", "--since", T(since), "--until", T(until), "--filter", "type=container", "--filter", "event=die", "--filter", "event=oom",
            "--format", "{{.Action}}|{{.Actor.Attributes.name}}|{{.Actor.Attributes.exitCode}}"], null, TimeSpan.FromSeconds(20));
        var r = new Dictionary<string, (bool, string)>();
        foreach (var g in Rows(o, 3).GroupBy(p => p[1]))
            r[g.Key] = (g.Any(p => p[0] == "die"), g.Any(p => p[0] == "oom") ? "out of memory" : $"exit code {g.Last()[2]}");
        return r;
    }
    public async Task<string> Logs(AppEntry app, int n) => (await Run(["logs", "--tail", n.ToString(), app.Slug])).Out;
    public Task Stop(AppEntry app) => Must("Could not stop", "stop", "-t", "10", app.Slug);
    public async Task Start(AppEntry app) { await Must("Could not start", "start", app.Slug); await ConnectProxy(app); }
    public async Task Remove(AppEntry app, bool data)
    {
        await Run(["rm", "-f", app.Slug]); await Run(["rm", "-f", app.Slug + "-old"]);
        await Run(["network", "disconnect", "-f", app.Slug, cfg.ProxyContainer]); await Run(["network", "rm", app.Slug]);
        var (_, tags) = await Run(["image", "ls", "--format", "{{.Repository}}:{{.Tag}}", Image(app, new string('0', 40)).Split(':')[0]]);
        foreach (var t in tags.Split('\n', StringSplitOptions.RemoveEmptyEntries)) await Run(["rmi", "-f", t.Trim()]);
        if (data) await Run(["volume", "rm", app.Slug + "-data"]);
    }
}

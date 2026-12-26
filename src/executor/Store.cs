using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
namespace Ithaca.Executor;

/// All state in one JSON file, written atomically. Only the executor touches it.
public class Store
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };

    readonly Lock gate = new();
    readonly string file, audit;
    readonly byte[] key;
    const int Kept = 3000;
    readonly List<AuditLine> recent = [];
    Database db;

    public Store(Config cfg)
    {
        Directory.CreateDirectory(cfg.DataDir);
        file = Path.Combine(cfg.DataDir, "state.json"); audit = Path.Combine(cfg.DataDir, "audit.jsonl"); key = cfg.EnvKey;
        db = File.Exists(file) ? JsonSerializer.Deserialize<Database>(File.ReadAllText(file), Json)! : new();
        if (File.Exists(audit)) recent = File.ReadLines(audit).TakeLast(Kept).Select(l => JsonSerializer.Deserialize<AuditLine>(l, Json)!).ToList();
    }

    public T Read<T>(Func<Database, T> f) { lock (gate) return f(db); }
    public void Write(Action<Database> f) => Write(d => { f(d); return 0; });
    public T Write<T>(Func<Database, T> f)
    {
        lock (gate)
        {
            // Works on a copy: if anything fails halfway, the state stays as it was.
            var copy = JsonSerializer.Deserialize<Database>(JsonSerializer.Serialize(db, Json), Json)!;
            var r = f(copy);
            var tmp = file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(copy, Json));
            File.Move(tmp, file, true);
            db = copy;
            return r;
        }
    }

    /// The file keeps everything. The newest lines also stay in memory, because the panel reads them often.
    public void Audit(string who, string action, string target, bool ok = true)
    {
        var line = new AuditLine(DateTimeOffset.UtcNow, who, action, target, ok);
        lock (gate) { File.AppendAllText(audit, JsonSerializer.Serialize(line, Json) + "\n"); recent.Add(line); if (recent.Count > Kept + 500) recent.RemoveRange(0, 500); }
    }

    public List<AuditLine> AuditTail(int n) { lock (gate) return recent.TakeLast(n).Reverse().ToList(); }

    /// What happened to one app, newest first. A line can name several apps: "a/x@sha, b/y@sha".
    public IEnumerable<AppEvent> Events(Database db, AppEntry app)
    {
        List<AuditLine> lines; lock (gate) lines = [.. recent];
        var deploys = db.Deployments.Where(d => d.AppId == app.Id).ToList();
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            var l = lines[i]; if (l.At < app.AddedAt.AddSeconds(-5)) yield break;
            foreach (var t in l.Target.Split(", "))
            {
                var pr = t.StartsWith("https://") && t.Contains($"/{app.FullName}/pull/", StringComparison.OrdinalIgnoreCase);
                var rest = t.StartsWith(app.FullName, StringComparison.OrdinalIgnoreCase) ? t[app.FullName.Length..] : null;
                if (!pr && rest is not ("" or ['@' or ' ', ..])) continue;
                var sha = rest is ['@', .. var s] ? s : null;
                var d = sha is null ? null : deploys.Where(d => d.Sha.StartsWith(sha)).OrderBy(d => Math.Abs(((d.FinishedAt ?? d.DecidedAt ?? d.CreatedAt) - l.At).TotalSeconds)).FirstOrDefault();
                yield return new(l.At, l.Who, l.Action, l.Ok, sha, d?.Message.Split('\n')[0], d?.Author, (l.Action is "deploy finished" or "deploy failed" ? d?.Error ?? d?.Warning : null) ?? (pr ? t : rest is [' ', .. var x] ? x : null), d?.Id);
                break;
            }
        }
    }

    public string Encrypt(long app, string name, string value)
    {
        var nonce = RandomNumberGenerator.GetBytes(12); var pt = Encoding.UTF8.GetBytes(value); var ct = new byte[pt.Length]; var tag = new byte[16];
        using var aes = new AesGcm(key, 16); aes.Encrypt(nonce, pt, ct, tag, Encoding.UTF8.GetBytes($"{app}:{name}"));
        return Convert.ToBase64String([.. nonce, .. tag, .. ct]);
    }
    public string Decrypt(long app, string name, string blob)
    {
        var b = Convert.FromBase64String(blob); var pt = new byte[b.Length - 28];
        using var aes = new AesGcm(key, 16); aes.Decrypt(b.AsSpan(0, 12), b.AsSpan(28), b.AsSpan(12, 16), pt, Encoding.UTF8.GetBytes($"{app}:{name}"));
        return Encoding.UTF8.GetString(pt);
    }
}

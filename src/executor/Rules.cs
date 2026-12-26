using System.Text.RegularExpressions;
namespace Ithaca.Executor;

/// Validates everything that comes from the panel. The executor does not trust the panel.
public static partial class Rules
{
    [GeneratedRegex(@"\A[A-Za-z0-9_.-]{1,100}/[A-Za-z0-9_.-]{1,100}\z")] private static partial Regex RepoRx();
    [GeneratedRegex(@"\A[0-9a-f]{40}\z")] private static partial Regex ShaRx();
    [GeneratedRegex(@"\A[A-Za-z0-9_][A-Za-z0-9._/-]{0,199}\z")] private static partial Regex BranchRx();
    [GeneratedRegex(@"\A[A-Za-z0-9._][A-Za-z0-9._/-]{0,199}\z")] private static partial Regex PathRx();
    [GeneratedRegex(@"\A/[A-Za-z0-9._-]+(/[A-Za-z0-9._-]+)*\z")] private static partial Regex DataRx();
    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_]{0,99}\z")] private static partial Regex EnvRx();
    [GeneratedRegex(@"\A[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\z")] private static partial Regex LabelRx();
    [GeneratedRegex(@"-(\d+)\z")] private static partial Regex ClassRx();
    [GeneratedRegex(@"[^a-z0-9]+")] private static partial Regex SlugRx();

    static readonly string[] Forbidden = ["/proc", "/sys", "/dev", "/etc", "/run", "/var/run", "/bin", "/sbin", "/lib", "/lib64", "/usr", "/boot"];

    public static bool IsSha(string? s) => s is not null && ShaRx().IsMatch(s);
    public static bool IsRepo(string s) => RepoRx().IsMatch(s) && !s.Split('/').Any(p => p is "." or "..");
    static bool Dots(string p) => p.Split('/').Any(x => x == "..");

    public static void Branch(string s) { if (!BranchRx().IsMatch(s) || s.Contains("..")) throw new UserError("Branch: invalid name."); }
    public static void RelPath(string s, string what) { if (!PathRx().IsMatch(s) || Dots(s)) throw new UserError($"{what}: invalid path."); }
    public static void Data(string s)
    {
        if (!DataRx().IsMatch(s) || Dots(s) || s.Split('/').Contains(".") || Forbidden.Any(f => s == f || s.StartsWith(f + "/")))
            throw new UserError("Data folder: invalid path. Try something like /app/data.");
    }
    public static void EnvName(string s) { if (!EnvRx().IsMatch(s)) throw new UserError($"Invalid variable name: {s}"); }
    public static void EnvValue(string s) { if (s.Length > 8000 || s.AsSpan().IndexOfAny("\r\n\0") >= 0) throw new UserError("A variable value cannot contain line breaks or exceed 8000 characters."); }

    /// One level only: Cloudflare's free certificate covers *.example.com but not a.b.example.com.
    public static void Subdomain(string s) { if (!LabelRx().IsMatch(s)) throw new UserError("Public address: use only lowercase letters, digits and hyphens, with no dots."); }

    /// acme/shop becomes shop. A numbered owner keeps its number, so class-810/site becomes site-810. Adds the owner, then the ID, if that is taken.
    public static string SuggestSubdomain(string fullName, long id, Func<string, bool> taken)
    {
        static string Clean(string x) { var c = SlugRx().Replace(x.ToLowerInvariant(), "-").Trim('-'); return c.Length > 40 ? c[..40].TrimEnd('-') : c; }
        var (owner, repo) = (fullName.Split('/')[0], Clean(fullName.Split('/')[1])); if (repo == "") repo = "app";
        var first = ClassRx().Match(owner) is { Success: true } m ? $"{repo}-{m.Groups[1].Value}" : repo;
        return new[] { first, $"{repo}-{Clean(owner)}" }.FirstOrDefault(s => LabelRx().IsMatch(s) && !taken(s)) ?? $"{repo}-{id}";
    }

    public static string Slug(string fullName)
    {
        var s = SlugRx().Replace(fullName.ToLowerInvariant(), "-").Trim('-');
        return "ithaca-" + (s.Length > 45 ? s[..45].TrimEnd('-') : s);
    }
}

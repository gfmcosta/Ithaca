namespace Ithaca.Executor;

public class Config
{
    public string DataDir = Env("ITHACA_DATA", "/data");
    public string Socket = Env("ITHACA_SOCKET", "/run/ithaca/executor.sock");
    public string GitHubApi = Env("GITHUB_API", "https://api.github.com").TrimEnd('/');
    public string ClientId = Required("GITHUB_CLIENT_ID");
    public string PrivateKey = Secret("github_key");
    public string TotpSecret = Secret("totp");
    public byte[] EnvKey = Convert.FromHexString(Secret("env_key"));
    public HashSet<string> Owners = new(Required("GITHUB_OWNERS")
        .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);
    public string ProxyContainer = Env("PROXY_CONTAINER", "npm");
    public string Builder = Env("BUILDER", "ithaca");
    public int BuildMemoryMb = int.Parse(Env("BUILD_MEMORY_MB", "1400"));
    public int BuildMinutes = int.Parse(Env("BUILD_MINUTES", "15"));
    public int PollSeconds = Math.Max(5, int.Parse(Env("POLL_SECONDS", "120")));
    public int MaxAppMemoryMb = int.Parse(Env("MAX_APP_MEMORY_MB", "512"));
    public int ObserveSeconds = int.Parse(Env("OBSERVE_SECONDS", "10"));

    public int PortWaitSeconds = int.Parse(Env("PORT_WAIT_SECONDS", "45"));
    public string BaseDomain = Env("BASE_DOMAIN", "").Trim().Trim('.').ToLowerInvariant();
    public string NpmUrl = Env("NPM_URL", "http://npm:81").TrimEnd('/');
    /// Two lines: e-mail and password of a dedicated Nginx Proxy Manager user. Empty file: automatic publishing is off.
    public string[] NpmLogin = Optional("npm_login").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    static string Env(string k, string d) => Environment.GetEnvironmentVariable(k) is { Length: > 0 } v ? v : d;
    static string Required(string k) => Environment.GetEnvironmentVariable(k) is { Length: > 0 } v ? v
        : throw new InvalidOperationException($"Missing {k} in the .env file");
    static string Secret(string name)
    {
        var v = Optional(name);
        return v.Length > 0 ? v : throw new InvalidOperationException($"Missing secret {name}");
    }
    static string Optional(string name)
    {
        var path = Path.Combine(Env("ITHACA_SECRETS", "/run/secrets"), name);
        return File.Exists(path) ? File.ReadAllText(path).Trim() : "";
    }
}

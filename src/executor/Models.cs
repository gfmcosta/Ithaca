namespace Ithaca.Executor;

public enum DeployStatus { Pending, Queued, Building, Starting, Succeeded, Failed, Rejected, Superseded }

public class AppEntry
{
    public long Id { get; set; }                       // GitHub repository ID (survives renames)
    public string FullName { get; set; } = "";
    public string Slug { get; set; } = "";             // container, network, image and volume name
    public string Branch { get; set; } = "main";
    public string Dockerfile { get; set; } = "Dockerfile";
    public string Context { get; set; } = ".";
    public int Port { get; set; } = 8080;
    public int MemoryMb { get; set; } = 128;
    public string? DataPath { get; set; }              // persistent folder inside the container (Docker volume)
    public Dictionary<string, string> Env { get; set; } = []; // encrypted values (AES-GCM)
    public string? Subdomain { get; set; }             // null: never set, "": keep private
    public string? PublicDomain { get; set; }          // address currently live in Nginx Proxy Manager
    public long? ProxyHostId { get; set; }
    public int? RunningPort { get; set; }              // port of the version that is running now
    public string? SavedDockerfile { get; set; }       // kept in Ithaca; used instead of the one in the repository
    public string? LastSeenSha { get; set; }
    public string? CurrentSha { get; set; }
    public string? CheckError { get; set; }
    public DateTimeOffset? CheckedAt { get; set; }
    public string State { get; set; } = "none";        // none | running | exited | ...
    public DateTimeOffset AddedAt { get; set; }
}

public record ChangedFile(string Name, string Status, int Additions, int Deletions);

public class Deployment
{
    public Guid Id { get; set; }
    public long AppId { get; set; }
    public string FullName { get; set; } = "";
    public string Branch { get; set; } = "";
    public string Sha { get; set; } = "";
    public string? BaseSha { get; set; }
    public string Message { get; set; } = "";
    public string Author { get; set; } = "";
    public int CommitCount { get; set; }
    public List<ChangedFile> Files { get; set; } = [];
    public DeployStatus Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
    public string? DecidedBy { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public string? Error { get; set; }
    public string? Warning { get; set; }
    public bool MissingDockerfile { get; set; }
}

public class Database
{
    public List<AppEntry> Apps { get; set; } = [];
    public List<Deployment> Deployments { get; set; } = [];
    public long TotpLastStep { get; set; }
    public int TotpFailures { get; set; }
    public DateTimeOffset? TotpLockedUntil { get; set; }
}

/// One entry in the log of a single app, joined with the deploy it belongs to.
public record AppEvent(DateTimeOffset At, string Who, string Action, bool Ok, string? Sha, string? Message, string? Author, string? Detail, Guid? DeploymentId);

public record AuditLine(DateTimeOffset At, string Who, string Action, string Target, bool Ok);

/// An error whose message is safe to show in the panel.
public class UserError(string message, int status = 400) : Exception(message) { public int Status => status; }

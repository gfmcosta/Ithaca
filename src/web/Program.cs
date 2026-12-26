using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OAuth;
using Microsoft.AspNetCore.DataProtection;

static string Env(string k, string? d = null) => Environment.GetEnvironmentVariable(k) is { Length: > 0 } v ? v : d ?? throw new InvalidOperationException($"Missing {k} in the .env file");
var publicUrl = new Uri(Env("PUBLIC_URL")); var https = publicUrl.Scheme == "https";
var origin = publicUrl.GetLeftPart(UriPartial.Authority);
var allowedId = long.Parse(Env("ALLOWED_GITHUB_ID"));
var gh = Env("GITHUB_WEB", "https://github.com").TrimEnd('/'); var ghApi = Env("GITHUB_API", "https://api.github.com").TrimEnd('/');
var secret = File.ReadAllText(Path.Combine(Env("ITHACA_SECRETS", "/run/secrets"), "github_client_secret")).Trim();
var socket = Env("ITHACA_SOCKET", "/run/ithaca/executor.sock");

var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddFilter("Microsoft", LogLevel.Warning);
builder.WebHost.ConfigureKestrel(k => { k.AddServerHeader = false; k.Limits.MaxRequestBodySize = 256 * 1024; });
// Session keys live only in memory: restarting the panel ends every session.
builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(o =>
    {
        o.Cookie.Name = https ? "__Host-ithaca" : "ithaca"; o.Cookie.HttpOnly = true; o.Cookie.SameSite = SameSiteMode.Strict; o.Cookie.Path = "/";
        o.Cookie.SecurePolicy = https ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
        o.ExpireTimeSpan = TimeSpan.FromHours(8); o.SlidingExpiration = false;
        o.Events.OnRedirectToLogin = c => { c.Response.StatusCode = 401; return Task.CompletedTask; };
        o.Events.OnRedirectToAccessDenied = c => { c.Response.StatusCode = 403; return Task.CompletedTask; };
    })
    .AddOAuth("github", o =>
    {
        o.ClientId = Env("GITHUB_CLIENT_ID"); o.ClientSecret = secret; o.CallbackPath = "/auth/callback"; o.UsePkce = true; o.SaveTokens = false;
        o.AuthorizationEndpoint = gh + "/login/oauth/authorize"; o.TokenEndpoint = gh + "/login/oauth/access_token"; o.UserInformationEndpoint = ghApi + "/user";
        o.CorrelationCookie.SameSite = SameSiteMode.Lax; o.CorrelationCookie.SecurePolicy = https ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
        o.Events.OnCreatingTicket = async c =>
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, c.Options.UserInformationEndpoint);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", c.AccessToken); req.Headers.UserAgent.ParseAdd("ithaca"); req.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var res = await c.Backchannel.SendAsync(req, c.HttpContext.RequestAborted); res.EnsureSuccessStatusCode();
            var u = await res.Content.ReadFromJsonAsync<JsonElement>(c.HttpContext.RequestAborted);
            var id = u.GetProperty("id").GetInt64();
            // Compares the numeric ID: a username can change hands, the ID cannot.
            // Must be an exception: in this event ASP.NET ignores c.Fail() and would create the session anyway.
            if (id != allowedId) { c.HttpContext.RequestServices.GetRequiredService<ILogger<Program>>().LogWarning("Sign-in refused: GitHub user {Id}", id); throw new AuthenticationFailureException("refused"); }
            c.Identity!.AddClaim(new Claim(ClaimTypes.NameIdentifier, id.ToString())); c.Identity.AddClaim(new Claim(ClaimTypes.Name, u.GetProperty("login").GetString()!));
        };
        o.Events.OnRemoteFailure = c => { c.Response.Redirect("/?error=login"); c.HandleResponse(); return Task.CompletedTask; };
    });
builder.Services.AddAuthorization(o => o.AddPolicy("owner", p => p.RequireAuthenticatedUser().RequireClaim(ClaimTypes.NameIdentifier, allowedId.ToString())));
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = 429;
    o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(c => c.Request.Path.StartsWithSegments("/auth")
        ? RateLimitPartition.GetFixedWindowLimiter("auth", _ => new() { PermitLimit = 20, Window = TimeSpan.FromMinutes(1) })
        : RateLimitPartition.GetFixedWindowLimiter("rest", _ => new() { PermitLimit = 600, Window = TimeSpan.FromMinutes(1) }));
});
builder.Services.AddSingleton(new HttpClient(new SocketsHttpHandler
{
    ConnectCallback = async (_, ct) =>
    {
        var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try { await s.ConnectAsync(new UnixDomainSocketEndPoint(socket), ct); return new NetworkStream(s, true); } catch { s.Dispose(); throw; }
    }
}) { BaseAddress = new Uri("http://executor"), Timeout = TimeSpan.FromMinutes(3) });

var app = builder.Build();
app.MapWhen(c => c.Request.Path == "/healthz", b => b.Run(c => c.Response.WriteAsync("ok")));
app.Use(async (c, next) =>
{
    var h = c.Response.Headers;
    h.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self'; font-src 'self'; connect-src 'self'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'";
    h.XContentTypeOptions = "nosniff"; h["Referrer-Policy"] = "no-referrer"; h["Cross-Origin-Opener-Policy"] = "same-origin"; h["Cross-Origin-Resource-Policy"] = "same-origin";
    h["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()"; if (https) h.StrictTransportSecurity = "max-age=31536000";
    // Answers only on the configured address. Ignores X-Forwarded-* headers, which can be forged.
    if (!string.Equals(c.Request.Host.Value, publicUrl.Authority, StringComparison.OrdinalIgnoreCase)) { c.Response.StatusCode = 421; return; }
    c.Request.Scheme = publicUrl.Scheme;
    // Requests that change anything must come from the panel itself (CSRF).
    if (!HttpMethods.IsGet(c.Request.Method) && !HttpMethods.IsHead(c.Request.Method) && (c.Request.Headers.Origin != origin || c.Request.Headers["X-Ithaca"] != "1")) { c.Response.StatusCode = 403; return; }
    if (c.Request.Path.StartsWithSegments("/api") || c.Request.Path.StartsWithSegments("/auth")) h.CacheControl = "no-store";
    await next();
});
app.UseRateLimiter();
app.UseDefaultFiles(); app.UseStaticFiles(new StaticFileOptions
{
    // The page is always revalidated, so an update shows up at once. Its assets have a hash in the name.
    OnPrepareResponse = c => c.Context.Response.Headers.CacheControl = c.File.Name.Contains("index.html") ? "no-cache" : "public, max-age=86400"
});
app.UseRouting();
app.UseAuthentication(); app.UseAuthorization();

app.MapGet("/auth/login", () => Results.Challenge(new AuthenticationProperties { RedirectUri = "/" }, ["github"]));
app.MapPost("/auth/logout", async (HttpContext c) => { await c.SignOutAsync(); return Results.NoContent(); });
app.MapGet("/api/me", (ClaimsPrincipal u) => new { login = u.Identity!.Name }).RequireAuthorization("owner");
app.Map("/api/{**path}", async (string path, HttpContext c, HttpClient executor) =>
{
    using var req = new HttpRequestMessage(new HttpMethod(c.Request.Method), "/" + path);
    req.Headers.Add("X-Ithaca-User", c.User.Identity!.Name);
    if (c.Request.ContentLength > 0 || c.Request.Headers.TransferEncoding.Count > 0) { req.Content = new StreamContent(c.Request.Body); req.Content.Headers.ContentType = new("application/json"); }
    try
    {
        using var res = await executor.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, c.RequestAborted);
        c.Response.StatusCode = (int)res.StatusCode;
        if (res.Content.Headers.ContentType is not null) c.Response.ContentType = "application/json; charset=utf-8";
        if (res.StatusCode != System.Net.HttpStatusCode.NoContent) await res.Content.CopyToAsync(c.Response.Body, c.RequestAborted);
    }
    catch (HttpRequestException) { c.Response.StatusCode = 503; await c.Response.WriteAsJsonAsync(new { error = "The executor is not responding." }); }
}).RequireAuthorization("owner");
app.Run();

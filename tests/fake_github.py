"""Simulated GitHub and Nginx Proxy Manager for the tests. Not used in production."""
import io, json, re, sys, tarfile, urllib.parse as U
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
S = lambda c: c * 40
WHO = {"id": 111}
def tar(files, extra=None):
    b = io.BytesIO(); t = tarfile.open(fileobj=b, mode="w:gz", format=tarfile.PAX_FORMAT, pax_headers={"comment": "x"})
    for n, c in files.items():
        i = tarfile.TarInfo("owner-repo-abc/" + n); i.size = len(c); i.mode = 0o755 if n.endswith(".sh") else 0o644; t.addfile(i, io.BytesIO(c.encode()))
    if extra: extra(t)
    t.close(); return b.getvalue()
def link(name, to):
    def f(t): i = tarfile.TarInfo("owner-repo-abc/" + name); i.type = tarfile.SYMTYPE; i.linkname = to; t.addfile(i)
    return f
def web(txt): return {"Dockerfile": "FROM base-test\nCOPY index.html /www/index.html\nCMD [\"httpd\",\"-f\",\"-p\",\"8080\",\"-h\",\"/www\"]\n", "index.html": txt}
REPOS = {
 1: dict(name="acme/shop", head="a", commits={"a": tar(web("v1")), "b": tar(web("v2")), "c": tar({"Dockerfile": "FROM base-test\nCMD [\"false\"]\n"}), "d": tar({"Dockerfile": "FROM base-test\nRUN exit 3\n"})}),
 2: dict(name="class-810/ipma", head="1", commits={"1": tar(web("ipma"))}),
 3: dict(name="class-810/link", head="2", commits={"2": tar({"x": "x"}, link("Dockerfile", "/secrets/env_key"))}),
 4: dict(name="class-810/escape", head="3", commits={"3": tar({"Dockerfile": "FROM base-test\n", "../../escaped": "x"})}),
}
REPOS[5] = dict(name="acme/port", head="1", commits={"1": tar({"Dockerfile": "FROM base-test\nEXPOSE 3000\nCMD [\"httpd\",\"-f\",\"-p\",\"3000\",\"-h\",\"/\"]\n"})})
J = json.dumps
CSPROJ = '<Project Sdk="Microsoft.NET.Sdk.Web"><PropertyGroup><TargetFramework>net8.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings></PropertyGroup>%s</Project>'
def app(i, name, files): REPOS[i] = dict(name=name, head="1", files=files, commits={"1": tar(files)})
app(6, "acme/net", {"Store.sln": "", "global.json": J({"sdk": {"version": "8.0.1"}}), "src/Store/Store.csproj": CSPROJ % "", "src/Store/Program.cs": 'var a = WebApplication.CreateBuilder(args).Build(); File.WriteAllText("test.txt", "x"); File.WriteAllText("/app/data/y", "x"); a.MapGet("/index.html", () => "net works"); a.Run();', "tests/T/T.csproj": '<Project Sdk="Microsoft.NET.Sdk"/>'})
app(7, "acme/site", {"index.html": "plain works", "css/a.css": "x"})
app(8, "acme/api", {"package.json": J({"name": "api", "scripts": {"start": "node s.js", "build": "echo built"}}), "package-lock.json": J({"name": "api", "lockfileVersion": 3, "packages": {"": {"name": "api"}}}), "s.js": "require('http').createServer((q,r)=>r.end('node works')).listen(process.env.PORT)"})
app(9, "acme/mixed", {"front/package.json": J({"dependencies": {"@angular/core": "^17"}, "scripts": {"build": "mkdir -p dist/front/browser && cp index.html dist/front/browser/"}}), "front/index.html": "angular works", "back/Api.csproj": CSPROJ % '<ItemGroup><PackageReference Include="Microsoft.EntityFrameworkCore.Sqlite" Version="8.0.0"/></ItemGroup>', "back/appsettings.json": J({"ConnectionStrings": {"Main": "Data Source=app.db"}})})
app(10, "acme/old", {"Web.csproj": CSPROJ.replace("net8.0", "net48") % ""})
app(11, "acme/phone", {"app/src/main/AndroidManifest.xml": "", "build.gradle": "", "app/build.gradle": ""})
app(12, "acme/py", {"requirements.txt": "fastapi\n", "app/main.py": "from fastapi import FastAPI\napi = FastAPI()\n"})
app(13, "acme/dj", {"requirements.txt": "django\n", "manage.py": "", "shop/wsgi.py": ""})
app(14, "acme/next", {"package.json": J({"dependencies": {"next": "15"}, "scripts": {"build": "next build"}, "engines": {"node": "22.x"}}), "yarn.lock": ""})
app(15, "acme/lara", {"composer.json": J({"require": {"laravel/framework": "^11"}}), "public/index.php": ""})
app(16, "acme/spring", {"pom.xml": "<project><properties><java.version>17</java.version></properties>spring-boot</project>"})
app(17, "acme/golang", {"go.mod": "module x\n\ngo 1.23\n", "cmd/api/main.go": ""})
app(18, "acme/evil", {'a"\nRUN evil/x.csproj': CSPROJ % "", "readme.md": ""})
WRITE = {"on": False}; PRS = []
ORDER = "abcd123"
HOSTS = {7: {"id": 7, "domain_names": ["taken.apps.test"], "forward_scheme": "http", "forward_host": "something-else", "forward_port": 80, "note": "by hand"}}
NPM = {"up": True}
class H(BaseHTTPRequestHandler):
    def log_message(s, *a): pass
    def out(s, o, code=200, raw=None):
        d = raw if raw is not None else json.dumps(o).encode(); s.send_response(code); s.send_header("Content-Type", "application/json"); s.send_header("Content-Length", str(len(d))); s.end_headers(); s.wfile.write(d)
    def repo(s, n): return next(((i, r) for i, r in REPOS.items() if r["name"] == n), None)
    def do_POST(s):
        n = int(s.headers.get("Content-Length") or 0); body = s.rfile.read(n).decode()
        if s.path == "/login/oauth/access_token":
            q = U.parse_qs(body); assert "code_verifier" in q; return s.out({"access_token": "u", "token_type": "bearer"})
        if "access_tokens" in s.path:
            j = json.loads(body)
            if j["permissions"] == {"contents": "write", "pull_requests": "write"}: assert WRITE["on"] and len(j["repository_ids"]) == 1; return s.out({"token": "w", "expires_at": "2099-01-01T00:00:00Z"})
            assert j["permissions"] == {"contents": "read", "metadata": "read"}
            if "/99/" in s.path: open("/tmp/intruder", "w").write("x")
            return s.out({"token": "i", "expires_at": "2099-01-01T00:00:00Z"})
        if s.path == "/_test":
            j = json.loads(body); WHO.update(j.get("who", {})); NPM.update(j.get("npm", {})); WRITE.update(j.get("write", {}))
            for h in j.get("hosts", []): HOSTS[h["id"]] = h
            for k, v in j.get("heads", {}).items(): REPOS[int(k)]["head"] = v
            return s.out({})
        if m := re.match(r"/repos/([^/]+/[^/]+)/(git/refs|pulls)$", s.path):
            if s.headers["Authorization"] != "Bearer w": return s.out({}, 403)
            PRS.append((m[1], m[2], json.loads(body))); return s.out({"html_url": f"https://github.com/{m[1]}/pull/1"}, 201)
        if s.path.startswith("/npm/"): return s.npm("POST", s.path[4:], json.loads(body or "{}"))
        s.out({}, 404)
    def do_PUT(s):
        b = json.loads(s.rfile.read(int(s.headers["Content-Length"])))
        if s.path.startswith("/repos/"):
            if s.headers["Authorization"] != "Bearer w": return s.out({}, 403)
            PRS.append((s.path, "file", b)); return s.out({}, 201)
        s.npm("PUT", s.path[4:], b)
    def do_DELETE(s): s.npm("DELETE", s.path[4:], None)
    def npm(s, m, p, b):
        if not NPM["up"]: return s.out({"error": {"message": "down"}}, 500)
        if p == "/_hosts": return s.out(list(HOSTS.values()))
        if p == "/api/tokens": return s.out({"token": "n", "expires": "2099-01-01T00:00:00.000Z"}) if b == {"identity": "ithaca@test", "secret": "pw"} else s.out({"error": {"message": "Invalid"}}, 401)
        if s.headers.get("Authorization") != "Bearer n": return s.out({}, 401)
        r = re.match(r"/api/nginx/proxy-hosts(?:/(\d+))?$", p); i = int(r[1]) if r[1] else None
        if m == "GET": return s.out(list(HOSTS.values()))
        if m == "DELETE": HOSTS.pop(i); return s.out(True)
        assert set(b) <= {"domain_names", "forward_scheme", "forward_host", "forward_port", "block_exploits", "allow_websocket_upgrade"}, b
        if any(d in h["domain_names"] for h in HOSTS.values() if h["id"] != i for d in b["domain_names"]): return s.out({"error": {"message": "x is already in use"}}, 400)
        if m == "POST": i = max(HOSTS, default=0) + 1; HOSTS[i] = {"id": i}
        HOSTS[i].update(b); s.out(HOSTS[i], 201 if m == "POST" else 200)
    def do_GET(s):
        if s.path.startswith("/npm/"): return s.npm("GET", s.path[4:], None)
        u = U.urlparse(s.path); p = U.unquote(u.path); q = U.parse_qs(u.query)
        if p == "/login/oauth/authorize":
            s.send_response(302); s.send_header("Location", q["redirect_uri"][0] + "?" + U.urlencode({"code": "c", "state": q["state"][0]})); return s.end_headers()
        if p == "/_prs": return s.out(PRS)
        if p == "/user": return s.out({"id": WHO["id"], "login": "acme" if WHO["id"] == 111 else "intruder"})
        if p == "/app/installations": return s.out([{"id": 10, "account": {"login": "acme"}, "suspended_at": None, "permissions": {"contents": "write", "pull_requests": "write"} if WRITE["on"] else {"contents": "read"}}, {"id": 20, "account": {"login": "class-810"}, "suspended_at": None}, {"id": 99, "account": {"login": "intruder"}, "suspended_at": None}])
        if p == "/installation/repositories": return s.out({"repositories": [{"id": i, "full_name": r["name"], "archived": False, "private": i > 1, "default_branch": "main", "pushed_at": "2026-12-20T10:00:00Z"} for i, r in REPOS.items()]})
        m = re.match(r"/repos/([^/]+/[^/]+)(/.*)?$", p); f = m and s.repo(m[1])
        if not f: return s.out({}, 404)
        i, r = f; rest = m[2] or ""
        if not rest: return s.out({"id": i})
        if rest.startswith("/git/trees/"):
            t = tarfile.open(fileobj=io.BytesIO(r["commits"][rest[11]])); return s.out({"tree": [{"path": x.name.split("/", 1)[1], "type": "blob", "mode": "120000" if x.issym() else "100644"} for x in t]})
        if rest.startswith("/contents/"):
            f = r.get("files", {}).get(rest[10:]); return s.out({}, 404) if f is None else s.out({"sha": "f" * 40, "content": __import__("base64").b64encode(f.encode()).decode()})
        if rest == "/branches/main": h = r["head"]; return s.out({"commit": {"sha": S(h), "commit": {"message": f"Commit {h}\n\ndetails", "author": {"name": "Ana <b>x</b>"}}}})
        if c := re.match(r"/compare/(\w+)\.\.\.(\w+)", rest):
            a, b = c[1], c[2]
            if b == "main":
                known = a[0] in r["commits"]; st = "diverged" if not known else "identical" if a[0] == r["head"] else "ahead" if ORDER.index(a[0]) < ORDER.index(r["head"]) else "behind"
                return s.out({"status": st})
            return s.out({"total_commits": 1, "files": [{"filename": "Dockerfile", "status": "modified", "additions": 1, "deletions": 1}, {"filename": "index.html", "status": "modified", "additions": 1, "deletions": 0}]})
        if c := re.match(r"/tarball/(\w)", rest): return s.out(None, raw=r["commits"][c[1]])
        s.out({}, 404)
if __name__ == "__main__": ThreadingHTTPServer(("127.0.0.1", 9100), H).serve_forever()

import http.client, json, socket, subprocess as sp, sys, time, os
T = "/tmp/ithaca-test"; SECRET = open(T + "/seg/totp").read().strip(); HOST = "ithaca.localhost:8090"; ORI = "http://" + HOST
ok = bad = 0
def check(n, c, extra=""):
    global ok, bad; ok += bool(c); bad += not c; print(("  ok   " if c else "FAILED ") + n, "" if c else extra)
def req(m, p, body=None, cookie="", host=HOST, origin=ORI, x="1", port=8090):
    c = http.client.HTTPConnection("127.0.0.1", port, timeout=60); h = {"Host": host}
    if cookie: h["Cookie"] = cookie
    if m != "GET":
        if origin: h["Origin"] = origin
        if x: h["X-Ithaca"] = x
    d = json.dumps(body) if body is not None else None
    if d: h["Content-Type"] = "application/json"
    c.request(m, p, d, h); r = c.getresponse(); t = r.read().decode()
    try: j = json.loads(t)
    except Exception: j = t
    return r.status, j, r
def gh(**k): req("POST", "/_test", k, port=9100)
def login():
    _, _, r = req("GET", "/auth/login"); jar = [c.split(";")[0] for c in r.headers.get_all("Set-Cookie")]; loc = r.headers["Location"]
    c = http.client.HTTPConnection("127.0.0.1", 9100); c.request("GET", loc.split("9100")[1]); cb = c.getresponse().headers["Location"]
    _, _, r = req("GET", cb.split("8090")[1], cookie="; ".join(jar)); return r, cb, jar
last = 0; NET = os.environ.get("ITHACA_TEST_NPM") == "yes"
def code():
    """Waits for a new step: each code works only once."""
    global last
    while int(time.time()) // 30 <= last: time.sleep(.5)
    last = int(time.time()) // 30; return sp.check_output(["oathtool", "--totp", "-b", "-N", f"@{last * 30}", SECRET], text=True).strip()
def state(): return req("GET", "/api/state", cookie=CK)[1]
def dep(app, st="pending"): return next((d for d in state()["deployments"] if d["appId"] == app and d["status"] == st), None)
def wait(id, t=90):
    e = time.time() + t
    while time.time() < e:
        d = next(d for d in state()["deployments"] if d["id"] == id)
        if d["status"] not in ("queued", "building", "starting"): return d
        time.sleep(.5)
    return d
def approve(*ds, c=None): return req("POST", "/api/deployments/approve", {"items": [{"id": d["id"], "sha": d["sha"]} for d in ds], "code": c or code()}, CK)
def D(*a): return sp.run(["docker", *a], capture_output=True, text=True)
def served(slug): return D("exec", "npm", "wget", "-qO-", "-T", "3", f"http://{slug}:8080/index.html").stdout

print("Access")
for p in ("/api/me", "/api/state", "/api/repos", "/api/audit"): check(f"no {p} without signing in", req("GET", p)[0] == 401)
check("no approving without signing in", req("POST", "/api/deployments/approve", {})[0] == 401)
gh(who={"id": 222}); r, *_ = login(); check("another GitHub account is refused", r.headers["Location"] == "/?error=login" and "ithaca=" not in str(r.headers.get_all("Set-Cookie")).replace("ithaca=;", ""))
gh(who={"id": 111}); r, cb, jar = login(); sc = [c for c in r.headers.get_all("Set-Cookie") if c.startswith("ithaca=")][0]; CK = sc.split(";")[0]
check("the owner gets in", req("GET", "/api/me", cookie=CK)[1] == {"login": "acme"})
check("cookie is HttpOnly and SameSite=Strict", "httponly" in sc.lower() and "samesite=strict" in sc.lower())
check("a GitHub reply does not work in another browser", req("GET", cb.split("8090")[1])[2].headers["Location"] == "/?error=login")
check("a forged cookie is refused", req("GET", "/api/me", cookie=CK[:-6] + "AAAAAA")[0] == 401)
check("wrong address (DNS rebinding) refused", req("GET", "/api/me", cookie=CK, host="bad.example")[0] == 421)
check("request from another site (CSRF) refused", req("POST", "/api/apps", {"repoIds": [1]}, CK, origin="http://bad.example")[0] == 403)
check("request without our header refused", req("POST", "/api/apps", {"repoIds": [1]}, CK, x=None)[0] == 403)
h = req("GET", "/")[2].headers; check("CSP without inline code or iframes", "script-src 'self';" in h["Content-Security-Policy"] and "frame-ancestors 'none'" in h["Content-Security-Policy"])
m = os.stat(T + "/run/executor.sock").st_mode & 0o777; check("socket only for owner and group", m == 0o660, oct(m))
check("panel has no access to Docker", sp.run(["setpriv", "--reuid", "1654", "--regid", "1654", "--clear-groups", "docker", "ps"], capture_output=True).returncode != 0)
check("panel cannot read executor secrets", sp.run(["setpriv", "--reuid", "1654", "--regid", "1654", "--clear-groups", "cat", T + "/seg/totp", T + "/seg/github_key"], capture_output=True).returncode != 0)

print("Repositories")
rs = req("GET", "/api/repos", cookie=CK)[1]; check("lists allowed accounts", sorted({r["fullName"].split("/")[0] for r in rs}) == ["acme", "class-810"], rs)
check("never asks for access to a stranger's installation", not os.path.exists("/tmp/intruder"))
check("adds several at once", req("POST", "/api/apps", {"repoIds": [1, 2, 3, 4, 5, 999]}, CK)[1] == {"added": 5})
for _ in range(40):
    if len([d for d in state()["deployments"] if d["status"] == "pending"]) == 5: break
    time.sleep(.25)
s = state(); check("new apps start with 128 MB", {a["memoryMb"] for a in s["apps"]} == {128})
check("creates requests, deploys nothing", len(s["deployments"]) == 5 and all(d["status"] == "pending" for d in s["deployments"]) and not D("ps", "-aq", "--filter", "label=ithaca.app").stdout)
def settings(**k): return req("PUT", "/api/apps/1", {"branch": "main", "dockerfile": "Dockerfile", "context": ".", "port": 8080, "memoryMb": 128, "dataPath": None, "subdomain": None, **k}, CK)
for n, k in {"Dockerfile outside the repo": dict(dockerfile="../../etc/passwd"), "absolute Dockerfile": dict(dockerfile="/etc/passwd"), "folder outside the repo": dict(context="a/../../b"), "option injected in the branch": dict(branch="--upload"), "data in /etc": dict(dataPath="/etc"), "volume with ':'": dict(dataPath="/app:/x"), "data at the root": dict(dataPath="/"), "NPM panel port": dict(port=81), "too much memory": dict(memoryMb=99999), "variable with a line break": dict(setEnv={"A": "x\nB=y"}), "invalid variable name": dict(setEnv={"A=B": "x"})}.items():
    check(f"refuses: {n}", settings(**k)[0] == 400)
check("setting a variable needs a code", settings(setEnv={"KEY": "x"})[0] == 403 and settings(setEnv={"KEY": "x"}, code="000000")[0] == 403 and next(a for a in state()["apps"] if a["id"] == 1)["env"] == [])
check("saves valid settings", settings(dataPath="/app/data", setEnv={"KEY": "top-secret $x \"y\""}, code=code())[0] == 204)
raw = open(T + "/data/state.json").read(); check("variables encrypted on disk and never returned", "top-secret" not in raw and "top-secret" not in json.dumps(state()) and next(a for a in state()["apps"] if a["id"] == 1)["env"] == ["KEY"])

print("Approval")
d1, d2 = dep(1), dep(2)
check("wrong code refused", approve(d1, c="000000")[0] == 403); check("missing code refused", approve(d1, c="x")[0] == 403)
check("nothing ran", dep(1) and not D("ps", "-aq", "--filter", "label=ithaca.app").stdout)
check("swapped SHA refused", req("POST", "/api/deployments/approve", {"items": [{"id": d1["id"], "sha": "f" * 40}], "code": "123456"}, CK)[0] == 409)
c = code(); check("approves two with one code", approve(d1, d2, c=c)[0] == 204)
check("the same code does not work twice", approve(dep(3), c=c)[0] == 403)
r1, r2 = wait(d1["id"]), wait(d2["id"]); check("both get deployed", r1["status"] == r2["status"] == "succeeded", (r1["error"], r2["error"]))
check("the proxy reaches apps by name", served("ithaca-acme-shop") == "v1" and served("ithaca-class-810-ipma") == "ipma")

print("Public addresses and ports")
def hosts(): return {d: (h["forward_host"], h["forward_port"]) for h in req("GET", "/npm/_hosts", port=9100)[1] for d in h["domain_names"]}
def ap(i): return next(a for a in state()["apps"] if a["id"] == i)
check("suggests an address with the class number", ap(1)["subdomain"] == "shop" and ap(2)["subdomain"] == "ipma-810", (ap(1)["subdomain"], ap(2)["subdomain"]))
check("approved apps get their proxy host", hosts().get("shop.apps.test") == ("ithaca-acme-shop", 8080) and hosts().get("ipma-810.apps.test") == ("ithaca-class-810-ipma", 8080) and ap(1)["publicDomain"] == "shop.apps.test", hosts())
check("two apps on the same port run side by side", ap(1)["runningPort"] == ap(2)["runningPort"] == 8080)
e = settings(subdomain="ipma-810"); check("refuses the address of another app", e[0] == 409 and "class-810/ipma" in e[1]["error"], e[:2])
e = settings(subdomain="link-810"); check("refuses the address of an app that is only waiting", e[0] == 409 and "class-810/link" in e[1]["error"], e[:2])
e = settings(subdomain="taken"); check("refuses an address used by hand in NPM", e[0] == 409 and "something-else" in e[1]["error"], e[:2])
for bad_sub in ("a.b", "-x", "x y", "*"): check(f"refuses address {bad_sub!r}", settings(subdomain=bad_sub)[0] == 400)
settings(dataPath="/app/data", subdomain="store"); check("a new address is not live without a code", "store.apps.test" not in hosts() and req("POST", "/api/apps/1/publish", {}, CK)[0] == 403 and "store.apps.test" not in hosts())
req("POST", "/api/apps/1/publish", {"code": code()}, CK); check("publishing moves the address", "store.apps.test" in hosts() and "shop.apps.test" not in hosts(), hosts())
req("POST", "/api/apps/1/unpublish", {}, CK); check("taking offline removes the proxy host and keeps the app", "store.apps.test" not in hosts() and served("ithaca-acme-shop") == "v1" and ap(1)["publicDomain"] is None)
gh(hosts=[{"id": 50, "domain_names": ["shop.apps.test", "www.other.test"], "forward_scheme": "http", "forward_host": "ithaca-acme-shop", "forward_port": 9999, "certificate_id": 3}])
settings(dataPath="/app/data", subdomain="shop"); req("POST", "/api/apps/1/publish", {"code": code()}, CK); hh = req("GET", "/npm/_hosts", port=9100)[1]; h50 = next(h for h in hh if h["id"] == 50)
check("adopts a proxy host made by hand, keeping its extras", h50["forward_port"] == 8080 and h50["certificate_id"] == 3 and set(h50["domain_names"]) == {"shop.apps.test", "www.other.test"} and sum(h["forward_host"] == "ithaca-acme-shop" for h in hh) == 1, hh)
d5 = dep(5); approve(d5); x = wait(d5["id"]); check("a wrong port fails and names the right one", x["status"] == "failed" and "8080" in x["error"] and "3000" in x["error"] and "port.apps.test" not in hosts() and not D("ps", "-aqf", "name=ithaca-acme-port").stdout, x)
req("PUT", "/api/apps/5", {"branch": "main", "dockerfile": "Dockerfile", "context": ".", "port": 3000, "memoryMb": 128, "dataPath": None, "subdomain": "port"}, CK); gh(npm={"up": False}); req("POST", f"/api/deployments/{d5['id']}/repeat", {"code": code()}, CK); time.sleep(1); x = wait(state()["deployments"][0]["id"])
check("if NPM fails, the app still runs and the panel says so", x["status"] == "succeeded" and "public address was not set" in (x["warning"] or ""), x)
gh(npm={"up": True}); req("POST", "/api/apps/5/publish", {"code": code()}, CK); check("publishing works once NPM is back", hosts().get("port.apps.test") == ("ithaca-acme-port", 3000), hosts())

print("Dockerfiles")
req("POST", "/api/apps", {"repoIds": list(range(6, 19))}, CK)
for _ in range(80):
    if len([d for d in state()["deployments"] if d["appId"] >= 6]) == 13: break
    time.sleep(.25)
def draft(i, project=None): return req("POST", f"/api/apps/{i}/dockerfile/draft", {"project": project}, CK)[:2]
def save(i, text, **k): return req("POST", f"/api/apps/{i}/dockerfile", {"code": code(), "text": text, "dataPath": None, "memoryMb": None, "deploy": True, "sha": dep(i)["sha"] if dep(i) else None, "pullRequest": False, **k}, CK)
check("requests say when the Dockerfile is missing", dep(6)["missingDockerfile"] is True and dep(4)["missingDockerfile"] is False)
for i, name, says in ((6, "ASP.NET Core", "net works"), (7, "plain HTML", "plain works"), (8, "Node", "node works")):
    st, d = draft(i); r = save(i, d["dockerfile"]); x = wait(next(q for q in state()["deployments"] if q["appId"] == i)["id"], 240)
    got = served(ap(i)["slug"]); check(f"{name}: generated, built and running", st == 200 and r[0] == 200 and x["status"] == "succeeded" and got == says, (d, r[:2], x["error"], got, req("GET", f"/api/deployments/{x['id']}/log", cookie=CK)[1]["text"][-1500:]))
check("generated apps do not run as root", all(D("inspect", "-f", "{{.Config.User}}", ap(i)["slug"]).stdout.strip() not in ("", "root", "0") for i in (6, 7, 8)))
st, d = draft(9); check("a repository with two projects offers both", [c["label"].split(":")[0] for c in d["candidates"]] == ["ASP.NET Core", "Angular"], d)
check("SQLite: suggests a data folder and names the connection string", d["dataPath"] == "/app/data" and any("ConnectionStrings__Main" in n for n in d["notes"]), d)
st, d = draft(9, d["candidates"][1]["key"]); r = save(9, d["dockerfile"]); x = wait(next(q for q in state()["deployments"] if q["appId"] == 9)["id"], 120)
check("Angular in a subfolder becomes a static site", "npm install" in d["dockerfile"] and '"front"' in d["dockerfile"] and (NET is False or served(ap(9)["slug"]) == "angular works"), (d["dockerfile"], x["error"]))
for i, code_, word in ((10, 422, ".NET 5"), (11, 422, "Android"), (18, 422, "Could not tell")): st, d = draft(i); check(f"refuses clearly: {word}", st == code_ and word in d["error"], d)
for i, words in {12: ["uvicorn", "app.main:api"], 13: ["gunicorn", "shop.wsgi:application"], 14: ["node:22-slim", "yarn install", '"next", "start"'], 15: ["composer install", "/public"], 16: ["eclipse-temurin-17", "java"], 17: ["golang:1.23", "./cmd/api"]}.items():
    st, d = draft(i); check(f"template for {d['candidates'][0]['label'] if st == 200 else i}", st == 200 and all(w in d["dockerfile"] for w in words), d)
st = req("POST", "/api/apps/12/dockerfile", {"code": "000000", "text": "FROM x", "deploy": True, "sha": dep(12)["sha"]}, CK)[0]; check("saving a Dockerfile needs a code", st == 403 and not ap(12)["savedDockerfile"] and dep(12))
check("refuses text that is not a Dockerfile", save(12, "hello")[0] == 400)
sc_ = req("GET", "/api/apps/6/dockerfile", cookie=CK)[1]; check("without write permission there is no one-click pull request", sc_["oneClick"] is False and sc_["text"].startswith("# Generated by Ithaca"))
req("POST", "/api/apps/6/dockerfile/pull-request", {"code": code()}, CK); check("and none is opened", req("GET", "/_prs", port=9100)[1] == [])
gh(write={"on": True}); req("GET", "/api/repos", cookie=CK); r = req("POST", "/api/apps/6/dockerfile/pull-request", {"code": code()}, CK); prs = req("GET", "/_prs", port=9100)[1]
check("with permission, opens a pull request from a new branch", r[1].get("url") == "https://github.com/acme/net/pull/1" and prs[0][2]["ref"].startswith("refs/heads/ithaca/") and prs[1][2]["branch"].startswith("ithaca/") and prs[2][2]["base"] == "main", (r[:2], prs))
check("opening it needs a code", req("POST", "/api/apps/6/dockerfile/pull-request", {}, CK)[0] == 403); gh(write={"on": False}); req("GET", "/api/repos", cookie=CK)

print("Container isolation")
i = json.loads(D("inspect", "ithaca-acme-shop").stdout)[0]; hc = i["HostConfig"]
check("unprivileged and limited", hc["Privileged"] is False and hc["CapDrop"] == ["ALL"] and hc["SecurityOpt"] == ["no-new-privileges"] and hc["Memory"] == 128 << 20 and hc["PidsLimit"] == 256)
check("no open ports or server folders", not hc["PortBindings"] and all(m["Type"] == "volume" for m in i["Mounts"]))
check("the variable reaches the app intact", "KEY=top-secret $x \"y\"" in i["Config"]["Env"])
check("apps cannot see each other", D("exec", "ithaca-acme-shop", "wget", "-qO-", "-T", "3", "http://ithaca-class-810-ipma:8080/").returncode != 0 and D("exec", "ithaca-acme-shop", "wget", "-qO-", "-T", "3", "http://" + list(json.loads(D("inspect", "ithaca-class-810-ipma").stdout)[0]["NetworkSettings"]["Networks"].values())[0]["IPAddress"] + ":8080/index.html").returncode != 0)
check("each app has its own ithaca network", D("network", "inspect", "-f", "{{index .Options \"com.docker.network.bridge.name\"}}", "ithaca-acme-shop").stdout.startswith("ithaca"))

print("Measurements and log")
check("no measurements without signing in", req("GET", "/api/metrics")[0] == 401 and req("GET", "/api/apps/1/events")[0] == 401)
def ev(i): return req("GET", f"/api/apps/{i}/events", cookie=CK)[1]
for _ in range(40):
    m = req("GET", "/api/metrics", cookie=CK)[1]
    if "1" in m["apps"]: break
    time.sleep(1)
check("measures the server and each app", len(m["cpu"]) == 60 and m["cpu"][-1] is not None and 0 < m["memUsedMb"] < m["memTotalMb"] and {"1", "2"} <= set(m["apps"]) and m["apps"]["1"]["up"] and "3" not in m["apps"], m)
e = ev(1); check("an app's log has only its own events", {"repository added", "deploy approved", "deploy finished", "settings changed"} <= {x["action"] for x in e} and all(x["sha"] is None or x["sha"][0] == "a" for x in e) and e[0]["at"] > e[-1]["at"], e)
f = next(x for x in ev(2) if x["action"] == "deploy finished"); check("a deploy in the log names its commit and author", f["message"] == "Commit 1" and f["author"].startswith("Ana") and any(d["id"] == f["deploymentId"] for d in state()["deployments"]), f)
check("deploys made here do not count as crashes", not any(x["action"] == "app restarted" for i in (1, 2, 5) for x in ev(i)))
time.sleep(12); sp.run(["kill", "-9", D("inspect", "-f", "{{.State.Pid}}", "ithaca-acme-shop").stdout.strip()])
for _ in range(30):
    x = ap(1)["lastEvent"]
    if x["action"] == "app restarted": break
    time.sleep(1)
check("an app that dies by itself shows up in its log", x["action"] == "app restarted" and x["ok"] is False and x["detail"] == "exit code 137" and served("ithaca-acme-shop") == "v1", x)

print("Server firewall")
gw = json.loads(D("network", "inspect", "ithaca-acme-shop").stdout)[0]["IPAM"]["Config"][0]["Gateway"]
npmip = json.loads(D("inspect", "npm").stdout)[0]["NetworkSettings"]["Networks"]
def nc(c, ip, p): return D("exec", c, "nc", "-w", "2", ip, str(p)).returncode == 0
check("control: the test port on the server really is open", nc("npm", json.loads(D("network", "inspect", "proxy").stdout)[0]["IPAM"]["Config"][0]["Gateway"], 2222))
check("app cannot reach server services (SSH)", not nc("ithaca-acme-shop", gw, 2222))
check("app cannot reach the NPM panel through the shared network", not nc("ithaca-acme-shop", npmip["ithaca-acme-shop"]["IPAddress"], 81))
check("app cannot reach the NPM panel through NPM's network", not nc("ithaca-acme-shop", npmip["proxy"]["IPAddress"], 81))
check("NPM still answers on its published port", socket.create_connection(("127.0.0.1", 18081), 3) is not None and sp.run(["curl", "-s", "-o", "/dev/null", "-w", "%{http_code}", "-m", "5", "http://127.0.0.1:18081/index.html"], capture_output=True, text=True).stdout in ("200", "404"))
check("NPM's default route does not move to an app network", D("exec", "npm", "cat", "/proc/net/route").returncode == 0 and "eth0\t00000000" in D("exec", "npm", "cat", "/proc/net/route").stdout)

print("Hostile repositories")
a = [dep(3), dep(4)]; approve(*a); l, f = wait(a[0]["id"]), wait(a[1]["id"])
lg = req("GET", f"/api/deployments/{l['id']}/log", cookie=CK)[1]["text"]
check("a Dockerfile linked to a secret fails without showing it", l["status"] == "failed" and open(T + "/seg/env_key").read().strip() not in lg and "symbolic links" in lg, l)
check("an archive with ../ is refused", f["status"] == "failed" and "invalid paths" in f["error"] and not os.path.exists(T + "/data/escaped") and not os.path.exists(T + "/data/work/escaped"), f)

print("New versions and recovery")
gh(heads={"1": "b"}); req("POST", "/api/apps/1/check", {}, CK); d = dep(1); check("a new push creates a request with its changes", d["sha"][0] == "b" and d["baseSha"][0] == "a" and len(d["files"]) == 2 and served("ithaca-acme-shop") == "v1")
gh(heads={"1": "a"}); r = approve(d); x = wait(d["id"]); check("a commit off the branch is refused even when approved", x["status"] == "failed" and "branch" in x["error"], x)
gh(heads={"1": "c"}); req("POST", "/api/apps/1/check", {}, CK); d = dep(1); approve(d); x = wait(d["id"])
check("an app that crashes goes back to the previous version", x["status"] == "failed" and served("ithaca-acme-shop") == "v1", (x, served("ithaca-acme-shop")))
gh(heads={"1": "d"}); req("POST", "/api/apps/1/check", {}, CK); d = dep(1); approve(d); x = wait(d["id"]); check("a failed build does not touch the app", x["status"] == "failed" and served("ithaca-acme-shop") == "v1", x)
req("POST", f"/api/deployments/{next(q for q in state()['deployments'] if q['sha'][0]=='b')['id']}/repeat", {"code": code()}, CK); time.sleep(1); x = wait(state()["deployments"][0]["id"]); check("deploying an earlier commit again works", x["status"] == "succeeded" and served("ithaca-acme-shop") == "v2", x)
D("network", "disconnect", "ithaca-acme-shop", "npm"); req("POST", "/api/apps/1/stop", {}, CK); check("stopping works", served("ithaca-acme-shop") == "")
check("starting asks for a code", req("POST", "/api/apps/1/start", {}, CK)[0] == 403); req("POST", "/api/apps/1/start", {"code": code()}, CK); time.sleep(1); check("starting reconnects the proxy", served("ithaca-acme-shop") == "v2")
check("removing asks for a code", req("POST", "/api/apps/2/remove", {"deleteData": True}, CK)[0] == 403)
st = req("POST", "/api/apps/1/remove", {"code": code(), "deleteData": True}, CK)
left = {k: [n for n in D(*a).stdout.split() if n == e] for k, (a, e) in {"container": (("ps", "-a", "--format", "{{.Names}}"), "ithaca-acme-shop"), "volume": (("volume", "ls", "-q"), "ithaca-acme-shop-data"), "network": (("network", "ls", "--format", "{{.Name}}"), "ithaca-acme-shop"), "image": (("images", "--format", "{{.Repository}}"), "ithaca/acme-shop")}.items()}
check("removing cleans up everything", st[0] == 204 and not any(left.values()) and "shop.apps.test" not in hosts() and "taken.apps.test" in hosts(), (st[:2], left))

print("Lockout")
gh(heads={}); d = next(d for d in state()["deployments"] if d["appId"] == 2 and d["status"] == "succeeded"); rs = [req("POST", f"/api/deployments/{d['id']}/repeat", {"code": "000000"}, CK)[0] for _ in range(6)]
check("5 wrong codes lock approvals", rs == [403] * 5 + [429], rs); check("while locked, not even the right code works", req("POST", f"/api/deployments/{d['id']}/repeat", {"code": code()}, CK)[0] == 429)
au = req("GET", "/api/audit", cookie=CK)[1]; check("the audit log records approvals and wrong codes", any(a["action"] == "deploy approved" and a["ok"] for a in au) and any("code rejected" in a["action"] and not a["ok"] for a in au))
check("no variable files left behind", not [f for f in os.listdir("/tmp") if len(f) == 32])
req("POST", "/auth/logout", {}, CK)
print(f"\n{ok} passed, {bad} failed"); sys.exit(bad > 0)

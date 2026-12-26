<img src="docs/logo.svg" alt="" width="96">

# Ithaca

**Nothing enters this harbour without your permission.**

Ithaca deploys your GitHub repositories to your own server with Docker. A push never deploys anything by itself: it creates a **request**, and it only runs after you let that exact commit in, with a code from your authenticator app.

![The harbour: each running app is a ship, and the amber one asks to enter](docs/screenshot.png)

- **You decide every deploy.** One GitHub account, one code per approval, exact commits only.
- **Finds or writes the Dockerfile.** Templates for .NET, Node, Python, PHP, Java, Go and static sites. No AI and no outside service.
- **Publishes for you.** Creates the proxy hosts in [Nginx Proxy Manager](https://nginxproxymanager.com), if you want.
- **Shows what is happening.** CPU and memory of the server and of each app, and a log per app.
- **By night or by day.** A button switches between the dark and the light harbour. The scene stays still if your system asks for less motion.
- **Goes back by itself.** If a new version crashes or does not answer, the previous one returns.

Named after the island Odysseus spent ten years trying to reach. Suitors do not get in without the owner.

## Requirements
- A Linux server with systemd, iptables, Docker 28 or newer and Docker Compose. 2 GB of memory is enough for small apps.
- A server that holds **nothing else of value**. Ithaca controls Docker, which equals root on that machine. See [SECURITY.md](SECURITY.md).
- Nginx Proxy Manager in a container on the same server, if your apps need public addresses.

## Install

### 1. Choose the panel's address
Everyone who can open the panel can try to sign in, so keep it off the internet.

| How you reach it | Panel address | Listen on |
|---|---|---|
| SSH tunnel: `ssh -L 8090:localhost:8090 you@server` | `http://localhost:8090` | `127.0.0.1` |
| Your LAN or VPN | `http://<private IP>:8090`, or a name that points there | the server's private IP |
| A private reverse proxy with HTTPS | `https://ithaca.example.com` | the IP the proxy connects to |

Docker opens ports **past ufw**. If you listen on every interface (`0.0.0.0`), block port 8090 in a firewall outside the server. Never add the panel to a public proxy.

### 2. Create the GitHub App
GitHub → Settings → Developer settings → GitHub Apps → **New GitHub App**

| Field | Value |
|---|---|
| Name | anything, unique on GitHub |
| Homepage URL | the panel's address |
| Callback URL | the panel's address followed by `/auth/callback` |
| Webhook → Active | **off** |
| Repository permissions → Contents | **Read-only** (Metadata is included) |
| Where can this be installed | **Any account** if you deploy from organisations, otherwise *Only on this account* |

Grant nothing else. Then copy the **Client ID**, generate a **client secret** and a **private key** (`.pem`), and use **Install App** on your account and on each organisation.

"Any account" lets strangers install the app on their own accounts. That is harmless: Ithaca ignores every account that is not on your list.

### 3. Create the Nginx Proxy Manager user (optional)
For automatic publishing. In NPM: Users → Add User. Not an administrator, no two-factor login. In its permissions:

| Permission | Value |
|---|---|
| Item visibility | **All items** |
| Proxy Hosts | **Manage** |
| Everything else | Hidden |

Sign in once with it if NPM asks for a password change. The NPM container must be called `npm` and be on a Docker network called `proxy`. For other names, set `PROXY_CONTAINER`, `PROXY_NETWORK` and `NPM_URL` in `.env`.

HTTPS for your apps is up to what is in front of NPM (Cloudflare, for example) or to a wildcard certificate you add there.

### 4. Install on the server
    sudo apt install -y git qrencode iptables curl openssl
    git clone <this repository> ithaca && cd ithaca
    sudo ./install.sh

The installer asks for what it needs and shows a QR code for your authenticator app.

## Use
1. **Add repositories** and pick the ones you want.
2. Open an app and check its **Settings**: port, Dockerfile, memory (128 MB to start with) and public address.
3. **Let it in** with your code, one app or several at once.

Each repository needs a `Dockerfile`, its own or one saved in Ithaca. Submodules, Git LFS and symbolic links are not supported. To keep data between deploys (SQLite, uploads), set the **data folder**; the container's user must be able to write to it.

Apps can reach the internet but not private networks, so a database on your LAN is out of reach on purpose.

### Dockerfiles
If a repository has no Dockerfile, its request shows **Create Dockerfile**; later, open the app and choose **Dockerfile**. Ithaca reads a few project files on GitHub, detects the project and fills in a template you can edit. No AI and no outside service is involved.

| Detected by | Template |
|---|---|
| `.csproj` (Web SDK, .NET 5+) | ASP.NET Core or Blazor WebAssembly |
| `package.json` | Next.js, Nuxt, NestJS, Angular, React, Vue, other static sites, Node servers |
| `requirements.txt`, `pyproject.toml`, `manage.py` | FastAPI, Flask, Django, Streamlit |
| `composer.json`, `index.php` | PHP with Apache, Laravel |
| `pom.xml`, `build.gradle` | Java |
| `go.mod` | Go |
| `index.html` alone | plain HTML |

The Dockerfile is saved in Ithaca and used instead of the one in the repository. Saving asks for your code, which can approve the newest commit at the same time.

**Pull request (optional).** By default, Ithaca opens GitHub's editor with the file filled in: commit it to a new branch and create the pull request there. For one click, give the GitHub App **Contents: Read and write** and **Pull requests: Read and write**, and accept the change on each account where it is installed. The price: whoever takes over the server could then write to those repositories. Once the pull request is merged unchanged, Ithaca goes back to the repository's Dockerfile by itself.

### Ports
No app opens a port on the server. Each one runs in its own network and is found by container name, so any number of apps can use 8080 without clashing. Two checks cover what can go wrong:
- **Wrong port:** a deploy only succeeds if something answers on the configured port. Otherwise the previous version comes back.
- **Same address:** a public address already used by another app (running, queued or waiting) or by another proxy host in NPM is refused.

### Public addresses
One level under your domain, e.g. `shop.example.com`, because Cloudflare's free certificate does not cover deeper levels. Leave the address empty to keep an app private. **Take offline** removes the address and leaves the app running.

## Maintenance
| | |
|---|---|
| Update | `git pull && sudo ./install.sh` (keys and data are kept) |
| See errors | `sudo docker compose logs --tail 50` |
| Stop Ithaca | `sudo docker compose down` (apps keep running) |
| Allow another account's repositories | edit `GITHUB_OWNERS` in `.env`, then `sudo docker compose up -d` |
| Allow more memory per app | set `MAX_APP_MEMORY_MB` in `.env`, then `sudo docker compose up -d` |
| Change the domain or NPM login | `sudo rm secrets/npm_login && sudo ./install.sh` |
| End all sessions | `sudo docker compose restart panel` |
| Lost authenticator | `sudo rm secrets/totp && sudo ./install.sh` |
| Back up | the `secrets/` folder, `.env` and the `ithaca_data` volume |

## Development
| Folder | What it is |
|---|---|
| `src/executor` | ASP.NET Core service that controls Docker. No NuGet packages |
| `src/web` | ASP.NET Core service with the sign-in. No NuGet packages |
| `src/panel` | Angular panel, served by `src/web` |
| `tests` | end-to-end tests with real Docker and a simulated GitHub and NPM |

Build the panel with `npm ci && npx ng build` in `src/panel`, then run `ITHACA_TESTS=yes tests/run.sh`. **Never run the tests on a server in use:** they delete containers. They need `busybox`, `oathtool` and the .NET 10 SDK, and take about 15 minutes, because each authenticator code only works once.

## License
[MIT](LICENSE)

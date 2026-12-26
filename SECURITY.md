# Security

## Reporting a problem
Please do not open a public issue. Use **Security → Report a vulnerability** in this repository, which only the maintainer can read. Say which version you use (it is at the bottom of the panel) and how to reproduce the problem. Never include your own secrets or logs with tokens.

## How it is built
| Part | Can | Cannot |
|---|---|---|
| **Panel** | sign you in, show pages, pass requests on | use Docker, read keys, codes or variables |
| **Executor** | control Docker, talk to GitHub and Nginx Proxy Manager | be reached over the network: it only listens on a Unix socket |

The executor does not trust the panel. It validates every value again and checks the authenticator code itself.

- **One account,** matched by GitHub's numeric ID, not by username.
- **A code for everything that runs code or opens an address:** letting a commit in, deploying again, starting, publishing, removing, saving a Dockerfile and setting variables. A code works once, and 5 wrong ones lock approvals for 15 minutes.
- **Exact commit.** The approval names a full commit hash, which must still be on the branch.
- **Apps** run without extra privileges, with limits on memory, CPU and processes, no server folders, no open ports and one network each.
- **Firewall rules** stop apps and builds from reaching the server itself, private networks and the Nginx Proxy Manager panel.
- **Variables** are encrypted on disk (AES-256-GCM) and never sent back to the browser.
- **Archives** from GitHub are extracted without symbolic links or paths outside their folder.
- **Pages** have a strict Content Security Policy, answer only on the configured address and refuse requests from other sites.

## What it does not protect you from
- **Letting an app in is trusting it.** An approved commit runs on your server with internet access. Read the changes first.
- **The executor controls Docker, which equals root on that server.** Builds run in a privileged BuildKit container. Use a machine that holds nothing else of value, separated from your other machines by a firewall outside it.
- **A stolen session without your code** can still read app output, stop apps, take them offline and change settings that are not variables. Sessions last 8 hours.
- **Plain HTTP** exposes your session to anyone on the same network. Use HTTPS, an SSH tunnel or a VPN.
- There is **no disk limit** per app.
- The firewall rules cover **IPv4**. If you turned on IPv6 in Docker, add equal rules for it.
- Base images are chosen by tag, so an update can bring in newer ones.

## Your secrets
They live in `secrets/` and `.env`, which git ignores. Anyone who copies them can act as your GitHub App and approve deploys. If they leak: create a new client secret and private key on GitHub, delete the old ones, remove the matching files in `secrets/` (also `secrets/totp`) and run `install.sh` again.

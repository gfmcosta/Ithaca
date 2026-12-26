#!/bin/bash
# Installs or updates Ithaca. Run it on the server: sudo ./install.sh
set -euo pipefail
cd "$(dirname "$(readlink -f "$0")")"
[ "$(id -u)" = 0 ] || { echo "Run it with sudo."; exit 1; }
for c in docker curl openssl iptables; do command -v $c >/dev/null || { echo "Missing program: $c"; exit 1; }; done
docker inspect npm >/dev/null 2>&1 || echo "Warning: no container named 'npm'. Apps are linked to it once it exists."
echo "Ithaca $(cat VERSION)"

if [ ! -f .env ]; then
  echo "The address you will type in the browser. It must match the GitHub App (see README)."
  read -rp "Panel address [http://localhost:8090]: " URL; URL=${URL:-http://localhost:8090}; URL=${URL%/}
  [[ $URL =~ ^https?://[A-Za-z0-9.-]+(:[0-9]+)?$ ]] || { echo "Invalid address. Example: https://ithaca.example.com"; exit 1; }
  echo; echo "Who can connect to port 8090: 127.0.0.1 is only this machine (SSH tunnel or a proxy here)."
  echo "Use the IP of a private interface (LAN or VPN) to reach it from there. Never a public one."
  read -rp "Listen on [127.0.0.1]: " BIND; BIND=${BIND:-127.0.0.1}
  [[ $BIND =~ ^[0-9]{1,3}(\.[0-9]{1,3}){3}$ ]] || { echo "Invalid IPv4 address."; exit 1; }
  if [ "$BIND" = 0.0.0.0 ]; then echo "Warning: that is every interface, and Docker ports bypass ufw. Make sure an outside firewall blocks port 8090."; fi
  read -rp "Your GitHub username: " USERNAME
  [[ $USERNAME =~ ^[A-Za-z0-9-]+$ ]] || { echo "Invalid username."; exit 1; }
  ID=$(curl -fsS "https://api.github.com/users/$USERNAME" | grep -m1 -oE '"id": *[0-9]+' | grep -oE '[0-9]+') || { echo "User not found."; exit 1; }
  echo "Account with access: $USERNAME (ID $ID)"
  read -rp "Accounts with repositories, separated by commas [$USERNAME]: " OWNERS; OWNERS=${OWNERS:-$USERNAME}; OWNERS=${OWNERS// /}
  [[ $OWNERS =~ ^[A-Za-z0-9,-]+$ ]] || { echo "Invalid list of accounts."; exit 1; }
  read -rp "GitHub App Client ID: " CID; [[ $CID =~ ^[A-Za-z0-9.]+$ ]] || { echo "Invalid Client ID."; exit 1; }
  umask 077
  cat > .env <<CFG
PUBLIC_URL=$URL
PANEL_BIND=$BIND
ALLOWED_GITHUB_ID=$ID
GITHUB_OWNERS=$OWNERS
GITHUB_CLIENT_ID=$CID
DOCKER_GID=$(stat -c %g /var/run/docker.sock)
CFG
fi
umask 077; mkdir -p secrets; chmod 711 secrets
if [ ! -s secrets/github_client_secret ]; then read -rsp "GitHub App client secret (nothing shows as you paste): " X; echo; [ -n "$X" ] || { echo "It cannot be empty."; exit 1; }; printf %s "$X" > secrets/github_client_secret; unset X; fi
if [ ! -s secrets/github_key ]; then
  read -rep "Full path to the GitHub App .pem file: " PEM; PEM=${PEM/#\~/$(getent passwd "${SUDO_USER:-root}" | cut -d: -f6)}
  [ -f "$PEM" ] || { echo "File not found: ${PEM:-(empty)}"; exit 1; }
  openssl pkey -in "$PEM" -noout 2>/dev/null || { echo "That file is not a valid key."; exit 1; }
  cp "$PEM" secrets/github_key; echo "Key copied. Once everything works, delete $PEM."
fi

# Automatic publishing. To set it up again: sudo rm secrets/npm_login && sudo ./install.sh
if [ ! -e secrets/npm_login ]; then
  echo; echo "Automatic publishing: Ithaca can create the proxy hosts in Nginx Proxy Manager for you."
  echo "It needs its own NPM user. Leave the domain empty to skip this."
  read -rp "Domain for your apps (e.g. example.com): " DOMAIN; DOMAIN=${DOMAIN,,}
  : > secrets/npm_login
  if [ -n "$DOMAIN" ]; then
    [[ $DOMAIN =~ ^[a-z0-9-]+(\.[a-z0-9-]+)+$ ]] || { rm secrets/npm_login; echo "Invalid domain."; exit 1; }
    read -rp "E-mail of the NPM user for Ithaca: " MAIL; read -rsp "Its password (nothing shows): " PASS; echo
    if [ -z "$MAIL" ] || [ -z "$PASS" ]; then rm secrets/npm_login; echo "E-mail and password cannot be empty."; exit 1; fi
    printf '%s\n%s\n' "$MAIL" "$PASS" > secrets/npm_login; unset PASS
    sed -i '/^BASE_DOMAIN=/d' .env; echo "BASE_DOMAIN=$DOMAIN" >> .env
  fi
fi

[ -s secrets/env_key ] || openssl rand -hex 32 > secrets/env_key
NEW=0; [ -s secrets/totp ] || { head -c 20 /dev/urandom | base32 > secrets/totp; NEW=1; }
chown 1655 secrets/{github_key,totp,env_key,npm_login}; chown 1654 secrets/github_client_secret; chmod 400 secrets/*

install -m 755 firewall.sh /usr/local/sbin/ithaca-firewall
cat > /etc/systemd/system/ithaca-firewall.service <<'U'
[Unit]
Description=Isolates Ithaca apps from the rest of the server
After=docker.service
PartOf=docker.service
[Service]
Type=oneshot
RemainAfterExit=yes
ExecStart=/usr/local/sbin/ithaca-firewall
[Install]
WantedBy=multi-user.target docker.service
U
systemctl daemon-reload; systemctl enable ithaca-firewall; systemctl restart ithaca-firewall

docker volume inspect ithaca_data >/dev/null 2>&1 || docker volume create ithaca_data >/dev/null
PROXY=$(grep -s ^PROXY_NETWORK= .env | cut -d= -f2- || true); PROXY=${PROXY:-proxy}
docker network inspect "$PROXY" >/dev/null 2>&1 || docker network create "$PROXY" >/dev/null

# One build at a time, to fit in a small server's memory. The running version only stops after both succeed.
docker compose build executor && docker compose build panel
docker compose down --remove-orphans
docker compose up -d

if [ $NEW = 1 ]; then
  S=$(tr -d '=\n' < secrets/totp); URI="otpauth://totp/Ithaca:$(hostname -s)?secret=$S&issuer=Ithaca"
  echo; echo "Add this account to your authenticator app (Google Authenticator, Aegis, 1Password...):"
  if command -v qrencode >/dev/null; then qrencode -t ANSIUTF8 "$URI"; fi
  echo "Key: $S"; echo "It authorises deploys: do not store it on GitHub or send it to anyone."
fi
echo; echo "Done. Panel: $(grep ^PUBLIC_URL .env | cut -d= -f2-)"

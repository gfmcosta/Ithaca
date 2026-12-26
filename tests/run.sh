#!/bin/bash
# End-to-end tests. Do NOT run on a server in use: deletes every Ithaca container and the npm container.
[ "$ITHACA_TESTS" = yes ] || { echo "This deletes containers. Development only: ITHACA_TESTS=yes $0"; exit 1; }
cd "$(dirname "$0")/.." && set -e
T=/tmp/ithaca-test; pkill -f Ithaca.Executor.dll || true; pkill -f Ithaca.Web.dll || true; pkill -f fake_github || true; pkill -f 'http.server 2222' || true
docker ps -aq --filter label=ithaca.managed=1 | xargs -r docker rm -f >/dev/null; docker rm -f npm >/dev/null 2>&1 || true
docker network ls -q --filter label=ithaca.managed=1 | xargs -r docker network rm >/dev/null
rm -rf $T /tmp/intruder; mkdir -p $T/{seg,data,run,img/bin,img/www,web}
openssl genrsa -out $T/seg/github_key 2048 2>/dev/null; openssl rand -hex 32 > $T/seg/env_key; echo secret > $T/seg/github_client_secret; head -c20 /dev/urandom | base32 > $T/seg/totp; printf 'ithaca@test\npw\n' > $T/seg/npm_login
cp "$(which busybox)" $T/img/bin/; for c in sh httpd wget false env cat id touch ls sleep nc ping; do ln -s busybox $T/img/bin/$c; done
printf '#!/bin/sh\nexec nc -w 2 "$3" "$4" </dev/null\n' > $T/img/bin/bash; chmod +x $T/img/bin/bash # stands in for bash in the real NPM image
tar -C $T/img -c . | docker import -c 'ENV PATH=/bin' - base-test >/dev/null
# The Dockerfile tests need local images tagged like the real bases (dotnet sdk/aspnet 8.0, node 24-slim, nginx-unprivileged).
docker network inspect proxy >/dev/null 2>&1 || docker network create proxy >/dev/null
mkdir -p $T/pub; docker run -d --name npm --network proxy -p 127.0.0.1:18081:81 base-test httpd -f -p 81 -h / >/dev/null
sh firewall.sh; (cd $T/pub; python3 -m http.server 2222 --bind 0.0.0.0 >/dev/null 2>&1 &)
dotnet publish -v q -o $T/exec src/executor >/dev/null; dotnet publish -v q -o $T/web src/web >/dev/null; mkdir -p $T/web/wwwroot; cp -r src/panel/dist/. $T/web/wwwroot/
DG=$(stat -c %g /var/run/docker.sock); getent group 1654 >/dev/null || groupadd -g 1654 ithacaweb
chown -R 1655:1654 $T/data $T/run; chmod 2750 $T/run; chown 1655 $T/seg/*; chown 1654 $T/seg/github_client_secret; chmod 400 $T/seg/*
python3 tests/fake_github.py > $T/github.log 2>&1 &
export NO_PROXY=127.0.0.1,localhost ITHACA_SECRETS=$T/seg ITHACA_SOCKET=$T/run/executor.sock GITHUB_API=http://127.0.0.1:9100 GITHUB_WEB=http://127.0.0.1:9100 GITHUB_CLIENT_ID=Iv1 NPM_URL=http://127.0.0.1:9100/npm BASE_DOMAIN=apps.test PORT_WAIT_SECONDS=6 GITHUB_OWNERS=acme,class-810 ALLOWED_GITHUB_ID=111 PUBLIC_URL=http://ithaca.localhost:8090
(cd $T/exec; HOME=$T/data ITHACA_DATA=$T/data BUILDER=default POLL_SECONDS=3600 OBSERVE_SECONDS=4 setpriv --reuid 1655 --regid 1654 --groups $DG dotnet Ithaca.Executor.dll > $T/exec.log 2>&1 &)
(cd $T/web; ASPNETCORE_URLS=http://127.0.0.1:8090 HOME=/tmp setpriv --reuid 1654 --regid 1654 --clear-groups dotnet Ithaca.Web.dll > $T/web.log 2>&1 &)
sleep 5; [ "$1" = start-only ] || python3 tests/tests.py

#!/bin/sh
# Deployed apps and builds can reach the internet, but not this server (SSH), private networks,
# the Nginx Proxy Manager panel or other containers.
set -e
modprobe br_netfilter 2>/dev/null || true
sysctl -qw net.bridge.bridge-nf-call-iptables=1 2>/dev/null || true
rule() { chain=$1; shift; iptables -C "$chain" "$@" 2>/dev/null || iptables -A "$chain" "$@"; }
for c in ITHACA-IN ITHACA-FWD; do iptables -N $c 2>/dev/null || iptables -F $c; done
rule ITHACA-IN -m conntrack --ctstate ESTABLISHED,RELATED -j RETURN
rule ITHACA-IN -j DROP
rule ITHACA-FWD -m conntrack --ctstate ESTABLISHED,RELATED -j RETURN
rule ITHACA-FWD -o ithaca+ -p tcp --dport 81 -j DROP
rule ITHACA-FWD -o ithaca+ -j RETURN
for net in 10.0.0.0/8 172.16.0.0/12 192.168.0.0/16 100.64.0.0/10 169.254.0.0/16; do rule ITHACA-FWD -d $net -j DROP; done
iptables -N DOCKER-USER 2>/dev/null || true
iptables -C INPUT -i ithaca+ -j ITHACA-IN 2>/dev/null || iptables -I INPUT -i ithaca+ -j ITHACA-IN
iptables -C DOCKER-USER -i ithaca+ -j ITHACA-FWD 2>/dev/null || iptables -I DOCKER-USER -i ithaca+ -j ITHACA-FWD

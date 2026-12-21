#!/usr/bin/env bash
# Runs the release gate on this machine against a throwaway regtest stack, without Coinsnap's dev host:
#   - bitcoind, NBXplorer, Postgres and two LND nodes from BTCPay's own test docker-compose file;
#   - fake_lnurl.py standing in for the Coinsnap LNURL host, minting on the merchant LND;
#   - the customer LND as the gate's payer.
# The gate itself runs in a Linux .NET SDK container on the Docker host's network, with the Docker socket
# mounted so it can start its fault proxy. The repository is mounted at the same path it has here, because
# the fault proxy's volumes are resolved by the Docker daemon: keep the checkout under a path Docker shares.
#
# What this proves: the plugin against a LUD-06/LUD-21 server that behaves as Coinsnap documents it. It does
# not prove anything about Coinsnap's real server; run the gate against the real regtest host for that.
# The dev host name is <ip>.sslip.io, so DNS needs internet access.
#
# Usage: run-local.sh [up | test [dotnet-test-filter] | down]     (default: up, then test)
set -euo pipefail

HERE=$(cd "$(dirname "$0")" && pwd)
ROOT=$(cd "$HERE/../../.." && pwd)
GATE="$ROOT/tests/BTCPayServer.Plugins.Coinsnap.ReleaseGate"
STATE="$ROOT/artifacts/gate-local"
PROJECT=coinsnapgate
COMPOSE=(docker compose -p "$PROJECT" -f "$ROOT/submodules/btcpayserver/BTCPayServer.Tests/docker-compose.yml")
LNURL=coinsnap-gate-lnurl
RUNNER=coinsnap-gate-runner
MERCHANT_LND=http://127.0.0.1:35531
CUSTOMER_LND=http://127.0.0.1:35532

btc() {
    docker exec "${PROJECT}-bitcoind-1" bitcoin-cli -regtest -rpcport=43782 \
        -rpcuser=ceiwHEbqWI83 -rpcpassword=DwubwWsoo3 "$@"
}
json() { python3 -c "import sys,json; print(json.load(sys.stdin)$1)"; }
synced() { curl -s "$1/v1/getinfo" | grep -q '"synced_to_chain":true'; }

up() {
    mkdir -p "$STATE/certs"
    "${COMPOSE[@]}" up -d bitcoind postgres nbxplorer merchant_lnd customer_lnd

    # The fake host sits on Docker's default bridge, which both the gate (host network) and the fault proxy
    # (default bridge) can reach, and on the compose network to reach the merchant LND.
    # A host left over from another checkout serves that checkout's certificate: start a fresh one.
    if docker inspect "$LNURL" >/dev/null 2>&1 &&
        [[ $(docker inspect -f '{{range .Mounts}}{{if eq .Destination "/certs"}}{{.Source}}{{end}}{{end}}' "$LNURL") != "$STATE/certs" ]]; then
        docker rm -f "$LNURL" >/dev/null
    fi
    if ! docker inspect "$LNURL" >/dev/null 2>&1; then
        docker run -d --name "$LNURL" -v "$HERE/fake_lnurl.py:/fake.py:ro" -v "$STATE/certs:/certs:ro" \
            python:3.12.7-alpine3.20 sleep infinity >/dev/null
        docker network connect "${PROJECT}_default" "$LNURL"
    fi
    local ip host
    ip=$(docker inspect -f '{{.NetworkSettings.Networks.bridge.IPAddress}}' "$LNURL")
    host="ln-${ip//./-}.sslip.io"
    echo "$host" > "$STATE/devhost"

    if [[ ! -f "$STATE/certs/leaf.pem" ]] || ! openssl x509 -in "$STATE/certs/leaf.pem" -noout -checkhost "$host" | grep -q "does match"; then
        local c="$STATE/certs"
        openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:2048 -out "$c/ca.key" 2>/dev/null
        openssl req -x509 -new -key "$c/ca.key" -days 30 -subj "/CN=Coinsnap local regtest host CA" -out "$c/ca.crt" \
            -addext "basicConstraints=critical,CA:TRUE,pathlen:0" -addext "keyUsage=critical,keyCertSign,cRLSign" \
            -addext "nameConstraints=critical,permitted;DNS:$host"
        openssl genpkey -algorithm RSA -pkeyopt rsa_keygen_bits:2048 -out "$c/leaf.key" 2>/dev/null
        openssl req -new -key "$c/leaf.key" -subj "/CN=$host" -out "$c/leaf.csr"
        printf 'subjectAltName=DNS:%s\nbasicConstraints=critical,CA:FALSE\nkeyUsage=critical,digitalSignature,keyEncipherment\nextendedKeyUsage=serverAuth\n' \
            "$host" > "$c/leaf.ext"
        openssl x509 -req -in "$c/leaf.csr" -CA "$c/ca.crt" -CAkey "$c/ca.key" -CAcreateserial -CAserial "$c/ca.srl" \
            -days 30 -extfile "$c/leaf.ext" -out "$c/leaf.crt" 2>/dev/null
        cat "$c/leaf.crt" "$c/ca.crt" > "$c/leaf.pem"
        docker restart "$LNURL" >/dev/null
    fi
    docker exec -d "$LNURL" sh -c "pgrep -f '^python -u /fake.py' >/dev/null || python -u /fake.py $host http://merchant_lnd:8080"

    until btc getblockcount >/dev/null 2>&1; do sleep 2; done
    btc createwallet gate >/dev/null 2>&1 || btc loadwallet gate >/dev/null 2>&1 || true
    local miner; miner=$(btc -rpcwallet=gate getnewaddress)
    [[ $(btc getblockcount) -ge 101 ]] || btc generatetoaddress 101 "$miner" >/dev/null
    until synced "$MERCHANT_LND" && synced "$CUSTOMER_LND"; do sleep 3; done

    if [[ $(curl -s "$CUSTOMER_LND/v1/channels" | grep -o '"active":true' | wc -l) -lt 2 ]]; then
        local merchant address
        merchant=$(curl -s "$MERCHANT_LND/v1/getinfo" | json '["identity_pubkey"]')
        address=$(curl -s "$CUSTOMER_LND/v1/newaddress" | json '["address"]')
        btc -rpcwallet=gate sendtoaddress "$address" 5 >/dev/null
        btc generatetoaddress 6 "$miner" >/dev/null
        until curl -s "$CUSTOMER_LND/v1/balance/blockchain" | grep -q '"confirmed_balance":"500000000"'; do sleep 2; done
        curl -s -X POST "$CUSTOMER_LND/v1/peers" \
            -d "{\"addr\":{\"pubkey\":\"$merchant\",\"host\":\"merchant_lnd:9735\"}}" >/dev/null
        for _ in 1 2; do
            until curl -s -X POST "$CUSTOMER_LND/v1/channels" \
                -d "{\"node_pubkey_string\":\"$merchant\",\"local_funding_amount\":\"16000000\"}" | grep -q funding_txid; do
                sleep 3
            done
            btc generatetoaddress 1 "$miner" >/dev/null
        done
        btc generatetoaddress 6 "$miner" >/dev/null
        until [[ $(curl -s "$CUSTOMER_LND/v1/channels" | grep -o '"active":true' | wc -l) -ge 2 ]]; do sleep 3; done
    fi
    # NBXplorer gives up if Postgres was not ready when it started.
    until docker run --rm --network host curlimages/curl:8.11.1 -sf -m 3 http://127.0.0.1:32838/v1/cryptos/btc/status >/dev/null 2>&1; do
        docker restart "${PROJECT}-nbxplorer-1" >/dev/null; sleep 10
    done
    echo "regtest stack ready; dev host $host"
}

run_tests() {
    local filter="${1:-}"
    docker build -q -t "$RUNNER" -f "$HERE/runner.Dockerfile" "$HERE" >/dev/null
    docker run --rm --name coinsnap-gate-run --network host \
        -v /var/run/docker.sock:/var/run/docker.sock \
        -v coinsnapgate-nuget:/root/.nuget/packages \
        -v "$ROOT:$ROOT" -w "$ROOT" \
        -e COINSNAP_GATE_DEV_HOST="$(cat "$STATE/devhost")" \
        -e COINSNAP_GATE_LND_URL="$CUSTOMER_LND" \
        -e COINSNAP_GATE_LND_MACAROON=00 \
        -e COINSNAP_GATE_UPSTREAM_CA="$STATE/certs/ca.crt" \
        -e COINSNAP_GATE_STARTUP_TIMEOUT=900 \
        -e GATE_FILTER="$filter" -e GATE="$GATE" -e STATE="$STATE" \
        "$RUNNER" bash -c '
            set -euo pipefail
            # The gate process reads the dev host directly too (LnurlDirectory), so it trusts the local CA.
            cp "$STATE/certs/ca.crt" /usr/local/share/ca-certificates/coinsnap-gate-local.crt
            update-ca-certificates >/dev/null
            dotnet build src/BTCPayServer.Plugins.Coinsnap -c Debug -v q -nologo
            dotnet build "$GATE" -c Debug -v q -nologo
            dotnet build submodules/btcpayserver/BTCPayServer -c Debug -v q -nologo
            out="$GATE/bin/Debug/net10.0"
            "$out"/.playwright/node/linux-*/node "$out/.playwright/package/cli.js" install --with-deps chromium >/dev/null
            dotnet test "$GATE" -c Debug --no-build ${GATE_FILTER:+--filter "$GATE_FILTER"} \
                --logger "console;verbosity=normal" --logger "trx;LogFileName=$STATE/gate.trx"'
}

down() {
    docker rm -f "$LNURL" coinsnap-gate-run coinsnap-gate-fault-proxy >/dev/null 2>&1 || true
    "${COMPOSE[@]}" down -v
}

case "${1:-all}" in
    up) up ;;
    test) run_tests "${2:-}" ;;
    down) down ;;
    all) up; run_tests "${2:-}" ;;
    *) echo "usage: $0 [up | test [filter] | down]" >&2; exit 2 ;;
esac

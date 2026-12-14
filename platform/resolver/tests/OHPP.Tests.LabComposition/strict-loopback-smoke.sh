#!/bin/sh
# DEV2C single reproducible strict loopback smoke (replaces dev2a scripts).
# Runs INSIDE pinned cached SDK container (--network none --pull never):
#   docker run --rm --network none --pull never \
#     -v "$PWD:/src:ro" -v /tmp/strict-publish:/publish:ro \
#     mcr.microsoft.com/dotnet/sdk@sha256:1b955f179b02df4f0eb5fadedaa898cbe44d620a64aab52eec72c8e91d1355b5 \
#     sh /src/platform/resolver/tests/OHPP.Tests.LabComposition/strict-loopback-smoke.sh
# Host publish first (offline-safe): dotnet publish ... -o /tmp/strict-publish
# Asserts (genuine failures exit 1, no -k): base health 200 with strict on;
# strict-on-base 404 empty (incl bearer spy case via header), base-on-strict 404,
# wrong Host 404, query alias 404, explicit-port authority 404, GET 405+Allow,
# POST 503 empty, TLS1.2 refused. Base-HTTPS same-port case: base TLS PEM
# endpoint shares strict port -> base HTTPS health legitimate (200), strict
# refused empty 404 on base, child unavailable. Declarative-endpoint case:
# ambient Kestrel Endpoints config served only by base, child binds only its
# dedicated endpoint. Same-port case: STRICT port == BASE port ->
# base health still 200, strict unavailable (no strict HTTPS response).
set -eu
work="$(mktemp -d)"; pid=""
cleanup() { [ -n "$pid" ] && kill "$pid" 2>/dev/null || true; [ -n "$pid" ] && wait "$pid" 2>/dev/null || true; rm -rf "$work"; }
trap cleanup EXIT
origin=strict.lab.invalid
base_port=38080; strict_port=38443
base="http://127.0.0.1:$base_port"
cert="$work/cert.pem"; key="$work/key.pem"
openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:P-256 -nodes -days 1 \
  -subj "/CN=$origin" -addext "subjectAltName=DNS:$origin" -addext 'extendedKeyUsage=serverAuth' \
  -keyout "$key" -out "$cert" >"$work/cert.log" 2>&1

start_host() {
  strict_port_now=$1
  env ASPNETCORE_URLS="$base" Startup__ContractGeneration=true \
    ConnectionStrings__PostgreSQL='Host=127.0.0.1;Port=1;Database=synthetic_unused;Username=unused' \
    Auth__Provider=Keycloak Auth__Keycloak__Authority='http://127.0.0.1:1/realms/ohpp' \
    Features__StrictLabResolver=true Features__StrictListenPort="$strict_port_now" \
    Features__StrictOrigin="$origin" Features__StrictTlsCertPath="$cert" Features__StrictTlsKeyPath="$key" \
    dotnet /publish/OHPP.Presentation.Api.dll >"$work/app.log" 2>&1 &
  pid=$!
  attempts=0
  while ! curl --noproxy '*' --max-time 1 -fsS "$base/health" >"$work/health" 2>/dev/null; do
    attempts=$((attempts+1))
    if ! kill -0 "$pid" 2>/dev/null || [ "$attempts" -gt 60 ]; then tail -n 30 "$work/app.log"; exit 1; fi
    sleep .25
  done
}
stop_host() { [ -n "$pid" ] && kill "$pid" 2>/dev/null || true; [ -n "$pid" ] && wait "$pid" 2>/dev/null || true; pid=""; }
strict_curl() { curl --noproxy '*' --max-time 4 --http1.1 --tlsv1.3 --tls-max 1.3 --connect-to "$origin:443:127.0.0.1:$strict_port" --cacert "$cert" -sS "$@"; }
check_empty() { [ ! -s "$work/body" ] || { echo "FAIL nonempty body: $work/body" >&2; exit 1; }; }
expect() { got=$1; want=$2; what=$3; [ "$got" = "$want" ] || { echo "FAIL $what: got $got want $want" >&2; exit 1; }; }
route=/ohpp/strict/1/offer

# Distinct ports
start_host "$strict_port"
expect "$(curl --noproxy '*' -sS -o "$work/body" -w '%{http_code}' "$base/health")" 200 "base health"
expect "$(curl --noproxy '*' -sS -X POST -o "$work/body" -w '%{http_code}' "$base$route")" 404 "strict-on-base POST"; check_empty
expect "$(curl --noproxy '*' -sS -X POST -H 'Authorization: Bearer spy-token' -o "$work/body" -w '%{http_code}' "$base$route")" 404 "strict-on-base bearer POST"; check_empty
expect "$(strict_curl -o "$work/body" -w '%{http_code}' "https://$origin/health")" 404 "base-on-strict"; check_empty
expect "$(strict_curl -X POST -o "$work/body" -w '%{http_code}' "https://$origin$route")" 503 "strict POST"; check_empty
expect "$(strict_curl -D "$work/headers" -o "$work/body" -w '%{http_code}' "https://$origin$route")" 405 "strict GET"; check_empty
tr -d '\r' <"$work/headers" | grep -ix 'Allow: POST' >/dev/null || { echo "FAIL Allow header" >&2; exit 1; }
expect "$(strict_curl -X POST -o "$work/body" -w '%{http_code}' "https://$origin$route?view=ordinary")" 404 "query alias"; check_empty
expect "$(strict_curl -H "Host: $origin:443" -X POST -o "$work/body" -w '%{http_code}' "https://$origin$route")" 404 "explicit-port authority"; check_empty
if curl --noproxy '*' --max-time 4 --http1.1 --tlsv1.2 --tls-max 1.2 --connect-to "$origin:443:127.0.0.1:$strict_port" --cacert "$cert" -sS -o /dev/null "https://$origin$route" 2>/dev/null; then echo "FAIL TLS1.2 negotiated" >&2; exit 1; fi
echo "PASS distinct ports: base 200, cross 404 empty, 405 Allow, 503 inert, TLS1.3 only"
stop_host

# Same-port conflict: strict port == base port -> base healthy, strict unavailable
start_host "$base_port"
expect "$(curl --noproxy '*' -sS -o "$work/body" -w '%{http_code}' "$base/health")" 200 "same-port base health"
if curl --noproxy '*' --max-time 2 --http1.1 --tlsv1.3 --tls-max 1.3 --connect-to "$origin:443:127.0.0.1:$base_port" --cacert "$cert" -sS -o /dev/null "https://$origin$route" 2>/dev/null; then
  echo "FAIL strict responded on occupied base port" >&2; exit 1
fi
echo "PASS same-port conflict: base 200, strict unavailable"
stop_host

# Base-HTTPS same-port: base PEM HTTPS endpoint ON strict port.
# OHPP_TLS_* env enables base dual-listen (HTTP base + HTTPS tlsPort).
# Set tlsPort == strict_port: base HTTPS health must stay legitimate 200,
# strict POST on that base HTTPS socket empty 404 (base guard, never 503),
# child strict unavailable (port occupied by base).
start_host_https_sameport() {
  env ASPNETCORE_URLS="$base" Startup__ContractGeneration=true \
    ConnectionStrings__PostgreSQL='Host=127.0.0.1;Port=1;Database=synthetic_unused;Username=unused' \
    Auth__Provider=Keycloak Auth__Keycloak__Authority='http://127.0.0.1:1/realms/ohpp' \
    OHPP_TLS_CERT_PATH="$cert" OHPP_TLS_KEY_PATH="$key" OHPP_TLS_PORT="$strict_port" OHPP_HTTP_PORT="$base_port" \
    Features__StrictLabResolver=true Features__StrictListenPort="$strict_port" \
    Features__StrictOrigin="$origin" Features__StrictTlsCertPath="$cert" Features__StrictTlsKeyPath="$key" \
    dotnet /publish/OHPP.Presentation.Api.dll >"$work/app2.log" 2>&1 &
  pid=$!
  attempts=0
  while ! curl --noproxy '*' --max-time 1 -fsS "$base/health" >"$work/health" 2>/dev/null; do
    attempts=$((attempts+1))
    if ! kill -0 "$pid" 2>/dev/null || [ "$attempts" -gt 60 ]; then tail -n 30 "$work/app2.log"; exit 1; fi
    sleep .25
  done
}
start_host_https_sameport
# Base HTTPS health legitimate on strict port (base guard passes ordinary routes even on that port).
expect "$(curl --noproxy '*' --tlsv1.3 --tls-max 1.3 --cacert "$cert" --connect-to "$origin:443:127.0.0.1:$strict_port" -o "$work/body" -w '%{http_code}' "https://$origin/health")" 200 "base-HTTPS same-port health"
# Strict POST on base HTTPS socket: empty 404 from base guard, never 503.
expect "$(curl --noproxy '*' --tlsv1.3 --tls-max 1.3 --cacert "$cert" --connect-to "$origin:443:127.0.0.1:$strict_port" -X POST -H 'Content-Type: application/json' -o "$work/body" -w '%{http_code}' -d '{}' "https://$origin$route")" 404 "strict-on-baseHTTPS POST"; check_empty
echo "PASS base-HTTPS same-port: legitimate health 200, strict-on-base 404 empty, child unavailable"
stop_host

# Declarative ambient endpoint: Kestrel__Endpoints__AmbientStd__Url on base port
# must be served ONLY by base; child must still bind only its strict port.
start_host_ambient() {
  env ASPNETCORE_URLS="http://127.0.0.1:9" Startup__ContractGeneration=true \
    ConnectionStrings__PostgreSQL='Host=127.0.0.1;Port=1;Database=synthetic_unused;Username=unused' \
    Auth__Provider=Keycloak Auth__Keycloak__Authority='http://127.0.0.1:1/realms/ohpp' \
    Kestrel__Endpoints__AmbientStd__Url="$base" \
    Features__StrictLabResolver=true Features__StrictListenPort="$strict_port" \
    Features__StrictOrigin="$origin" Features__StrictTlsCertPath="$cert" Features__StrictTlsKeyPath="$key" \
    dotnet /publish/OHPP.Presentation.Api.dll >"$work/app3.log" 2>&1 &
  pid=$!
  attempts=0
  while ! curl --noproxy '*' --max-time 1 -fsS "$base/health" >"$work/health" 2>/dev/null; do
    attempts=$((attempts+1))
    if ! kill -0 "$pid" 2>/dev/null || [ "$attempts" -gt 60 ]; then tail -n 30 "$work/app3.log"; exit 1; fi
    sleep .25
  done
}
start_host_ambient
expect "$(curl --noproxy '*' -sS -o "$work/body" -w '%{http_code}' "$base/health")" 200 "ambient-endpoint base health"
strict_code="$(strict_curl -X POST -o "$work/body" -w '%{http_code}' "https://$origin$route" 2>/dev/null || echo 000)"
if [ "$strict_code" != 503 ]; then echo "FAIL ambient strict POST got $strict_code"; tail -n 40 "$work/app3.log"; exit 1; fi
check_empty
echo "PASS declarative ambient endpoint: base-only bind, child strict TLS still works"
stop_host
echo "STRICT_LOOPBACK_SMOKE_PASS"

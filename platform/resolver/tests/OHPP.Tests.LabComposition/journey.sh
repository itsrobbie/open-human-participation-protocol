#!/bin/sh
# The test process shares only PostgreSQL's isolated loopback. No socket
# mount, published ports, service DNS, host credentials or external network.
set -eu
umask 077
pg=""
cleanup() {
    if [ -n "$pg" ]; then docker rm -fv "$pg" >/dev/null; fi
}
trap cleanup EXIT
trap 'exit 1' HUP INT TERM
project=platform/resolver/tests/OHPP.Tests.LabComposition
dotnet build "$project" -c Release --nologo
sdk=mcr.microsoft.com/dotnet/sdk@sha256:1b955f179b02df4f0eb5fadedaa898cbe44d620a64aab52eec72c8e91d1355b5
db=postgres@sha256:839fbb5a4942a7758dd93e18b42ea5649807491a0545b5eeeb8f0b8bb11857a5
for outcome in Approve Deny Missing; do
    pg=$(docker run --pull never --network none -d -e CASE="$outcome" --user postgres --entrypoint sh \
        -e POSTGRES_DB=ohpp_lab_fence -e POSTGRES_PASSWORD_FILE=/tmp/lab-pg "$db" -ec '
        umask 077
        cat /proc/sys/kernel/random/uuid > /tmp/lab-pg
        set -- postgres -c listen_addresses=127.0.0.1 -c synchronous_commit=on -c fsync=on -c full_page_writes=on
        if [ "$CASE" = Approve ]; then
            docker-entrypoint.sh "$@" &
            primary=$!
            # The test controller requests a single clean restart only after
            # pinning the committed ledger and clock from the observer.
            until psql -qAtX -d ohpp_lab_fence -c "select ready from clock.journey_restart" 2>/dev/null | grep -qx t; do
                kill -0 "$primary" || exit 1
                sleep .25
            done
            pg_ctl -D "$PGDATA" -m fast -w stop
            wait "$primary"
        fi
        exec docker-entrypoint.sh "$@"')
    count=0
    until docker exec "$pg" pg_isready -q -h 127.0.0.1 -U postgres -d ohpp_lab_fence; do
        count=$((count+1))
        [ "$count" -lt 90 ] || { echo "Lab primary unavailable" >&2; exit 1; }
        sleep .3
    done
    (docker exec "$pg" cat /tmp/lab-pg && COPYFILE_DISABLE=1 tar --format=ustar -C "$project/bin/Release/net8.0" -cf - .) |
        docker run --rm -i --pull never --network "container:$pg" \
        -e DOTNET_CLI_TELEMETRY_OPTOUT=1 \
        "$sdk" sh -ec 'umask 077
            IFS= read -r password
            printf "%s" "$password" > /run/lab-pg
            mkdir /journey
            tar -C /journey -xf -
            dotnet vstest /journey/OHPP.Tests.LabComposition.dll \
            --TestCaseFilter:"FullyQualifiedName=OHPP.Tests.LabComposition.PaymentJourneyTests.$1" \
            --logger:"trx;LogFileName=journey.trx" --ResultsDirectory:/tmp/result
            grep -q "<Counters total=\"1\" executed=\"1\" passed=\"1\" failed=\"0\"" /tmp/result/journey.trx' sh "$outcome"
    docker rm -fv "$pg" >/dev/null
    pg=""
done

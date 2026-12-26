#!/usr/bin/env bash
# Measures Formbase beside Marten and two ways of doing its work by hand, on a PostgreSQL and a MorphDB started for it and removed afterwards.
# Needs initdb and pg_ctl on the PATH (PG_BIN names another directory), git and the .NET SDK. MORPHDB_SERVICE names a published
# MorphDB.Service directory to use instead of cloning and building the release this checkout is paired with, which takes about two minutes.
#   benchmarks/run.sh [sizes=10000,100000,1000000] [changed=100000]
set -euo pipefail
cd "$(dirname "$0")/.."
bin=${PG_BIN:+$PG_BIN/}
pg_port=${BENCH_PG_PORT:-55449}
port=${BENCH_PORT:-58449}
morphdb_version=${MORPHDB_VERSION:-$(sed -n 's/.*Include="MorphDB.Client" Version="\([^"]*\)".*/\1/p' Directory.Packages.props)}
work=$(cd "$(mktemp -d)" && pwd -P) # The real path: a project restored through a link loses its transitive packages.
service=
cleanup() {
  [ -n "$service" ] && kill "$service" 2>/dev/null && wait "$service" 2>/dev/null || true
  "${bin}pg_ctl" -D "$work/data" -m fast stop >/dev/null 2>&1 || true
  rm -rf "$work"
}
trap cleanup EXIT
build() { dotnet "$@" -c Release -v q --nologo >"$work/build.log" 2>&1 || { tail -20 "$work/build.log" >&2; exit 1; }; }

if [ -z "${MORPHDB_SERVICE:-}" ]; then
  git -c advice.detachedHead=false clone -q --depth 1 --branch "v$morphdb_version" https://github.com/iyulab/MorphDB "$work/morphdb"
  MORPHDB_SERVICE=$work/service
  (cd "$work/morphdb" && build publish src/MorphDB.Service -o "$MORPHDB_SERVICE")
fi
build build benchmarks/Formbase.Benchmarks

"${bin}initdb" -D "$work/data" -U postgres --auth=trust -E UTF8 --locale=C >/dev/null
"${bin}pg_ctl" -D "$work/data" -w -l "$work/postgres.log" -o "-p $pg_port -c listen_addresses=127.0.0.1 -c unix_socket_directories= -c shared_buffers=1GB -c max_wal_size=8GB -c max_connections=200" start >/dev/null || { cat "$work/postgres.log" >&2; exit 1; }
sql() { "${bin}psql" -h 127.0.0.1 -p "$pg_port" -U postgres -q -v ON_ERROR_STOP=1 "$@"; }
sql -c 'CREATE DATABASE morphdb' -c 'CREATE DATABASE kept' -c 'CREATE DATABASE typed' -c 'CREATE DATABASE marten'
sql -d morphdb -f scripts/init-databases.sql

(cd "$MORPHDB_SERVICE" && ASPNETCORE_URLS="http://127.0.0.1:$port" RateLimiting__Enabled=false Serilog__MinimumLevel__Default=Warning \
  ConnectionStrings__MorphDB="Host=127.0.0.1;Port=$pg_port;Database=morphdb;Username=morph;Password=morph" \
  exec dotnet MorphDB.Service.dll) >"$work/service.log" 2>&1 &
service=$!
for _ in $(seq 60); do curl -sf "http://127.0.0.1:$port/health/ready" >/dev/null && break; sleep 0.5; done

echo "Formbase $(git describe --always --dirty) · MorphDB $morphdb_version · $("${bin}postgres" --version) · .NET $(dotnet --version) · $(uname -sm) · $(getconf _NPROCESSORS_ONLN) cores"
dotnet benchmarks/Formbase.Benchmarks/bin/Release/net11.0/Formbase.Benchmarks.dll "127.0.0.1:$pg_port" "http://127.0.0.1:$port" "$@" || { tail -40 "$work/service.log" >&2; exit 1; }

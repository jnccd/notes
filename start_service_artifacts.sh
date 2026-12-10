#!/usr/bin/env bash
# Start half of the tag based build/deploy split
# (mkOnTagUpdatingGitBasedBuildAndDeployServices in the nixos-config server lib).
#
# Runs from the service directory (~/screen-runs/<service>) after the updater has copied
# NotesServer/bin/Release to the same relative path there, inside the checkout's `service` dev
# shell, with the module's service environment exported (POSTGRES_DB_ACCESS, PORT,
# AUTH_BACKEND_REALM_URL, AUTH_BACKEND_CLIENT_ID).
#
# This script never builds and needs no project sources: the migrations are applied from the SQL
# script that build_service.sh generated into the artifact.
set -euo pipefail

cd "$(dirname "$0")"

# Mirror a dev checkout: the app runs with NotesServer/ as its working directory, like the local
# start_service.sh does (`cd ./NotesServer` + `dotnet run`). Program.cs loads ../.env through
# DotNetEnv, which tolerates the file being absent in production because the environment comes
# from the module.
cd NotesServer

# The target framework folder is not hardcoded so a TFM bump needs no deploy change. A leftover
# folder of an older target framework must not win, hence the newest build by mtime.
shopt -s nullglob
candidates=(bin/Release/net*/NotesServer.dll)
shopt -u nullglob
if [ ${#candidates[@]} -eq 0 ]; then
  echo "start_service_artifacts.sh: no NotesServer.dll under NotesServer/bin/Release" >&2
  echo "start_service_artifacts.sh: the deploy did not copy the build artifacts (artifactPath)" >&2
  exit 1
fi
dll="$(ls -t "${candidates[@]}" | head -n 1 || true)"
if [ -z "$dll" ]; then
  echo "start_service_artifacts.sh: could not pick a deployed NotesServer.dll" >&2
  exit 1
fi

# Apply the migrations the deployed artifacts were built with: build_service.sh baked them into
# one idempotent SQL script next to the assemblies (a history lookup wraps every migration), so
# this runs only what the database is still missing and needs no project sources. The only tool
# it needs is psql, taken from the host so its version matches the PostgreSQL server - it is
# deliberately not pinned in the dev shell; a missing psql only warns below.
migrations_sql="$(dirname "$(dirname "$dll")")/migrations.sql"
if [ ! -f "$migrations_sql" ]; then
  echo "start_service_artifacts.sh: WARNING: no migrations script at $migrations_sql; starting without applying migrations" >&2
elif ! command -v psql >/dev/null 2>&1; then
  echo "start_service_artifacts.sh: WARNING: psql not found in PATH (expected the host's PostgreSQL client); starting without applying migrations" >&2
else
  # POSTGRES_DB_ACCESS is Npgsql's keyword format; libpq reads the same values from PG*, so the
  # connection string does not have to be rewritten into a conninfo string.
  IFS=';' read -r -a conn_parts <<< "${POSTGRES_DB_ACCESS:-}"
  for conn_part in "${conn_parts[@]}"; do
    conn_part="${conn_part#"${conn_part%%[![:space:]]*}"}"
    [ -n "$conn_part" ] || continue
    conn_key="${conn_part%%=*}"
    conn_value="${conn_part#*=}"
    case "${conn_key,,}" in
      host) export PGHOST="$conn_value" ;;
      port) export PGPORT="$conn_value" ;;
      database) export PGDATABASE="$conn_value" ;;
      username) export PGUSER="$conn_value" ;;
      password) export PGPASSWORD="$conn_value" ;;
    esac
  done

  echo "start_service_artifacts.sh: applying pending migrations from $migrations_sql"
  psql -v ON_ERROR_STOP=1 -f "$migrations_sql"
fi

echo "start_service_artifacts.sh: starting $dll"
exec dotnet "$dll"

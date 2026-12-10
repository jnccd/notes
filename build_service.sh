#!/usr/bin/env bash
# Build half of the tag based build/deploy split
# (mkOnTagUpdatingGitBasedBuildAndDeployServices in the nixos-config server lib).
#
# Runs in the updater checkout - the repo root, after `git submodule update` - inside the
# `service` dev shell, and only produces build output. Deploying and starting is
# start_service_artifacts.sh's job; this script never touches the service directory or the
# database.
#
# It is a plain `dotnet build -c Release`, exactly like a local build, so the deployable files
# end up where they do in a dev checkout:
#
#   NotesServer/bin/Release/netX.Y/
#
# The deploy copies the whole NotesServer/bin/Release folder to the same relative path in the
# service directory (artifactPath in the nix module), which is why the start script finds the app
# there instead of in a separate publish layout.
set -euo pipefail

cd "$(dirname "$0")"

export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_NOLOGO=1

project="NotesServer/NotesServer.csproj"
release_dir="NotesServer/bin/Release"

# The checkout is only `git reset --hard`-ed between tags, so output of the previous tag would
# otherwise stay in bin/Release - including assemblies of dependencies the new tag no longer
# references. Start from a clean Release output so the deployed tree matches this commit.
rm -rf "$release_dir"

# Restores too (a fresh checkout has no obj/), and builds the referenced projects
# (NotesInterface, EzAuth), whose assemblies are copied next to the server assembly.
dotnet build "$project" -c Release --nologo

# Bake the EF Core migrations into one idempotent SQL script, next to the assemblies. The script
# creates __EFMigrationsHistory and guards every migration with a history lookup, so applying it
# runs only what the database is still missing - which is what lets the start script apply
# migrations without the project sources. It is generated for the PostgreSQL provider the server
# runs with in production (NotesDbContext.OnConfiguring uses it).
# A connection string is only needed for design-time provider selection, never to connect.
design_time_db="Host=localhost;Database=design-time;Username=design-time;Password=design-time"
migrations_sql="$release_dir/migrations.sql"
POSTGRES_DB_ACCESS="${POSTGRES_DB_ACCESS:-$design_time_db}" \
  dotnet ef migrations script --idempotent --no-build --configuration Release \
    --context NotesDbContext --project "$project" --startup-project "$project" \
    -o "$PWD/$migrations_sql"

if [ ! -s "$migrations_sql" ]; then
  echo "build_service.sh: EF Core generated no migrations script at $migrations_sql" >&2
  exit 1
fi
echo "build_service.sh: wrote $migrations_sql ($(wc -c < "$migrations_sql") bytes)"

# Fail the build instead of handing the deploy an empty artifact directory.
shopt -s nullglob
built=("$release_dir"/net*/NotesServer.dll)
shopt -u nullglob
if [ ${#built[@]} -eq 0 ]; then
  echo "build_service.sh: dotnet build succeeded but $release_dir contains no NotesServer.dll" >&2
  exit 1
fi

echo "build_service.sh: built ${built[0]}"

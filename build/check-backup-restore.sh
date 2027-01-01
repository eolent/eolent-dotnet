#!/usr/bin/env bash
# Proves backup, the restore drill and the restore of a generated application (docs/plans/deployment-kit.md, K4), on the compose stack of deploy/compose.yaml:
#  - backup.sh takes a dump while writes keep arriving, with a manifest from the same snapshot and a checksum; retention removes old dumps and keeps the newest;
#  - restore-drill.sh says PASS for that dump (the writes that arrived during the dump cannot make it differ), and FAIL for a manifest that was changed and for a dump that was damaged;
#  - the backup copies the Data Protection key ring (volume keys) into a folder of its own (never the dump's), and the drill FAILs without it;
#  - the files of records (the files module, wired into the application here) are copied once, checked by the drill, put back by the restore on a deleted volume, and removed from the backup when no kept dump lists them; a missing or damaged one makes
#    the backup INCOMPLETE, the drill FAIL and the restore refuse;
#  - restore.sh refuses without the confirmation, and after the database volume AND the key ring volume are DELETED it restores the dump and the key ring into the new empty database, runs the migrations and starts the host: the host is ready again and the tenant
#    that Tenants:Bootstrap created has the id and the slug it had before, and the table that was written to during the backup has the rows the manifest recorded.
# Usage: build/check-backup-restore.sh   (from the repository root; it builds Release first; needs Docker with compose)
set -euo pipefail
"$(dirname "$0")/build-release.sh"

root="$(pwd)"
work="$(mktemp -d)"
# The template engine keeps what `dotnet new install` adds under the CLI home: a home of its own leaves the templates installed on this machine alone, and goes away with $work.
export DOTNET_CLI_HOME="$work/home" DOTNET_GENERATE_ASPNET_CERTIFICATE=false
project="eolent-k4-$$"
app="$work/Tickets"
. "$root/build/retry.sh"
# pull_app_images: the base images of the application's Dockerfiles and the images of its services that are not built,
# pulled with retries before `compose up --build` (which then pulls nothing).
pull_app_images() {
  (
    cd "$app/deploy"
    pull_dockerfile_images ../Dockerfile
    [ ! -f ../web/Dockerfile ] || pull_dockerfile_images ../web/Dockerfile
    COMPOSE_PROJECT_NAME="$project" pull_compose_images --env-file .env
  )
}
compose() { (cd "$app/deploy" && COMPOSE_PROJECT_NAME="$project" docker compose --env-file .env "$@"); }
deploy() { (cd "$app/deploy" && COMPOSE_PROJECT_NAME="$project" bash "$@"); }
cleanup() {
  local status=$?
  if [ "$status" != 0 ] && [ -d "$app/deploy" ]; then { echo "--- compose ps"; compose ps -a; echo "--- logs"; compose logs --tail 20; } >&2 || true; fi
  [ ! -d "$app/deploy" ] || compose down -v --remove-orphans >/dev/null 2>&1 || true
  docker image rm -f "tickets-host:$project" >/dev/null 2>&1 || true
  # A process that is still shutting down can write into the folder while it is removed ("Directory not empty"): that must not fail a check whose steps all passed.
  rm -rf "$work" || { sleep 2; rm -rf "$work" || true; }
}
trap cleanup EXIT
export NUGET_PACKAGES="$work/packages"

version=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props | head -n 1)
dotnet pack Eolent.sln -c Release -o "$work/feed" --no-build > "$work/pack.log" 2>&1 || { tail -n 20 "$work/pack.log"; echo "dotnet pack failed."; exit 1; }
dotnet new install "$root/templates/eolent-app" >/dev/null
cd "$work"
dotnet tool install Eolent.Cli --tool-path "$work/tools" --add-source "$work/feed" --version "$version" >/dev/null
dotnet tool install dotnet-ef --tool-path "$work/tools" >/dev/null
export PATH="$work/tools:$PATH"

echo "1. Generate the application, bring the stack up."
"$work/tools/eolent" new Tickets --tenancy multi >/dev/null
cd Tickets
mkdir .nuget-feed && cp "$work/feed"/*.nupkg .nuget-feed/
cat > nuget.config <<'NUGET'
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="local" value="./.nuget-feed" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
</configuration>
NUGET
# The files module, as an application that stores files has it.
sed -i.bak 's|^\( *\)<PackageReference Include="Eolent.Settings" />|&\n\1<PackageReference Include="Eolent.Files" />|' src/Tickets.Host/Tickets.Host.csproj
sed -i.bak 's|^\( *\)<PackageVersion Include="Eolent.Settings" \(.*\)|&\n\1<PackageVersion Include="Eolent.Files" \2|' Directory.Packages.props
sed -i.bak -e 's|^using Eolent.Identity.Api;|using Eolent.Files.Api;\n&|' -e 's|^\( *\)modules.AddModule(new SettingsModule());|&\n\1modules.AddModule(new FilesModule(builder.Configuration));|' src/Tickets.Host/Program.cs
find . -name '*.bak' -delete
grep -q 'new FilesModule' src/Tickets.Host/Program.cs && grep -q '"Eolent.Files"' Directory.Packages.props && grep -q '"Eolent.Files"' src/Tickets.Host/Tickets.Host.csproj || { echo "The files module was not wired into the application."; exit 1; }
dotnet restore src/Tickets.Host >/dev/null
"$work/tools/eolent" migrations add Initial >/dev/null 2>&1 || { echo "eolent migrations add Initial failed."; exit 1; }
cat > deploy/.env <<ENV
SITE_ADDRESS=:80
APP_VERSION=$project
POSTGRES_PASSWORD=$(openssl rand -hex 12)
AUTHENTICATION_AUTHORITY=https://idp.invalid
AUTHENTICATION_AUDIENCE=tickets
TENANT_BOOTSTRAP_ENABLED=true
TENANT_SLUG=acme
TENANT_NAME=Acme
TENANT_ADMINISTRATOR_EMAIL=admin@acme.test
ENV
pull_app_images
compose up -d --build > "$work/up.log" 2>&1 || { tail -n 30 "$work/up.log"; echo "compose up failed."; exit 1; }
ready() {
  for _ in $(seq 1 90); do
    if compose exec -T host wget -q -O - http://localhost:8080/health/ready 2>/dev/null | grep -q '"status":"ready"'; then return 0; fi
    sleep 1
  done
  return 1
}
ready || { echo "The host did not become ready."; exit 1; }
sql() { compose exec -T postgres psql -U app -d app -tAc "$1"; }
before="$(sql 'select "Id" || chr(124) || "Slug" from tenants_tenants')"
[ -n "$before" ] || { echo "No tenant was bootstrapped."; exit 1; }

# Files as the module stores them: the content on the volume, written by the host's user, then the rows. (Over HTTP they need a sign-in, which this stack has no provider for; the hub's suite covers that in the sample.)
tenant="$(sql "select replace(\"Id\"::text, '-', '') from tenants_tenants")"
add_file() { # <32 hexadecimal characters> <content>: prints the path
  local path="$tenant/${1:0:2}/$1" sum
  sum="$(compose exec -T host sh -c "mkdir -p /files/$tenant/${1:0:2} && printf '%s' '$2' > /files/$path && sha256sum /files/$path" | cut -d' ' -f1)"
  sql "insert into eolent_files (\"Id\", \"TenantId\", \"OwnerType\", \"OwnerId\", \"Name\", \"ContentType\", \"Size\", \"Checksum\", \"StorageKey\", \"CreatedAt\") select gen_random_uuid(), \"Id\", 'Tickets.Ticket', '1', 'note.txt', 'text/plain', ${#2}, '$sum', '$tenant/$1', now() from tenants_tenants" >/dev/null
  sql "insert into eolent_file_contents (\"StorageKey\") values ('$tenant/$1')" >/dev/null
  echo "$path"
}
file_a="$(add_file aa000000000000000000000000000001 'the first file')"
file_b="$(add_file bb000000000000000000000000000002 'the second file')"

echo "2. A backup while writes keep arriving: one snapshot for the dump and the counts."
sql 'create table writes (id serial primary key, at timestamptz default now())' >/dev/null
sql 'insert into writes default values' >/dev/null
compose exec -d postgres sh -c 'while [ ! -f /tmp/stop-writing ]; do psql -U app -d app -qc "insert into writes default values" >/dev/null 2>&1; done'
sleep 2
backups="$work/backups"; mkdir "$backups"; keyring="$work/key-backups"
# old dumps that retention must remove, and the new one it must keep
for old in app-20200101T000000Z app-20200102T000000Z; do touch "$backups/$old.dump" "$backups/$old.dump.counts" "$backups/$old.dump.sha256"; done
dump="$(deploy backup.sh --to "$backups" --keys-to "$keyring" --keep 14 | tail -n 1)"
compose exec -T postgres touch /tmp/stop-writing
keycopy="$keyring/$(basename "$dump" .dump).keys.tar"
[ -s "$dump" ] && [ -s "$dump.counts" ] && [ -s "$dump.sha256" ] && [ -s "$keycopy" ] && [ -s "$keycopy.sha256" ] || { echo "The backup did not write the dump, the manifest, the key ring copy and their checksums."; exit 1; }
[ -z "$(ls "$backups" | grep keys || true)" ] || { echo "The key ring was written into the folder of the dumps: $(ls "$backups")"; exit 1; }
# The host creates the ring's first key at start-up (a kept key ring), so the copy holds it although nothing was encrypted yet.
keys_before="$(compose exec -T host sh -c 'ls /keys' | sort | tr '\n' ' ')"
grep -q 'key-' <<<"$keys_before" || { echo "The host did not create a key in the kept key ring: $keys_before"; exit 1; }
[ "$(tar -tf "$keycopy" | sed 's|^\./||' | grep . | sort | tr '\n' ' ')" = "$keys_before" ] || { echo "The key ring copy differs from the volume: $(tar -tf "$keycopy")"; exit 1; }
[ ! -e "$backups/app-20200101T000000Z.dump" ] && [ ! -e "$backups/app-20200102T000000Z.dump.counts" ] || { echo "Retention kept dumps older than --keep."; exit 1; }
grep -q '^migration|' "$dump.counts" && grep -q '^table|writes|' "$dump.counts" || { echo "The manifest is incomplete: $(cat "$dump.counts")"; exit 1; }
written="$(sed -n 's/^table|writes|//p' "$dump.counts")"
[ "$written" -ge 2 ] || { echo "The manifest saw $written rows of writes: the writer did not run."; exit 1; }
live="$(sql 'select count(*) from writes')"
[ "$live" -ge "$written" ] || { echo "The live table has fewer rows ($live) than the manifest ($written)."; exit 1; }

# A pg_dump that fails: the backup fails, writes nothing new, and the older dumps are not pruned (the scheduler must see a failure, not a broken file that looks like a backup).
[ "$(wc -l < "$dump.files" | tr -d ' ')" = 2 ] && [ "$(cat "$backups/files/$file_a")" = 'the first file' ] && [ "$(cat "$backups/files/$file_b")" = 'the second file' ] && [ ! -e "$backups/files/.incoming" ] || { echo "The backup did not copy the files: $(find "$backups/files")"; exit 1; }

before_files="$(ls "$backups" | sort | tr '\n' ' ')"
touch "$backups/app-20200104T000000Z.dump" "$backups/app-20200104T000000Z.dump.counts" "$backups/app-20200104T000000Z.dump.sha256"
set +e; out="$(EOLENT_PG_DUMP_ARGS=--no-such-option deploy backup.sh --to "$backups" --keys-to "$keyring" --keep 0 2>&1)"; code=$?; set -e
[ "$code" != 0 ] && grep -q 'pg_dump failed' <<<"$out" || { echo "$out"; echo "backup.sh did not fail when pg_dump failed (exit $code)."; exit 1; }
[ "$(ls "$backups" | sort | tr '\n' ' ')" = "$(echo "$before_files app-20200104T000000Z.dump app-20200104T000000Z.dump.counts app-20200104T000000Z.dump.sha256" | tr ' ' '\n' | grep . | sort | tr '\n' ' ')" ] || { echo "A failed backup changed the backup folder (a new file, or pruning): $(ls "$backups")"; exit 1; }
rm -f "$backups"/app-20200104T000000Z.dump*
[ "$(compose exec -T postgres sh -c 'ls /tmp/eolent-backup.* 2>/dev/null | wc -l' | tr -d '[:space:]')" = 0 ] || { echo "A failed backup left files in the database container."; exit 1; }

echo "3. The drill: PASS for the dump, FAIL for a changed manifest and for a damaged dump."
out="$(deploy restore-drill.sh "$dump" --keys-from "$keyring" 2>&1)" || { echo "$out"; echo "The drill did not pass."; exit 1; }
grep -q '^PASS:.*all 2 file(s) of records' <<<"$out" || { echo "$out"; echo "The drill did not say PASS with the files."; exit 1; }
mkdir "$work/tampered" && cp -R "$dump" "$dump.sha256" "$dump.files" "$backups/files" "$work/tampered/" && sed 's/^table|writes|.*/table|writes|999999/' "$dump.counts" > "$work/tampered/$(basename "$dump").counts"
set +e; out="$(deploy restore-drill.sh "$work/tampered/$(basename "$dump")" --keys-from "$keyring" 2>&1)"; code=$?; set -e
[ "$code" = 1 ] && grep -q '^FAIL:.*differs from the manifest' <<<"$out" || { echo "$out"; echo "The drill accepted a manifest that was changed (exit $code)."; exit 1; }
# The files: the folder goes with the dump, and a changed or missing copy is found.
for harm in changed missing; do
  mkdir "$work/$harm" && cp -R "$dump" "$dump.counts" "$dump.sha256" "$dump.files" "$backups/files" "$work/$harm/"
  if [ "$harm" = changed ]; then printf 'x' >> "$work/$harm/files/$file_a"; else rm "$work/$harm/files/$file_a"; fi
  set +e; out="$(deploy restore-drill.sh "$work/$harm/$(basename "$dump")" --keys-from "$keyring" 2>&1)"; code=$?; set -e
  [ "$code" = 1 ] && grep -q '^FAIL: 1 of the 2 files' <<<"$out" || { echo "$out"; echo "The drill accepted a $harm file (exit $code)."; exit 1; }
  set +e; out="$(deploy restore.sh "$work/$harm/$(basename "$dump")" --keys-from "$keyring" --yes 2>&1)"; code=$?; set -e
  [ "$code" != 0 ] && grep -q '1 of the 2 files.*Nothing was changed' <<<"$out" || { echo "$out"; echo "restore.sh went on with a $harm file (exit $code)."; exit 1; }
done
rm "$work/missing/$(basename "$dump").files"
set +e; out="$(deploy restore.sh "$work/missing/$(basename "$dump")" --keys-from "$keyring" --yes 2>&1)"; code=$?; set -e
[ "$code" != 0 ] && grep -q 'their list .* is missing.*Nothing was changed' <<<"$out" || { echo "$out"; echo "restore.sh went on without the list of the files (exit $code)."; exit 1; }
mkdir "$work/nokeys" && cp "$dump" "$dump.counts" "$dump.sha256" "$work/nokeys/"
set +e; out="$(deploy restore-drill.sh "$work/nokeys/$(basename "$dump")" --keys-from "$work/nokeys" 2>&1)"; code=$?; set -e
[ "$code" = 1 ] && grep -q '^FAIL:.*key ring' <<<"$out" || { echo "$out"; echo "The drill accepted a dump without its key ring (exit $code)."; exit 1; }
mkdir "$work/damaged" && cp "$dump" "$dump.counts" "$dump.sha256" "$work/damaged/" && printf 'x' >> "$work/damaged/$(basename "$dump")"
set +e; out="$(deploy restore-drill.sh "$work/damaged/$(basename "$dump")" --keys-from "$keyring" 2>&1)"; code=$?; set -e
[ "$code" = 1 ] && grep -q '^FAIL:' <<<"$out" || { echo "$out"; echo "The drill accepted a damaged dump (exit $code)."; exit 1; }
# Without deploy/.env the drill still says FAIL.
mv "$app/deploy/.env" "$app/deploy/.env.moved"
set +e; out="$(cd "$app/deploy" && bash restore-drill.sh 2>&1)"; code=$?; set -e
mv "$app/deploy/.env.moved" "$app/deploy/.env"
[ "$code" = 1 ] && grep -q '^FAIL: deploy/.env is missing' <<<"$out" || { echo "$out"; echo "The drill without deploy/.env did not say FAIL (exit $code)."; exit 1; }
mkdir "$work/empty-folder"
set +e; out="$(deploy restore-drill.sh --folder "$work/empty-folder" 2>&1)"; code=$?; set -e
[ "$code" = 1 ] && grep -q '^FAIL: there is no dump' <<<"$out" || { echo "$out"; echo "The drill without a dump did not say FAIL (exit $code)."; exit 1; }
[ "$(sql "select count(*) from pg_database where datname like 'eolent_drill_%'")" = 0 ] || { echo "A scratch database of the drill was left behind."; exit 1; }

echo "4. restore.sh asks first, and after the volume is deleted it brings the data back."
set +e; out="$(echo wrong | deploy restore.sh "$dump" --keys-from "$keyring" 2>&1)"; code=$?; set -e
[ "$code" != 0 ] && grep -q 'Not confirmed' <<<"$out" || { echo "$out"; echo "restore.sh went on without the confirmation (exit $code)."; exit 1; }
[ "$(sql 'select "Id" || chr(124) || "Slug" from tenants_tenants')" = "$before" ] || { echo "The refused restore changed the database."; exit 1; }
# A dump that matches its checksum but is not an archive changes nothing: the database is not dropped.
mkdir "$work/notarchive" && head -c 4096 /dev/urandom > "$work/notarchive/app-20990101T000000Z.dump" && sha256sum "$work/notarchive/app-20990101T000000Z.dump" 2>/dev/null | cut -d' ' -f1 > "$work/notarchive/app-20990101T000000Z.dump.sha256" || shasum -a 256 "$work/notarchive/app-20990101T000000Z.dump" | cut -d' ' -f1 > "$work/notarchive/app-20990101T000000Z.dump.sha256"
set +e; out="$(deploy restore.sh "$work/notarchive/app-20990101T000000Z.dump" --without-keys --yes 2>&1)"; code=$?; set -e
[ "$code" != 0 ] && grep -q 'not a readable archive: nothing was changed' <<<"$out" || { echo "$out"; echo "restore.sh went on with a file that is not an archive (exit $code)."; exit 1; }
[ "$(sql 'select "Id" || chr(124) || "Slug" from tenants_tenants')" = "$before" ] || { echo "The refused restore of a non-archive changed the database."; exit 1; }
# A dump whose key ring copy is not there is refused (its secrets could not be read), unless --without-keys says so.
set +e; out="$(deploy restore.sh "$dump" --keys-from "$work/nokeys" --yes 2>&1)"; code=$?; set -e
[ "$code" != 0 ] && grep -q 'no key ring copy of this dump' <<<"$out" || { echo "$out"; echo "restore.sh went on without the key ring copy (exit $code)."; exit 1; }
[ "$(sql 'select "Id" || chr(124) || "Slug" from tenants_tenants')" = "$before" ] || { echo "The refused restore without keys changed the database."; exit 1; }
compose down >/dev/null 2>&1
docker volume rm "${project}_postgres-data" "${project}_keys" "${project}_files" >/dev/null
compose up -d postgres >/dev/null 2>&1
for _ in $(seq 1 60); do compose exec -T postgres psql -h 127.0.0.1 -U app -d app -tAc "select 1" >/dev/null 2>&1 && break; sleep 1; done
[ "$(sql "select count(*) from information_schema.tables where table_schema = 'public'")" = 0 ] || { echo "The new database is not empty."; exit 1; }
deploy restore.sh "$dump" --keys-from "$keyring" --yes > "$work/restore.log" 2>&1 || { cat "$work/restore.log"; echo "restore.sh failed."; exit 1; }
ready || { echo "The host did not become ready after the restore."; exit 1; }
[ "$(sql 'select "Id" || chr(124) || "Slug" from tenants_tenants')" = "$before" ] || { echo "The tenant is not back with its id and slug."; exit 1; }
[ "$(sql 'select count(*) from writes')" = "$written" ] || { echo "The restored table has $(sql 'select count(*) from writes') rows, the manifest said $written."; exit 1; }
# The key ring is back: every key of the backup is in the new volume (the host may have added none or one of its own at start-up; it never needs to, the old key is still valid).
keys_after="$(compose exec -T host sh -c 'ls /keys' | sort | tr '\n' ' ')"
for key in $keys_before; do grep -q "$key" <<<"$keys_after" || { echo "The key $key of the backup is not in the restored key ring: $keys_after"; exit 1; }; done

# The files are back on the new volume, and the host's own user can read them and add more.
[ "$(compose exec -T host cat "/files/$file_a")" = 'the first file' ] && [ "$(compose exec -T host cat "/files/$file_b")" = 'the second file' ] || { echo "The files are not back after the restore."; exit 1; }
# A copy is made once; a file that is gone from the volume makes the backup INCOMPLETE and removes nothing; a file that no kept dump lists leaves the backup.
file_c="$(add_file cc000000000000000000000000000003 'the third file')"
compose exec -T host mv "/files/$file_c" /files/away
inode="$(ls -i "$backups/files/$file_a")"
count="$(ls "$backups"/app-*.dump | wc -l)"
sleep 1
set +e; out="$(deploy backup.sh --to "$backups" --keys-to "$keyring" --keep 0 2>&1)"; code=$?; set -e
[ "$code" != 0 ] && grep -q 'INCOMPLETE.*1 of its 3 files' <<<"$out" && [ "$(ls "$backups"/app-*.dump | wc -l)" -gt "$count" ] && [ -e "$dump" ] && [ ! -e "$backups/files/$file_c" ] || { echo "$out"; echo "A backup with a missing file was not INCOMPLETE (exit $code)."; exit 1; }
compose exec -T host mv /files/away "/files/$file_c"
sql "delete from eolent_files where \"StorageKey\" = '$tenant/bb000000000000000000000000000002'" >/dev/null
sleep 1
deploy backup.sh --to "$backups" --keys-to "$keyring" --keep 14 >/dev/null
[ -e "$backups/files/$file_b" ] && [ -e "$backups/files/$file_c" ] && [ "$(ls -i "$backups/files/$file_a")" = "$inode" ] || { echo "The second backup lost a file that an older dump lists, or copied one again."; exit 1; }
sleep 1

echo "5. Retention keeps the newest dump even when every dump is older than the limit; the backup folder is ignored by git."
touch "$backups/app-20200105T000000Z.dump" "$backups/app-20200105T000000Z.dump.counts" "$backups/app-20200105T000000Z.dump.sha256"
latest="$(deploy backup.sh --to "$backups" --keys-to "$keyring" --keep 0 | tail -n 1)"
[ -s "$latest" ] && [ -s "$latest.sha256" ] && [ ! -e "$dump" ] && [ ! -e "$backups/app-20200105T000000Z.dump" ] || { echo "Retention with --keep 0 did not keep exactly the newest dump: $(ls "$backups")"; exit 1; }
[ -e "$backups/files/$file_a" ] && [ ! -e "$backups/files/$file_b" ] && [ -e "$backups/files/$file_c" ] || { echo "The copies of the files do not follow the kept dump: $(find "$backups/files")"; exit 1; }
deploy restore-drill.sh "$latest" --keys-from "$keyring" | grep '^PASS:.*all 2 file(s)' >/dev/null || { echo "The drill did not pass for the last backup."; exit 1; }
(cd "$app" && git init -q . && mkdir -p deploy/backups && : > deploy/backups/app-x.dump && git check-ignore -q deploy/backups/app-x.dump) || { echo "deploy/backups is not ignored by git."; exit 1; }
# --without-files: the database and the good files come back, the damaged one does not. (Retention removed the key copy of this dump above; the volume still has the keys.)
compose exec -T host rm "/files/$file_a" "/files/$file_b"
deploy restore.sh "$work/changed/$(basename "$dump")" --without-keys --without-files --yes > "$work/restore.log" 2>&1 && grep -q '^WARNING: 1 of the 2 files' "$work/restore.log" || { cat "$work/restore.log"; echo "restore.sh --without-files failed."; exit 1; }
ready || { echo "The host did not become ready after the restore without a file."; exit 1; }
[ "$(compose exec -T host cat "/files/$file_b")" = 'the second file' ] && ! compose exec -T host test -e "/files/$file_a" || { echo "restore.sh --without-files did not put back exactly the good files."; exit 1; }
echo "Backup, the restore drill and the restore work."

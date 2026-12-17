#!/usr/bin/env bash
# Restores a dump into the LIVE database (docs/plans/deployment-kit.md of eolent-dotnet, K4): the recovery after a lost volume, a bad change or a new machine.
#   bash restore.sh <dump> [--keys-from <folder>] [--without-keys] [--without-files] [--yes]      the key ring copy of the dump is looked for in deploy/key-backups unless --keys-from names another folder
# It stops the host, DROPS the database `app` and creates it empty again (it asks you to type the name of the database; --yes is for a script), restores the dump (pg_restore --no-owner --exit-on-error), runs `migrate` (nothing to do when the dump is
# current, it brings an older dump forward) and starts the host again. The dump is checked against its checksum first. Run restore-drill.sh on the dump before you rely on it.
# The key ring copied with the dump (app-<same stamp>.keys.tar in the key folder) is added to the volume `keys` before the host starts: keys already in the volume stay, so nothing that one of them protects becomes unreadable.
# Without that copy it refuses, like the drill: a restore would leave every secret in the dump unreadable unless the volume still holds its keys. --without-keys restores anyway (a dump from
# before the key ring was backed up, or a machine whose volume `keys` is known to hold the keys).
# The files of records (the files module) that the dump lists are checked in the folder `files` next to the dump before anything is changed, and put on the volume `files` before the host starts. If one is missing or damaged it refuses;
# --without-files restores anyway, with the files that are good: the others stay in the lists of their records and cannot be opened.
set -euo pipefail
# shellcheck source=lib.sh
source "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"

dump=""; yes=0; without_keys=0; without_files=0; keys_dir="$KEYS_DIR_DEFAULT"
while [ $# -gt 0 ]; do
  case "$1" in
    --yes) yes=1; shift ;;
    --without-keys) without_keys=1; shift ;;
    --without-files) without_files=1; shift ;;
    --keys-from) keys_dir="$(abspath "${2:?--keys-from needs a folder}")"; shift 2 ;;
    -*) die "Unknown argument: $1. Usage: bash restore.sh <dump> [--keys-from <folder>] [--without-keys] [--without-files] [--yes]" ;;
    *) dump="$(abspath "$1")"; shift ;;
  esac
done
[ -n "$dump" ] || die "Usage: bash restore.sh <dump> [--keys-from <folder>] [--without-keys] [--without-files] [--yes]"
verify_dump "$dump" || exit 1
keys="$(keys_of "$dump" "$keys_dir")"
if [ -f "$keys" ]; then
  [ -f "$keys.sha256" ] && [ "$(sha256_of "$keys")" = "$(cut -d' ' -f1 < "$keys.sha256")" ] || die "The key ring $keys does not match its checksum: nothing was changed."
elif [ "$without_keys" = 1 ]; then
  echo "WARNING: there is no key ring copy of this dump ($keys). Secrets in it can be read only if the volume keys still holds the keys they were written with." >&2
else
  die "There is no key ring copy of this dump ($keys): without it the secrets in the dump cannot be read. Give its folder with --keys-from, or restore anyway with --without-keys. Nothing was changed."
fi
dc ps --status running --services 2>/dev/null | grep -qx postgres || die "The database is not running (docker compose up -d postgres)."

if [ "$yes" != 1 ]; then
  echo "This DROPS the database $DB on this machine and restores $(basename "$dump") into it."
  read -r -p "Type the name of the database ($DB) to continue: " answer
  [ "$answer" = "$DB" ] || die "Not confirmed: nothing was changed."
fi

# Nothing is dropped until the dump is known to be a readable archive: it is copied into the container and listed first.
dc cp "$dump" postgres:/tmp/eolent-restore.dump >/dev/null 2>&1 || die "Could not copy the dump into the database container: nothing was changed."
dc exec -T postgres pg_restore --list /tmp/eolent-restore.dump >/dev/null 2>&1 || { dc exec -T postgres rm -f /tmp/eolent-restore.dump >/dev/null 2>&1 || true; die "$(basename "$dump") is not a readable archive: nothing was changed."; }

lists="$(mktemp -d)"
trap 'rm -rf "$lists"' EXIT
: > "$lists/good"
files="$(files_folder "$dump")"
if files_in_bucket; then
  echo "NOTE: the files of records are in the bucket (FILES_S3_BUCKET), not in this backup: this restore does not touch them. The rows must match the objects of the bucket at the time of the backup (versioning, 7 days)." >&2
elif [ -f "$dump.files" ]; then
  valid_list "$dump.files" || die "The list $dump.files is not what was written: nothing was changed."
  bad_files "$dump.files" "$files" > "$lists/bad"
  LC_ALL=C comm -23 <(file_paths "$dump.files") "$lists/bad" > "$lists/good"
  if [ -s "$lists/bad" ]; then
    problem="$(count_lines "$lists/bad") of the $(count_lines "$dump.files") files of this dump are missing in $files or damaged (first: $(head -n 1 "$lists/bad"))"
    [ "$without_files" = 1 ] || die "$problem. Copy the folder files of the backup next to the dump, or restore anyway with --without-files. Nothing was changed."
    echo "WARNING: $problem. They stay in the lists of their records and cannot be opened." >&2
  fi
elif dc exec -T postgres pg_restore --list /tmp/eolent-restore.dump | grep ' TABLE public eolent_files ' >/dev/null; then
  [ "$without_files" = 1 ] || die "This dump holds files of records, but their list $dump.files is missing. Copy it next to the dump with the folder files, or restore anyway with --without-files. Nothing was changed."
  echo "WARNING: there is no list of the files of this dump ($dump.files): only files that are still on the volume files can be opened." >&2
fi

echo "Stopping the host (and the proxy, when it runs)."
dc stop host caddy >/dev/null 2>&1 || true
psql_in -d postgres -c "DROP DATABASE IF EXISTS $DB WITH (FORCE)" >/dev/null
psql_in -d postgres -c "CREATE DATABASE $DB OWNER $DB_USER" >/dev/null
echo "Restoring."
dc exec -T postgres pg_restore -U "$DB_USER" -d "$DB" --no-owner --exit-on-error /tmp/eolent-restore.dump || die "The restore failed: the database $DB is partly restored. Fix the cause and run restore.sh again (it starts from an empty database)."
dc exec -T postgres rm -f /tmp/eolent-restore.dump
if [ -f "$keys" ]; then
  echo "Adding the key ring of the backup to the volume keys."
  dc run --rm --no-deps -T --entrypoint tar host -C /keys -xf - < "$keys" || die "The key ring could not be restored: the database $DB is restored but the host is NOT started. Fix the cause, then run this script again."
fi
if [ -s "$lists/good" ]; then
  echo "Putting $(count_lines "$lists/good") file(s) back on the volume files."
  COPYFILE_DISABLE=1 tar -C "$files" -cf - -T "$lists/good" | dc run --rm --no-deps -T --entrypoint tar host -C /files -xf - || die "The files could not be restored: the database $DB is restored but the host is NOT started. Fix the cause, then run this script again."
fi
echo "Migrating (a no-op for a current dump)."
dc run --rm migrate || die "The migration failed: the database $DB is restored but the host is NOT started. Fix the cause, then run: docker compose up -d (in deploy/)."
echo "Starting the host."
dc up -d
echo "Restored $(basename "$dump")."

#!/usr/bin/env bash
# The restore drill (docs/plans/deployment-kit.md of eolent-dotnet, K4): proves that a dump can be read, without touching the live database.
#   bash restore-drill.sh [<dump>] [--folder <folder>] [--keys-from <folder>]      the newest dump of the folder (default deploy/backups) when none is given; its key ring copy in deploy/key-backups
# It restores the dump into a scratch database next to the live one and prints PASS only when all of this holds: the checksum matches, the restore exits 0, the latest migration is the one the manifest names, every table has the row count
# the manifest recorded (taken from the same snapshot as the dump), the key ring copy of the dump matches its checksum and holds at least one key, every file the restored rows name (the files module) is in the folder `files` next to the dump with the right checksum, and (a multi deployment) the tenants table has at least one row. Otherwise it prints FAIL and the first difference, and exits 1. The scratch database is dropped either way. Run it on a schedule.
set -euo pipefail
EOLENT_FAIL_PREFIX="FAIL: "
# shellcheck source=lib.sh
source "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"

dump=""; folder="$BACKUP_DIR_DEFAULT"; keys_dir="$KEYS_DIR_DEFAULT"
while [ $# -gt 0 ]; do
  case "$1" in
    --folder) folder="$(abspath "${2:?--folder needs a folder}")"; shift 2 ;;
    --keys-from) keys_dir="$(abspath "${2:?--keys-from needs a folder}")"; shift 2 ;;
    -*) die "Unknown argument: $1. Usage: bash restore-drill.sh [<dump>] [--folder <folder>] [--keys-from <folder>]" ;;
    *) dump="$(abspath "$1")"; shift ;;
  esac
done
[ -n "$dump" ] || dump="$(newest_dump "$folder" || true)"
[ -n "$dump" ] || die "FAIL: there is no dump in $folder."
scratch="eolent_drill_$(date -u +%Y%m%d%H%M%S)_$$"
# Every way out other than PASS ends in a line that starts with FAIL: a failure reported by the script, a refusal of lib.sh (die), and anything unexpected that `set -e` stops the script for.
reported=0
fail() { reported=1; echo "FAIL: $*"; exit 1; }
die() { reported=1; echo "FAIL: $*"; exit 1; }
cleanup() {
  local code=$?
  if [ "$code" != 0 ] && [ "$reported" != 1 ]; then echo "FAIL: the drill stopped unexpectedly (exit $code)."; fi
  psql_in -d postgres -c "DROP DATABASE IF EXISTS $scratch WITH (FORCE)" >/dev/null 2>&1 || true
  [ -z "${lists:-}" ] || rm -rf "$lists"
  dc exec -T postgres rm -f /tmp/eolent-drill.dump >/dev/null 2>&1 || true
}
trap cleanup EXIT

verify_dump "$dump" || fail "the dump is not what was written (see above)."
[ -f "$dump.counts" ] || fail "the manifest $dump.counts is missing."
keys="$(keys_of "$dump" "$keys_dir")"
[ -f "$keys" ] && [ -f "$keys.sha256" ] || fail "the key ring copy $keys (or its checksum) is missing: the secrets in this dump could not be read after a restore."
[ "$(sha256_of "$keys")" = "$(cut -d' ' -f1 < "$keys.sha256")" ] || fail "the key ring copy $keys does not match its checksum."
keycount="$(tar -tf "$keys" 2>/dev/null | grep -c 'key-.*\.xml$' || true)"
[ "${keycount:-0}" -ge 1 ] || fail "the key ring copy $keys holds no key."
dc ps --status running --services 2>/dev/null | grep -qx postgres || die "The database is not running (docker compose up -d postgres)."

psql_in -d postgres -c "CREATE DATABASE $scratch" >/dev/null || fail "the scratch database could not be created."
dc cp "$dump" postgres:/tmp/eolent-drill.dump >/dev/null 2>&1 || fail "the dump could not be copied into the database container."
log="$(mktemp)"
dc exec -T postgres pg_restore -U "$DB_USER" -d "$scratch" --no-owner --exit-on-error /tmp/eolent-drill.dump >/dev/null 2>"$log" || { reason="$(head -n 3 "$log" | tr '\n' ' ')"; rm -f "$log"; fail "the restore did not succeed: $reason"; }
rm -f "$log"

restored="$(printf '%s\n' "$COUNTS_SQL" | psql_in -d "$scratch" -tA -f -)" || fail "the rows of the restored database could not be counted."
expected="$(grep -E '^(migration|table)\|' "$dump.counts")"
if [ "$restored" != "$expected" ]; then
  # (diff exits 1 when they differ, which is the point: the status of the pipe is not looked at.)
  difference="$( { diff <(printf '%s\n' "$expected") <(printf '%s\n' "$restored") || true; } | grep -E '^[<>]' | head -n 2 | tr '\n' ' ')"
  fail "the restored database differs from the manifest (first difference: $difference)"
fi
# The files of records: what the restored rows say, not what the list of the backup says.
filesnote=""
if files_in_bucket; then
  filesnote=", the files of records are in a bucket and are not part of this check"
elif [ "$(psql_in -d "$scratch" -tA -c "SELECT to_regclass('public.eolent_files') IS NOT NULL")" = t ]; then
  lists="$(mktemp -d)"
  printf '%s\n' "$FILES_SQL" | psql_in -d "$scratch" -tA -f - > "$lists/rows" || fail "the files of the restored database could not be listed."
  valid_list "$lists/rows" || fail "the restored database names a file in a way this script does not know."
  [ -f "$dump.files" ] && cmp -s "$lists/rows" "$dump.files" || fail "the list $dump.files is missing or is not the list of the files in the dump."
  bad_files "$lists/rows" "$(files_folder "$dump")" > "$lists/bad"
  [ ! -s "$lists/bad" ] || fail "$(count_lines "$lists/bad") of the $(count_lines "$lists/rows") files are missing in $(files_folder "$dump") or damaged (first: $(head -n 1 "$lists/bad")). If the volume still has them, remove the damaged copies and run backup.sh again: it copies what is not there."
  filesnote=", all $(count_lines "$lists/rows") file(s) of records are there with the right checksum"
fi
#if (Single)
echo "PASS: $(basename "$dump") restores, its migration and the rows of all $(grep -c '^table|' "$dump.counts") tables match the manifest$filesnote, and its key ring holds $keycount key(s)."
#else
tenants="$(psql_in -d "$scratch" -tA -c "SELECT count(*) FROM tenants_tenants" 2>/dev/null || echo 0)"
[ "${tenants:-0}" -ge 1 ] || fail "the restored database has no tenant."
echo "PASS: $(basename "$dump") restores, its migration and the rows of all $(grep -c '^table|' "$dump.counts") tables match the manifest$filesnote, its key ring holds $keycount key(s), and $tenants tenant(s) are in it."
#endif

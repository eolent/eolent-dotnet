#!/usr/bin/env bash
# A backup of the application's database (docs/plans/deployment-kit.md of eolent-dotnet, K4).
#   bash backup.sh [--to <folder>] [--keys-to <folder>] [--keep <days>]      the default folders are deploy/backups and deploy/key-backups (both git-ignored), the default retention 14 days
# It writes app-<UTC time>.dump (pg_dump, custom format), app-<UTC time>.dump.counts (the manifest: the latest migration and the rows of every table) and app-<UTC time>.dump.sha256, and, into the
# key folder, app-<UTC time>.keys.tar with its .sha256: the Data Protection key ring of the volume `keys`. Secrets in the database (secret settings, webhook secrets) are encrypted with those keys and
# cannot be read without them, so a dump is only half a backup without its key ring. The two go to different folders on purpose: copy them off the machine to different places with different
# access, because whoever has both can read the secrets.
# When the application stores files of records (the files module), it also writes app-<UTC time>.dump.files, the list of the files of that dump, and copies the files that the folder `files` next to the dumps does not have yet.
# The files come after the database, which is safe in this order: a file added in between is only extra, and the content of a removed one stays on the volume for 7 days. A file leaves the folder when no kept dump lists it.
# The dump and the counts come from ONE snapshot: one psql session begins REPEATABLE READ, exports its snapshot, runs pg_dump --snapshot from inside the session and counts the rows before it commits, so writes that arrive while the dump runs
# cannot make the counts differ from the dump (the restore drill compares them). The application keeps running.
# The time stamp in a dump's name is what orders dumps and decides retention (and which one is the newest): keep the names as they are written; a dump that is copied or renamed by hand is ordered by its new name.
# EOLENT_PG_DUMP_ARGS (extra pg_dump options such as --exclude-table=audit_log) is TRUSTED input of the operator: it is placed in a shell command inside the database container, so set it only from your own shell or scheduler, never from data.
set -euo pipefail
# shellcheck source=lib.sh
source "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"

dir="$BACKUP_DIR_DEFAULT"; keys_dir="$KEYS_DIR_DEFAULT"; keep=14
while [ $# -gt 0 ]; do
  case "$1" in
    --to) dir="$(abspath "${2:?--to needs a folder}")"; shift 2 ;;
    --keys-to) keys_dir="$(abspath "${2:?--keys-to needs a folder}")"; shift 2 ;;
    --keep) keep="${2:?--keep needs a number of days}"; shift 2 ;;
    *) die "Unknown argument: $1. Usage: bash backup.sh [--to <folder>] [--keys-to <folder>] [--keep <days>]" ;;
  esac
done
[[ "$keep" =~ ^[0-9]+$ ]] || die "--keep is a number of days."
mkdir -p "$dir" "$keys_dir"
dir="$(cd "$dir" && pwd)"
keys_dir="$(cd "$keys_dir" && pwd)"
[ "$keys_dir" != "$dir" ] || die "--keys-to must be another folder than --to: a dump and the keys that decrypt its secrets are not kept together."
stamp="$(date -u +%Y%m%dT%H%M%SZ)"
dump="$dir/app-$stamp.dump"

dc ps --status running --services 2>/dev/null | grep -qx postgres || die "The database is not running (docker compose up -d postgres)."

# What an earlier run left in the container (a run that failed half way) must not be mistaken for this run's dump.
dc exec -T postgres rm -f /tmp/eolent-backup.dump /tmp/eolent-backup.counts /tmp/eolent-backup.files /tmp/eolent-backup.failed

# One session: the snapshot, the dump of that snapshot, the counts of that snapshot. A pg_dump that fails leaves a marker (ON_ERROR_STOP does not see the exit status of a shell escape). EOLENT_PG_DUMP_ARGS adds options to pg_dump (--exclude-table, --exclude-schema).
psql_in -d "$DB" -tA -f - >/dev/null <<SQL
BEGIN ISOLATION LEVEL REPEATABLE READ;
SELECT pg_export_snapshot() AS snapshot \gset
\setenv EOLENT_SNAPSHOT :snapshot
\! pg_dump -U $DB_USER -d $DB -Fc --snapshot="\$EOLENT_SNAPSHOT" ${EOLENT_PG_DUMP_ARGS:-} -f /tmp/eolent-backup.dump || touch /tmp/eolent-backup.failed
\o /tmp/eolent-backup.counts
$COUNTS_SQL
\o
SELECT to_regclass('public.eolent_files') IS NOT NULL AS has_files \gset
\if :has_files
\o /tmp/eolent-backup.files
$FILES_SQL
\o
\endif
COMMIT;
SQL
cleanup_container() { dc exec -T postgres rm -f /tmp/eolent-backup.dump /tmp/eolent-backup.counts /tmp/eolent-backup.files /tmp/eolent-backup.failed >/dev/null 2>&1 || true; }
# Nothing is copied out, checksummed or pruned unless pg_dump succeeded and what it wrote is a readable archive.
if dc exec -T postgres test -f /tmp/eolent-backup.failed; then cleanup_container; die "pg_dump failed: no backup was made (older backups are untouched)."; fi
dc exec -T postgres pg_restore --list /tmp/eolent-backup.dump >/dev/null 2>&1 || { cleanup_container; die "The dump is not a readable archive: no backup was made (older backups are untouched)."; }
dc cp postgres:/tmp/eolent-backup.dump "$dump" >/dev/null 2>&1 || die "Could not copy the dump out of the database container."
dc cp postgres:/tmp/eolent-backup.counts "$dump.counts" >/dev/null 2>&1 || { rm -f "$dump"; die "Could not copy the manifest out of the database container."; }
if files_in_bucket; then
  echo "NOTE: the files of records are in the bucket (FILES_S3_BUCKET), not in this backup. Turn on versioning of the bucket, expire noncurrent versions no sooner than 7 days and abort incomplete multipart uploads: see DEPLOYMENT.md." >&2
elif dc exec -T postgres test -f /tmp/eolent-backup.files; then
  dc cp postgres:/tmp/eolent-backup.files "$dump.files" >/dev/null 2>&1 && valid_list "$dump.files" || { rm -f "$dump" "$dump.counts" "$dump.files"; cleanup_container; die "Could not read the list of the files out of the database: no backup was made."; }
fi
cleanup_container
[ -s "$dump" ] && [ -s "$dump.counts" ] || { rm -f "$dump" "$dump.counts" "$dump.files"; die "The backup is empty: nothing was written."; }
sha256_of "$dump" > "$dump.sha256"

# The key ring, after the dump: a key created in between is in the copy as well, and a newer key never hurts (every key of the ring stays readable). It is read through the host image, which has tar.
keys="$(keys_of "$dump" "$keys_dir")"
dc run --rm --no-deps -T --entrypoint tar host -C /keys -cf - . > "$keys" 2>/dev/null || { rm -f "$dump" "$dump.counts" "$dump.sha256" "$dump.files" "$keys"; die "Could not copy the key ring (volume keys): no backup was made."; }
sha256_of "$keys" > "$keys.sha256"

# The files that are not in the folder yet. They arrive in a folder of their own and move to their place only when the checksum is right, so an interrupted run never leaves half a file that looks like a copy.
# The copies that are there already are not read again: the drill, which runs after every backup, checks all of them.
files="$dir/files"
if [ -f "$dump.files" ]; then
  incoming="$files/.incoming"
  rm -rf "$incoming" && mkdir -p "$incoming"
  trap 'rm -rf "$incoming"' EXIT
  while IFS= read -r line; do [ -f "$files/${line:66}" ] || printf '%s\n' "$line"; done < "$dump.files" > "$incoming/list"
  if [ -s "$incoming/list" ]; then
    # A file that is missing on the volume is left out here and found by the check after it.
    cut -c67- "$incoming/list" | dc run --rm --no-deps -T --entrypoint sh host -c 'cd /files && while IFS= read -r f; do if [ -f "$f" ]; then printf "%s\n" "$f"; fi; done | tar -cf - -T -' 2>/dev/null | tar -xf - -C "$incoming" 2>/dev/null || true
    bad_files "$incoming/list" "$incoming" > "$incoming/bad"
    LC_ALL=C comm -23 <(file_paths "$incoming/list") "$incoming/bad" > "$incoming/good"
    while IFS= read -r f; do mkdir -p "$files/$(dirname "$f")"; mv "$incoming/$f" "$files/$f"; done < "$incoming/good"
    if [ -s "$incoming/bad" ]; then
      die "INCOMPLETE: $dump was written with its key ring, but $(count_lines "$incoming/bad") of its $(count_lines "$dump.files") files could not be copied from the volume files (missing there, or not what was stored). First: $(head -n 1 "$incoming/bad"). No older backup was removed."
    fi
  fi
fi

# Retention: dumps (and their companions) whose time stamp is older than --keep days go; the newest one always stays. The stamp in the name is used, not the file's own time.
cutoff="app-$(cutoff_stamp "$keep").dump"
newest="$(newest_dump "$dir")"
for old in "$dir"/app-*.dump; do
  [ "$old" != "$newest" ] || continue
  [[ "$(basename "$old")" < "$cutoff" ]] || continue
  rm -f "$old" "$old.counts" "$old.sha256" "$old.files" "$(keys_of "$old" "$keys_dir")" "$(keys_of "$old" "$keys_dir").sha256"
done
# A file goes when no kept dump lists it. Only paths of the files module are looked at, and only after a complete backup.
if [ -f "$dump.files" ]; then
  cat "$dir"/app-*.dump.files | cut -c67- | LC_ALL=C sort -u > "$incoming/kept"
  (cd "$files" && find . -type f | sed 's|^\./||' | { grep -E '^[0-9a-f]{32}/[0-9a-f]{2}/[0-9a-f]{32}$' || true; } | LC_ALL=C sort) > "$incoming/present"
  LC_ALL=C comm -13 "$incoming/kept" "$incoming/present" | while IFS= read -r f; do rm -f "$files/$f"; done
fi

echo "$dump"

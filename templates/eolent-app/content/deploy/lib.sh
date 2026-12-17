# Shared by backup.sh, restore.sh and restore-drill.sh (docs/plans/deployment-kit.md of eolent-dotnet, K4). Run the scripts from this folder (the compose project directory) on the machine that runs the stack.
# The database is the service `postgres` of compose.yaml: database `app`, user `app`.

# Paths the caller names are relative to where the caller is, so that is remembered before this folder (the compose project directory) becomes the working directory.
CALLER_DIR="$PWD"
DEPLOY_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$DEPLOY_DIR"
# EOLENT_FAIL_PREFIX is set by the drill ("FAIL: "), whose every way out but PASS starts with that word.
[ -f .env ] || { echo "${EOLENT_FAIL_PREFIX:-}deploy/.env is missing: copy .env.example to .env and fill it in." >&2; exit 1; }
DB=app
DB_USER=app
BACKUP_DIR_DEFAULT="$DEPLOY_DIR/backups"
# The copies of the Data Protection key ring go to a folder of their own, never next to the dumps: the secrets in a dump and the keys that decrypt them must not be in one place.
KEYS_DIR_DEFAULT="$DEPLOY_DIR/key-backups"

# The copy of the key ring that belongs to a dump: the same time stamp, in the key folder.
keys_of() { printf '%s/%s.keys.tar\n' "$2" "$(basename "$1" .dump)"; }

dc() { docker compose --env-file .env "$@"; }
# psql in the database container, as the application's database user; extra arguments are psql's.
psql_in() { dc exec -T postgres psql -U "$DB_USER" -v ON_ERROR_STOP=1 "$@"; }

die() { echo "$*" >&2; exit 1; }
abspath() { case "$1" in /*) printf '%s\n' "$1" ;; *) printf '%s\n' "$CALLER_DIR/$1" ;; esac; }

# A SHA-256 of a file on this machine (Linux has sha256sum, macOS shasum).
sha256_of() { if command -v sha256sum >/dev/null 2>&1; then sha256sum "$1" | cut -d' ' -f1; else shasum -a 256 "$1" | cut -d' ' -f1; fi; }

# The newest dump in a folder (names carry a UTC time stamp, so the name order is the time order; the file's own time is not used, a copy of the folder may have reset it).
newest_dump() { ls -1 "$1"/app-*.dump 2>/dev/null | sort | tail -n 1; }

# The time stamp (UTC, as in the names) of the moment N days ago, for retention: dumps whose name is older than this go.
cutoff_stamp() {
  if date -u -d "-$1 days" +%Y%m%dT%H%M%SZ 2>/dev/null; then return 0; fi
  date -u -v-"$1"d +%Y%m%dT%H%M%SZ
}

# Checks a dump against the SHA-256 that was written next to it.
verify_dump() {
  local dump="$1"
  [ -f "$dump" ] || { echo "The dump $dump does not exist." >&2; return 1; }
  [ -f "$dump.sha256" ] || { echo "The checksum $dump.sha256 is missing: a dump without it is not trusted." >&2; return 1; }
  [ "$(sha256_of "$dump")" = "$(cut -d' ' -f1 < "$dump.sha256")" ] || { echo "The checksum of $dump does not match $dump.sha256: the file was changed or damaged." >&2; return 1; }
}

# The files of records (the files module, when the application has it): their content is on the volume `files`, as <tenant>/<first two characters>/<name>, and the rows are in the dump.
# The copies are in the folder `files` next to the dumps, one copy for all of them, because a file never changes. <dump>.files lists the files of a dump in the format of sha256sum.
FILES_SQL="SELECT \"Checksum\" || '  ' || split_part(\"StorageKey\", '/', 1) || '/' || left(split_part(\"StorageKey\", '/', 2), 2) || '/' || split_part(\"StorageKey\", '/', 2) FROM public.eolent_files ORDER BY 1;"
FILE_LINE='^[0-9a-f]{64}  [0-9a-f]{32}/[0-9a-f]{2}/[0-9a-f]{32}$'
# With FILES_S3_BUCKET in .env the files are in a bucket: they are not in the backup, and nothing here copies or checks them.
files_in_bucket() { grep -Eq '^FILES_S3_BUCKET=.+' "$DEPLOY_DIR/.env"; }
files_folder() { printf '%s/files\n' "$(dirname "$1")"; }
file_paths() { cut -c67- "$1" | LC_ALL=C sort -u; }
# A list is used only when every line is a checksum and a path of our own making.
valid_list() { ! grep -Evq "$FILE_LINE" "$1"; }
# The paths of a list whose copy in the folder is missing or is not what was stored. A path counts as good only when the checksum tool says so, so a tool that fails makes everything bad.
bad_files() {
  [ -s "$1" ] || return 0
  LC_ALL=C comm -23 <(file_paths "$1") <( { cd "$2" 2>/dev/null && if command -v sha256sum >/dev/null 2>&1; then LC_ALL=C sha256sum -c - ; else LC_ALL=C shasum -a 256 -c - ; fi; } < "$1" 2>/dev/null | sed -n 's/: OK$//p' | LC_ALL=C sort -u)
}
count_lines() { grep -c . "$1" || true; }

# What a restore is checked against: the rows of every table of the public schema and the latest migration, as one text (lines `migration|<id>` and `table|<name>|<rows>`), read in the session of the caller.
COUNTS_SQL="SELECT 'migration|' || CASE WHEN to_regclass('public.__eolent_migrations') IS NULL THEN 'none' ELSE (SELECT coalesce(max(\"MigrationId\"), 'none') FROM public.__eolent_migrations) END;
SELECT 'table|' || table_name || '|' || (xpath('/row/c/text()', query_to_xml(format('select count(*) as c from %I.%I', table_schema, table_name), false, true, '')))[1]::text FROM information_schema.tables WHERE table_schema = 'public' AND table_type = 'BASE TABLE' ORDER BY table_name;"

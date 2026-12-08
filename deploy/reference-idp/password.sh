#!/usr/bin/env bash
# Puts the password of a user of .stack/secrets/users.tsv on the clipboard, so a person can sign in at the web project without seeing it printed. LOCAL USE ONLY.
#   ./password.sh <login name>           copies the password (pbcopy, wl-copy, xclip, xsel or clip) and prints nothing on stdout
#   ./password.sh <login name> --show    prints the password, for a person in their own terminal. A coding agent never passes --show: the output would land in its conversation.
# Exit 3: no clipboard tool on this machine; run it again with --show in your own terminal.
# shellcheck source=lib.sh
source "$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/lib.sh"

LOGIN="${1:-}"
[ -n "$LOGIN" ] && { [ "$#" -eq 1 ] || { [ "$#" -eq 2 ] && [ "$2" = "--show" ]; }; } || die "usage: password.sh <login name> [--show]"
refuse_unless_local
[ -f "$SECRETS/users.tsv" ] || die "no users yet; run ./bootstrap.sh first"
ROWS="$(awk -F'\t' -v u="$LOGIN" '$1==u' "$SECRETS/users.tsv" | wc -l | tr -d ' ')"
[ "$ROWS" -le 1 ] || die "$LOGIN is in .stack/secrets/users.tsv $ROWS times (in different organisations); add-user.sh keeps a login in one organisation, so remove the extra row (column 3 is the organisation)"
PASSWORD="$(awk -F'\t' -v u="$LOGIN" '$1==u{print $2; exit}' "$SECRETS/users.tsv")"
[ -n "$PASSWORD" ] || die "no password for $LOGIN in .stack/secrets/users.tsv; the users are: $(awk -F'\t' '{print $1}' "$SECRETS/users.tsv" | paste -sd ' ' -)"

if [ "${2:-}" = "--show" ]; then
  printf '%s\n' "$PASSWORD"
  exit 0
fi

copy() { printf '%s' "$PASSWORD" | "$@"; }
if command -v pbcopy >/dev/null 2>&1; then copy pbcopy
elif [ -n "${WAYLAND_DISPLAY:-}" ] && command -v wl-copy >/dev/null 2>&1; then copy wl-copy
elif [ -n "${DISPLAY:-}" ] && command -v xclip >/dev/null 2>&1; then copy xclip -selection clipboard
elif [ -n "${DISPLAY:-}" ] && command -v xsel >/dev/null 2>&1; then copy xsel --clipboard --input
elif command -v clip.exe >/dev/null 2>&1; then copy clip.exe
elif command -v clip >/dev/null 2>&1; then copy clip
else
  echo "error: no clipboard tool found (pbcopy, wl-copy, xclip, xsel or clip). Run ./password.sh $LOGIN --show in your own terminal to see the password." >&2
  exit 3
fi
echo "the password of $LOGIN is on the clipboard" >&2

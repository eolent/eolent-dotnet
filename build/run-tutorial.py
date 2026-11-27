#!/usr/bin/env python3
"""Runs the commands of the documents (docs/getting-started.md, docs/tutorial-ticket-tracker.md), in order, in ONE bash session, so that the folder, the variables and the functions of one block are there for the next.

A fenced block of bash is one of three kinds, said by the word after `bash` in its info string (GitHub shows it as highlighted bash):
  bash run          executed; the shell stops at the first failing command. The block that follows it, if it is a `text output` block, is the exact stdout the block must print (trailing spaces ignored).
  bash background   started in the background (the reader's second terminal) and left running.
  bash documented   NOT executed. The text just above it must say "Documented only" and why; the runner lists these blocks at the end.
Any other bash block is an error: a command in the documents is either run here or says that it is not. Other languages (text, json, ...) are not commands.
An HTML comment between blocks directs the run:  <!-- check: wait-for URL -->  (wait until the URL answers, at most 180 seconds, and fail when a background block has died)  and  <!-- check: stop-background -->.

Usage: build/run-tutorial.py <document.md>...   (the environment of the documents, WORK, EOLENT_DOTNET and IDP, is the caller's: build/check-tutorial.sh)
"""
import os
import re
import subprocess
import sys
import tempfile

SHELLS = {"bash", "sh", "shell", "zsh", "console"}
MODES = {"run", "background", "documented"}


def parse(path):
    """The events of one document: ("run"|"background"|"documented"|"output"|"directive", text, line, previous text line)."""
    events = []
    lines = open(path, encoding="utf-8").read().split("\n")
    i = 0
    previous = ""
    while i < len(lines):
        line = lines[i]
        fence = re.match(r"^```+(.*)$", line)
        if fence:
            info = fence.group(1).strip().split()
            start = i + 1
            i += 1
            body = []
            while i < len(lines) and not lines[i].startswith("```"):
                body.append(lines[i])
                i += 1
            i += 1
            text = "\n".join(body)
            language = info[0] if info else ""
            mode = info[1] if len(info) > 1 else ""
            if language in SHELLS:
                if mode not in MODES:
                    raise SystemExit(f"{path}:{start}: a {language} block must say what it is: `{language} run`, `{language} background` or `{language} documented` (got '{' '.join(info)}').")
                if mode == "documented" and "documented only" not in previous.lower():
                    raise SystemExit(f"{path}:{start}: a documented block must be introduced by text that says \"Documented only\" and why; the line above is: {previous!r}")
                events.append((mode, text, start, previous))
            elif language == "text" and mode == "output":
                events.append(("output", text, start, previous))
            continue
        directive = re.match(r"^<!--\s*check:\s*(\S+)\s*(.*?)\s*-->$", line)
        if directive:
            events.append(("directive", directive.group(1) + " " + directive.group(2), i + 1, previous))
        elif line.strip():
            previous = line.strip()
        i += 1
    return events


def build(documents, out):
    script = [
        "set -eo pipefail",
        f'OUT="{out}"',
        "BG=()",
        'tree() { local p; echo "$1"; for p in $(pgrep -P "$1" 2>/dev/null); do tree "$p"; done; }',
        # Stops every background block and waits until each process of its tree is gone (a host shuts down gracefully, so it can hold its port for a moment after the signal): the next block must not start while the old host still listens.
        'stopbg() { local p all=() q i; for p in ${BG[@]+"${BG[@]}"}; do all+=($(tree "$p")); done; for q in ${all[@]+"${all[@]}"}; do kill "$q" 2>/dev/null || true; done; '
        'for i in $(seq 1 120); do alive=0; for q in ${all[@]+"${all[@]}"}; do kill -0 "$q" 2>/dev/null && alive=1; done; [ "$alive" = 0 ] && break; sleep 0.5; done; '
        'for q in ${all[@]+"${all[@]}"}; do kill -9 "$q" 2>/dev/null || true; done; { for p in ${BG[@]+"${BG[@]}"}; do wait "$p" || true; done; } 2>/dev/null; BG=(); }',
        'trap \'status=$?; if [ "$status" != 0 ]; then echo "--- the failing block: $CURRENT" >&2; [ ! -f "$OUT/$N.err" ] || { echo "--- its stderr" >&2; tail -n 40 "$OUT/$N.err" >&2; }; [ ! -f "$OUT/$N.out" ] || { echo "--- its stdout" >&2; tail -n 40 "$OUT/$N.out" >&2; }; for f in "$OUT"/*.log; do [ ! -f "$f" ] || { echo "--- $f" >&2; tail -n 30 "$f" >&2; }; done; fi; stopbg; exit $status\' EXIT',
    ]
    run = 0
    documented = []
    n = 0
    events = []
    for path in documents:
        events += [(path,) + e for e in parse(path)]
    index = 0
    while index < len(events):
        path, kind, text, line, previous = events[index]
        where = f"{os.path.relpath(path)}:{line}"
        index += 1
        if kind == "run":
            n += 1
            expected = None
            if index < len(events) and events[index][1] == "output":
                expected = events[index][2]
                index += 1
            script.append(f'N={n}; CURRENT="{where}"; echo "[{n}] {where}"')
            script.append(f'{{\n{text}\n}} > "$OUT/{n}.out" 2> "$OUT/{n}.err"')
            if expected is not None:
                with open(os.path.join(out, f"{n}.exp"), "w", encoding="utf-8") as f:
                    f.write(expected + "\n")
                script.append(
                    f'if ! diff -u <(sed \'s/[[:space:]]*$//\' "$OUT/{n}.exp") <(sed \'s/[[:space:]]*$//\' "$OUT/{n}.out") > "$OUT/{n}.diff"; then '
                    f'echo "The output of the block at {where} is not the output the document shows (- the document, + what it printed):" >&2; cat "$OUT/{n}.diff" >&2; echo "--- stderr" >&2; tail -n 20 "$OUT/{n}.err" >&2; exit 1; fi'
                )
            run += 1
        elif kind == "background":
            n += 1
            script.append(f'N={n}; CURRENT="{where}"; echo "[{n}] {where} (in the background)"')
            script.append(f'( {{\n{text}\n}} ) > "$OUT/{n}.log" 2>&1 &\nBG+=($!)\n# Not a job of this shell any more: it is stopped by stopbg, and the shell must not print its "Terminated" notice.\ndisown')
            run += 1
        elif kind == "documented":
            documented.append((where, previous))
        elif kind == "directive":
            word, _, argument = text.partition(" ")
            if word == "wait-for":
                script.append(
                    f'echo "waiting for {argument}"; ok=0; for _ in $(seq 1 180); do curl -fsS -o /dev/null "{argument}" 2>/dev/null && {{ ok=1; break; }}; '
                    f'for p in ${{BG[@]+"${{BG[@]}}"}}; do kill -0 "$p" 2>/dev/null || {{ echo "A background block ended while waiting for {argument}." >&2; exit 1; }}; done; sleep 1; done; '
                    f'[ "$ok" = 1 ] || {{ echo "{argument} did not answer within 180 seconds." >&2; exit 1; }}'
                )
            elif word == "stop-background":
                script.append("stopbg")
            else:
                raise SystemExit(f"{where}: unknown directive {word}")
        elif kind == "output":
            raise SystemExit(f"{where}: a `text output` block must directly follow a `bash run` block.")
    return "\n".join(script) + "\n", run, documented


def main():
    documents = sys.argv[1:]
    if not documents:
        raise SystemExit(__doc__)
    with tempfile.TemporaryDirectory(prefix="eolent-tutorial-") as out:
        script, run, documented = build(documents, out)
        path = os.path.join(out, "run.sh")
        with open(path, "w", encoding="utf-8") as f:
            f.write(script)
        # `exec bash` with the script as a file: one shell session, so cd, variables and functions carry from block to block.
        code = subprocess.call(["bash", path])
    if code != 0:
        print(f"The documents fail: {run} blocks to run, the run stopped.", file=sys.stderr)
        sys.exit(code)
    print(f"{run} blocks of the documents ran and printed what the documents show.")
    print(f"{len(documented)} blocks are documented only:")
    for where, why in documented:
        print(f"  {where}  {why[:110]}")


main()

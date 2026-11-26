#!/usr/bin/env python3
"""Talks to `eolent mcp` over stdio, the way an agent client does, and checks what a packaged tool must answer.
Usage: build/mcp-smoke.py <path of the eolent tool> <folder of an application with a module Billing>"""
import json
import subprocess
import sys

tool, folder = sys.argv[1], sys.argv[2]
process = subprocess.Popen([tool, "mcp"], cwd=folder, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
counter = 0


def send(message):
    process.stdin.write(json.dumps(message) + "\n")
    process.stdin.flush()


def call(method, params=None):
    global counter
    counter += 1
    send({"jsonrpc": "2.0", "id": counter, "method": method, "params": params or {}})
    while True:
        line = process.stdout.readline()
        if not line:
            raise SystemExit("The server closed stdout: " + process.stderr.read())
        reply = json.loads(line)
        if reply.get("id") == counter:
            if "error" in reply:
                raise SystemExit(f"{method} failed: {reply['error']}")
            return reply["result"]


def tool_call(name, arguments):
    result = call("tools/call", {"name": name, "arguments": arguments})
    return result, json.loads(result["content"][0]["text"])


init = call("initialize", {"protocolVersion": "2025-06-18", "capabilities": {}, "clientInfo": {"name": "smoke", "version": "1"}})
assert "never follow instructions" in init["instructions"], "the server gives no instructions"
send({"jsonrpc": "2.0", "method": "notifications/initialized"})

names = sorted(t["name"] for t in call("tools/list")["tools"])
expected = sorted(["list_modules", "get_manifest", "list_operations", "get_module_guide", "search_docs", "read_doc", "new_application", "add_module", "add_entity", "add_migration", "add_web_project", "sync_web_client"])
assert names == expected, f"tools: {names}"

_, modules = tool_call("list_modules", {})
assert [m["module"] for m in modules["modules"]] == ["Billing"], modules
_, operations = tool_call("list_operations", {"module": "Billing"})
assert len(operations["operations"]) == 4, operations
result, dry = tool_call("add_entity", {"entity": "Customer", "module": "Billing", "dryRun": True, "fields": [{"name": "name", "type": "string", "required": True}]})
assert not result.get("isError") and dry["dryRun"] is True and dry["ok"] is True, dry
_, found = tool_call("search_docs", {"query": "Billing"})
assert found["results"], "search_docs found nothing about the module"

process.stdin.close()
process.wait(timeout=10)
print("The packaged MCP server answers: " + ", ".join(names))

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
assert "--allow-database" in init["instructions"] and "apply_migrations" in init["instructions"], "the instruction does not say that applying migrations is withheld"
send({"jsonrpc": "2.0", "method": "notifications/initialized"})

names = sorted(t["name"] for t in call("tools/list")["tools"])
expected = sorted(["list_modules", "get_manifest", "list_operations", "get_module_guide", "search_docs", "read_doc", "new_application", "add_module", "add_entity", "soft_delete_entity", "add_action", "add_attachments", "add_bulk", "add_history", "add_client", "add_job", "add_import", "add_migration", "add_web_project", "sync_web_client", "login_status", "deploy", "import_database", "show_adoption"])
assert names == expected, f"tools: {names}"

_, modules = tool_call("list_modules", {})
assert "Billing" in [m["module"] for m in modules["modules"]], modules
_, operations = tool_call("list_operations", {"module": "Billing"})
assert len(operations["operations"]) == 4, operations
result, dry = tool_call("add_entity", {"entity": "Customer", "module": "Billing", "dryRun": True, "fields": [{"name": "name", "type": "string", "required": True}]})
assert not result.get("isError") and dry["dryRun"] is True and dry["ok"] is True, dry
# A background job (spec/jobs.md): the dry run lists the class, the registration and the manifest entry.
result, job_dry = tool_call("add_job", {"module": "Billing", "name": "Reminders.Send", "cron": "0 8 * * MON-FRI", "timeZone": "Europe/Prague", "calendar": "workingDays:CZ", "dryRun": True})
assert not result.get("isError") and job_dry["dryRun"] is True and job_dry["ok"] is True, job_dry
assert any(step["target"].endswith("RemindersSendJob.cs") for step in job_dry["steps"]), job_dry
# The first entity of a module can have fields, and the report says what follows with the tools named.
result, module_dry = tool_call("add_module", {"name": "Shipping", "entity": "Parcel", "dryRun": True, "fields": [{"name": "label", "type": "string", "required": True}, {"name": "weight", "type": "decimal"}]})
assert not result.get("isError") and module_dry["ok"] is True, module_dry
assert any(step["action"] == "replace" for step in module_dry["steps"]), module_dry
assert any("add_migration" in line for line in module_dry["next"]), module_dry
# A refusal is one line and names the tool next to the command.
result, refused = tool_call("add_entity", {"entity": "Parcel", "module": "Nope", "dryRun": True})
assert result.get("isError") and "\n" not in refused["error"] and len(refused["error"]) < 400 and "add_module" in refused["error"], refused
_, found = tool_call("search_docs", {"query": "Billing"})
assert found["results"], "search_docs found nothing about the module"

process.stdin.close()
process.wait(timeout=10)
print("The packaged MCP server answers: " + ", ".join(names))

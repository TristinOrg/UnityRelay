"""Read-only smoke test for an already running Relay and connected Unity editors.

Usage: python tools/test-ai.py path/to/UnityRelay.exe ProjectA [ProjectB ...] [--tokens]
Only --tokens requires tiktoken and its o200k_base encoding. This does not install packages.
"""
import argparse
import concurrent.futures
import json
import os
from pathlib import Path
import subprocess
import uuid


parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("exe", type=Path)
parser.add_argument("projects", nargs="+")
parser.add_argument("--tokens", action="store_true")
args = parser.parse_args()
exe = args.exe.resolve(strict=True)
env = os.environ.copy()
env.pop("UNITY_RELAY_MAX_CHARS", None)
env.pop("UNITY_RELAY_SESSION", None)
scope = "smoke-" + uuid.uuid4().hex[:12]
encoding = None
if args.tokens:
    import tiktoken
    encoding = tiktoken.get_encoding("o200k_base")


def run(*command, success=True):
    result = subprocess.run([exe, *command], input='{"action":"get_active"}', env=env,
                            encoding="utf-8", capture_output=True, timeout=75)
    line = result.stdout.strip()
    data = json.loads(line)
    if (result.returncode == 0) != success or data["ok"] != success:
        raise RuntimeError((command, result.returncode, data.get("error")))
    return data, len(encoding.encode_ordinary(line)) if encoding else len(line)


def verify(project):
    editor = run("status", project)[0]["data"]
    assert editor["state"] == "Connected", editor["state"]
    name = editor["project"]
    identity = run("resolve", editor["path"])[0]["data"]
    assert identity["pid"] == editor["pid"]
    context, context_size = run("context", project, "--fields", "ready,scene", "--session", scope)
    assert context["data"]["pid"] == editor["pid"] and "unity" not in context["data"]
    tools, size = run("tools", project, "--session", scope)
    raw, raw_size = run("tools", project, "--raw")
    assert raw["data"]["instance"] == tools["instance"]
    assert "manage_scene" in tools["data"]["tools"] and size < raw_size
    schema, schema_size = run("tools", project, "--schema", "manage_scene", "--session", scope)
    assert schema["data"]["schema"]["name"] == "manage_scene"
    match, search_size = run("tools", project, "--search", "SCENE", "--session", scope)
    assert match["data"]["tools"] == [n for n in tools["data"]["tools"] if "scene" in n.lower()]
    params, params_size = run("tools", project, "--params", "manage_scene", "--session", scope)
    assert "get_active" in params["data"]["params"]["action"]["enum"] and params_size < schema_size
    assert params["data"]["instance"] == tools["instance"]
    assert run("tools", project, "--max-chars", "128")[0]["truncated"]
    key = scope + "-" + str(editor["pid"])
    before = run("activity", project, "--last", "1")[0]["data"]["total"]
    call = ("call", project, "manage_scene", "--args", "-", "--id", key, "--session", scope,
            "--wait", "--timeout", "60", "--fields", "path,isDirty")
    report, call_size = run(*call)
    assert report["instance"] == tools["instance"] and report["requestId"] == key
    assert report["status"] == "Succeeded" and "isDirty" in report["data"]
    duplicate = run(*call, success=False)[0]
    assert "Duplicate" in duplicate["error"] and duplicate["requestId"] == key
    assert duplicate["status"] == "Rejected" and duplicate["sent"] is False
    request = run("request", key)[0]["data"]
    assert request["status"] == "Succeeded" and request["instance"] == report["instance"]
    assert request["source"] == "cli"
    assert run("request", key, "--result", success=False)[0]["status"] == "Succeeded"
    saved, _ = run("call", project, "manage_scene", "--args", "-", "--keep-result",
                   "--fields", "path", "--session", scope)
    assert saved["retained"] and "isDirty" not in saved["data"]
    reread, _ = run("request", saved["requestId"], "--result", "--fields", "path,isDirty")
    assert reread["instance"] == report["instance"] and "isDirty" in reread["data"]
    assert reread["data"]["path"] == saved["data"]["path"]
    assert run("request", saved["requestId"], "--result", "--raw")[0]["data"]["result"]["content"]
    page = run("activity", project, "--since", str(before))[0]["data"]
    assert page["total"] > before and page["entries"]
    print(name, "o200k_base tokens" if encoding else "characters",
          dict(raw_tools=raw_size, tools=size, search=search_size, schema=schema_size,
               params=params_size, context=context_size, call=call_size))
    return tools["instance"]


snapshot = json.loads(subprocess.check_output([exe, "watch", "--all", "--once"], encoding="utf-8", timeout=20))
cursor = str(snapshot["id"])
if {editor["project"] for editor in snapshot["editors"]} == set(args.projects):
    ready = run("wait", "--all", "--timeout", "60")[0]["data"]["reports"]
    assert {item["editor"]["pid"] for item in ready} == {editor["pid"] for editor in snapshot["editors"]}
    assert all(item["ready"] for item in ready)
with concurrent.futures.ThreadPoolExecutor(max_workers=4) as pool:
    instances = list(pool.map(verify, args.projects))
assert len(set(instances)) == len(instances)
events = subprocess.check_output([exe, "watch", "--all", "--once", "--since", cursor],
                                 encoding="utf-8", timeout=20)
assert any(json.loads(line)["event"] == "activity" for line in events.splitlines())
print("Routing, receipts, result retention, projection, activity and watch passed.")

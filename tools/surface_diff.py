"""Compare this add-in's tool list with the AI Samurai reference capture.

    python -I -X utf8 tools/surface_diff.py [--url http://localhost:48884/mcp/]

Needs Revit open with the MCP connection started, and docs/reference/tools.json (kept out of git).
Reports, per reference tool: missing, or present with argument differences (names, required, types).
Exit code 0 when every reference tool that is in scope is present with the same arguments.
"""
import argparse
import json
import pathlib
import sys
import urllib.request

# Nothing is left out: the online-library tools are served by the office's own shared library.
OUT_OF_SCOPE = set()


def rpc(url, method, params=None):
    body = json.dumps({"jsonrpc": "2.0", "id": 1, "method": method, "params": params or {}}).encode()
    request = urllib.request.Request(url, body, {"Content-Type": "application/json"})
    with urllib.request.urlopen(request, timeout=30) as response:
        answer = json.load(response)
    if "error" in answer:
        raise SystemExit(f"{method}: {answer['error']}")
    return answer["result"]


def arguments(tool):
    schema = tool.get("inputSchema") or {}
    properties = schema.get("properties") or {}
    return ({name: (p.get("type") if isinstance(p, dict) else None) for name, p in properties.items()},
            set(schema.get("required") or []))


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--url", default="http://localhost:48884/mcp/")
    options = parser.parse_args()

    root = pathlib.Path(__file__).resolve().parent.parent
    reference_path = root / "docs" / "reference" / "tools.json"
    if not reference_path.exists():
        raise SystemExit(f"{reference_path} is missing: capture the reference first.")
    reference = {t["name"]: t for t in json.loads(reference_path.read_text(encoding="utf-8"))["tools"]}

    rpc(options.url, "initialize", {"protocolVersion": "2025-06-18", "capabilities": {},
                                    "clientInfo": {"name": "surface-diff", "version": "1"}})
    ours = {t["name"]: t for t in rpc(options.url, "tools/list")["tools"]}

    missing, different, same = [], [], []
    for name in sorted(reference):
        if name in OUT_OF_SCOPE:
            continue
        if name not in ours:
            missing.append(name)
            continue
        ref_args, ref_required = arguments(reference[name])
        our_args, our_required = arguments(ours[name])
        notes = []
        for arg in sorted(set(ref_args) - set(our_args)):
            notes.append(f"argument '{arg}' missing")
        for arg in sorted(set(our_args) - set(ref_args)):
            notes.append(f"extra argument '{arg}'")
        for arg in sorted(set(ref_args) & set(our_args)):
            if ref_args[arg] != our_args[arg]:
                notes.append(f"'{arg}' is {our_args[arg]}, reference {ref_args[arg]}")
        if ref_required != our_required:
            notes.append(f"required {sorted(our_required)}, reference {sorted(ref_required)}")
        (different if notes else same).append((name, notes))

    extra = sorted(set(ours) - set(reference))
    in_scope = len(reference) - len(OUT_OF_SCOPE & set(reference))

    print(f"Reference tools in scope: {in_scope}   same: {len(same)}   different: {len(different)}   missing: {len(missing)}")
    if different:
        print("\nDifferent arguments:")
        for name, notes in different:
            print(f"  {name}: " + "; ".join(notes))
    if missing:
        print("\nMissing:")
        for name in missing:
            print(f"  {name}")
    if extra:
        print(f"\nOnly in this add-in ({len(extra)}): " + ", ".join(extra))
    return 0 if not missing and not different else 1


if __name__ == "__main__":
    sys.exit(main())

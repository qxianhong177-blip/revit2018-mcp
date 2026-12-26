# -*- coding: utf-8 -*-
"""Zero-dependency auto-configurator for Revit 2018 Bridge MCP clients (DSH / Cursor / Claude Desktop)."""
import argparse
import datetime
import json
import os
import re
import shutil
import sys


def backup_file(path):
    if os.path.isfile(path):
        ts = datetime.datetime.now().strftime("%Y%m%d_%H%M%S")
        bak = f"{path}.bak_{ts}"
        shutil.copy2(path, bak)
        return bak
    return None


def upsert_json_client(cfg_path, py_exe, mcp_py, token, dry_run=False):
    if dry_run:
        return f"[DryRun] Would merge revit2018-bridge into {cfg_path}"
    os.makedirs(os.path.dirname(cfg_path), exist_ok=True)
    data = {}
    if os.path.isfile(cfg_path):
        backup_file(cfg_path)
        try:
            with open(cfg_path, "r", encoding="utf-8-sig") as f:
                raw = f.read().strip()
                if raw:
                    data = json.loads(raw)
        except Exception as e:
            return f"[SKIP] Could not parse existing JSON at {cfg_path}: {e}"
    if not isinstance(data, dict):
        return f"[SKIP] Unexpected JSON root type in {cfg_path}"

    servers = data.setdefault("mcpServers", {})
    if not isinstance(servers, dict):
        return f"[SKIP] mcpServers is not an object in {cfg_path}"

    env = {"REVIT_BRIDGE_URL": "http://127.0.0.1:48884"}
    if token:
        env["REVIT_BRIDGE_TOKEN"] = token
    servers["revit2018-bridge"] = {
        "command": py_exe,
        "args": [mcp_py],
        "env": env,
    }
    with open(cfg_path, "w", encoding="utf-8", newline="\n") as f:
        json.dump(data, f, ensure_ascii=False, indent=2)
        f.write("\n")
    return f"[OK] Configured {cfg_path} (backup saved if file existed)"


def upsert_dsh_yaml(cfg_path, py_exe, mcp_py, dry_run=False):
    if dry_run:
        return f"[DryRun] Would configure revit2018-bridge in {cfg_path}"
    os.makedirs(os.path.dirname(cfg_path), exist_ok=True)
    py_esc = py_exe.replace("\\", "\\\\")
    mcp_esc = mcp_py.replace("\\", "\\\\")
    server_block = (
        "      revit2018-bridge:\n"
        "        enabled: true\n"
        "        transport: stdio\n"
        f'        command: "{py_esc}"\n'
        "        args:\n"
        f'          - "{mcp_esc}"\n'
        "        env:\n"
        '          REVIT_BRIDGE_URL: "http://127.0.0.1:48884"\n'
        "        toolCallTimeoutMs: 120000\n"
        "        startupTimeoutMs: 15000\n"
    )

    if not os.path.isfile(cfg_path):
        full = (
            "plugins:\n"
            "  - id: mcp-manager\n"
            '    name: "@deepseek-ai/dsh-mcp-manager"\n'
            "    config:\n"
            "      servers:\n"
            + server_block
        )
        with open(cfg_path, "w", encoding="utf-8", newline="\n") as f:
            f.write(full)
        return f"[OK] Created {cfg_path}"

    backup_file(cfg_path)
    with open(cfg_path, "r", encoding="utf-8-sig") as f:
        text = f.read()

    # Case 1: revit2018-bridge already configured -> update command & args cleanly
    if re.search(r"^\s+revit2018-bridge\s*:", text, flags=re.MULTILINE):
        m = re.search(r"^([ \t]+)revit2018-bridge\s*:\s*$", text, flags=re.MULTILINE)
        if m:
            indent = m.group(1)
            start = m.start()
            rest = text[m.end():]
            # Find end of this server block (next line with <= len(indent) spaces and non-blank)
            end_rel = len(rest)
            for lm in re.finditer(r"\n([ \t]*)\S", rest):
                if len(lm.group(1)) <= len(indent):
                    end_rel = lm.start()
                    break
            reindented = (
                f"{indent}revit2018-bridge:\n"
                f"{indent}  enabled: true\n"
                f"{indent}  transport: stdio\n"
                f'{indent}  command: "{py_esc}"\n'
                f"{indent}  args:\n"
                f'{indent}    - "{mcp_esc}"\n'
                f"{indent}  env:\n"
                f'{indent}    REVIT_BRIDGE_URL: "http://127.0.0.1:48884"\n'
                f"{indent}  toolCallTimeoutMs: 120000\n"
                f"{indent}  startupTimeoutMs: 15000"
            )
            new_text = text[:start] + reindented + rest[end_rel:]
            with open(cfg_path, "w", encoding="utf-8", newline="\n") as f:
                f.write(new_text)
            return f"[OK] Updated existing revit2018-bridge entry in {cfg_path}"

    # Case 2: mcp-manager has a servers: section
    sm = re.search(r"^([ \t]+)servers\s*:\s*$", text, flags=re.MULTILINE)
    if sm:
        indent = sm.group(1) + "  "
        ins = (
            f"\n{indent}revit2018-bridge:\n"
            f"{indent}  enabled: true\n"
            f"{indent}  transport: stdio\n"
            f'{indent}  command: "{py_esc}"\n'
            f"{indent}  args:\n"
            f'{indent}    - "{mcp_esc}"\n'
            f"{indent}  env:\n"
            f'{indent}    REVIT_BRIDGE_URL: "http://127.0.0.1:48884"\n'
            f"{indent}  toolCallTimeoutMs: 120000\n"
            f"{indent}  startupTimeoutMs: 15000"
        )
        new_text = text[:sm.end()] + ins + text[sm.end():]
        with open(cfg_path, "w", encoding="utf-8", newline="\n") as f:
            f.write(new_text)
        return f"[OK] Added revit2018-bridge to existing mcp-manager servers in {cfg_path}"

    # Case 3: append mcp-manager plugin block under plugins: (or at EOF)
    pm = re.search(r"^plugins\s*:\s*$", text, flags=re.MULTILINE)
    plugin_block = (
        "\n  - id: mcp-manager\n"
        '    name: "@deepseek-ai/dsh-mcp-manager"\n'
        "    config:\n"
        "      servers:\n"
        "        revit2018-bridge:\n"
        "          enabled: true\n"
        "          transport: stdio\n"
        f'          command: "{py_esc}"\n'
        "          args:\n"
        f'            - "{mcp_esc}"\n'
        "          env:\n"
        '            REVIT_BRIDGE_URL: "http://127.0.0.1:48884"\n'
        "          toolCallTimeoutMs: 120000\n"
        "          startupTimeoutMs: 15000\n"
    )
    if pm:
        new_text = text[:pm.end()] + plugin_block + text[pm.end():]
    else:
        sep = "" if text.endswith("\n") else "\n"
        new_text = text + sep + "plugins:" + plugin_block
    with open(cfg_path, "w", encoding="utf-8", newline="\n") as f:
        f.write(new_text)
    return f"[OK] Appended mcp-manager + revit2018-bridge to {cfg_path}"


def detect_clients():
    home = os.path.expanduser("~")
    appdata = os.environ.get("APPDATA") or ""
    found = []

    dsh_dir = os.path.join(home, ".dsh")
    if os.path.isdir(dsh_dir):
        found.append(("DeepSeek Harness (dsh)", "dsh", os.path.join(dsh_dir, "profiles", "desktop", "cordis.patch.yml")))

    cursor_dir = os.path.join(home, ".cursor")
    if os.path.isdir(cursor_dir):
        found.append(("Cursor", "json", os.path.join(cursor_dir, "mcp.json")))

    if appdata:
        claude_dir = os.path.join(appdata, "Claude")
        if os.path.isdir(claude_dir):
            found.append(("Claude Desktop", "json", os.path.join(claude_dir, "claude_desktop_config.json")))

    return found


def main():
    try:
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    except Exception:
        pass
    parser = argparse.ArgumentParser()
    parser.add_argument("--python", required=True)
    parser.add_argument("--mcp", required=True)
    parser.add_argument("--token", default="")
    parser.add_argument("--detect-only", action="store_true")
    parser.add_argument("--dry-run", action="store_true")
    args = parser.parse_args()

    clients = detect_clients()
    if not clients:
        print("NO_CLIENTS_DETECTED")
        return 0

    if args.detect_only:
        for name, _, path in clients:
            print(f"{name} -> {path}")
        return 0

    for name, kind, path in clients:
        if kind == "json":
            msg = upsert_json_client(path, args.python, args.mcp, args.token, dry_run=args.dry_run)
        else:
            msg = upsert_dsh_yaml(path, args.python, args.mcp, dry_run=args.dry_run)
        print(f"{name}: {msg}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

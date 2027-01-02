# -*- coding: utf-8 -*-
"""Zero-dependency auto-configurator & inspector for Revit 2018 Bridge MCP clients.

Supports:
  - DeepSeek Harness (dsh)
  - Cursor
  - Claude Desktop
  - Cline (VS Code extension)
  - Trae / Trae CN
  - Cherry Studio (if mcp.json present)
"""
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


def _format_dsh_entry(indent, py_esc, mcp_esc, token=""):
    lines = [
        f"{indent}revit2018-bridge:",
        f"{indent}  enabled: true",
        f"{indent}  transport: stdio",
        f'{indent}  command: "{py_esc}"',
        f"{indent}  args:",
        f'{indent}    - "{mcp_esc}"',
        f"{indent}  env:",
        f'{indent}    REVIT_BRIDGE_URL: "http://127.0.0.1:48884"',
    ]
    if token:
        lines.append(f'{indent}    REVIT_BRIDGE_TOKEN: "{token}"')
    lines.extend([
        f"{indent}  toolCallTimeoutMs: 120000",
        f"{indent}  startupTimeoutMs: 15000",
    ])
    return "\n".join(lines)


def _dsh_bundle_status(cfg_path, raw_patch=""):
    """Check whether the sibling DSH profile package.json enables the revit2018-mcp bundle."""
    prof_dir = os.path.dirname(cfg_path)
    pkg_path = os.path.join(prof_dir, "package.json")
    installed = False
    if os.path.isfile(pkg_path):
        try:
            with open(pkg_path, "r", encoding="utf-8-sig") as f:
                pkg = json.load(f)
            if isinstance(pkg, dict):
                bundles = (pkg.get("dsh") or {}).get("profile", {}).get("bundles")
                if isinstance(bundles, list) and "revit2018-mcp" in bundles:
                    installed = True
        except Exception:
            pass
    if not installed:
        return False, False
    # Check whether cordis.patch.yml explicitly disables id: revit2018-mcp
    if raw_patch:
        m = re.search(r"^([ \t]*)-[ \t]+id\s*:\s*['\"]?revit2018-mcp['\"]?[ \t]*$", raw_patch, flags=re.MULTILINE)
        if m:
            indent = m.group(1)
            rest = raw_patch[m.end():]
            end_rel = len(rest)
            for lm in re.finditer(r"\n([ \t]*)\S", rest):
                if len(lm.group(1)) <= len(indent):
                    end_rel = lm.start()
                    break
            blk = rest[:end_rel]
            if re.search(r"^\s+disabled\s*:\s*true\b", blk, flags=re.MULTILINE | re.IGNORECASE):
                return True, False
    return True, True


def _extract_dsh_manual_bridge(raw):
    """Return (found, enabled, block_text) for a manual revit2018-bridge entry in cordis.patch.yml."""
    m = re.search(r"^([ \t]+)revit2018-bridge\s*:[ \t]*$", raw, flags=re.MULTILINE)
    if not m:
        return False, False, ""
    indent = m.group(1)
    rest = raw[m.end():]
    end_rel = len(rest)
    for lm in re.finditer(r"\n([ \t]*)\S", rest):
        if len(lm.group(1)) <= len(indent):
            end_rel = lm.start()
            break
    block = rest[:end_rel]
    disabled = bool(re.search(r"^\s+enabled\s*:\s*false\b", block, flags=re.MULTILINE | re.IGNORECASE))
    return True, (not disabled), block


def upsert_dsh_yaml(cfg_path, py_exe, mcp_py, token="", dry_run=False):
    existing_raw = ""
    if os.path.isfile(cfg_path):
        try:
            with open(cfg_path, "r", encoding="utf-8-sig") as f:
                existing_raw = f.read()
        except Exception:
            existing_raw = ""
    _, bundle_enabled = _dsh_bundle_status(cfg_path, existing_raw)
    has_manual, manual_enabled, _ = _extract_dsh_manual_bridge(existing_raw)
    if bundle_enabled:
        if manual_enabled:
            return (
                f"[WARN] DSH profile enables revit2018-mcp bundle AND has a manual revit2018-bridge entry in {cfg_path}; "
                "skipped writing a duplicate. Remove the manual revit2018-bridge block or disable the bundle to avoid serverName collision."
            )
        prefix = "[DryRun] " if dry_run else "[OK] "
        return f"{prefix}DSH profile already enables revit2018-mcp bundle (skipped duplicate mcp-manager entry for {cfg_path})"
    if dry_run:
        return f"[DryRun] Would configure revit2018-bridge in {cfg_path}"
    os.makedirs(os.path.dirname(cfg_path), exist_ok=True)
    py_esc = py_exe.replace("\\", "\\\\")
    mcp_esc = mcp_py.replace("\\", "\\\\")

    if not os.path.isfile(cfg_path):
        full = (
            "- id: mcp-manager\n"
            '  name: "@deepseek-ai/dsh-mcp-manager"\n'
            "  config:\n"
            "    servers:\n"
            + _format_dsh_entry("      ", py_esc, mcp_esc, token)
            + "\n"
        )
        with open(cfg_path, "w", encoding="utf-8", newline="\n") as f:
            f.write(full)
        return f"[OK] Created {cfg_path}"

    backup_file(cfg_path)
    with open(cfg_path, "r", encoding="utf-8-sig") as f:
        text = f.read()

    # Case 1: revit2018-bridge already configured -> update cleanly in-place
    m = re.search(r"^([ \t]+)revit2018-bridge\s*:[ \t]*$", text, flags=re.MULTILINE)
    if m:
        indent = m.group(1)
        start = m.start()
        rest = text[m.end():]
        end_rel = len(rest)
        for lm in re.finditer(r"\n([ \t]*)\S", rest):
            if len(lm.group(1)) <= len(indent):
                end_rel = lm.start()
                break
        reindented = _format_dsh_entry(indent, py_esc, mcp_esc, token)
        new_text = text[:start] + reindented + rest[end_rel:]
        with open(cfg_path, "w", encoding="utf-8", newline="\n") as f:
            f.write(new_text)
        return f"[OK] Updated existing revit2018-bridge entry in {cfg_path}"

    # Case 2: mcp-manager has a servers: section
    sm = re.search(r"^([ \t]+)servers\s*:[ \t]*$", text, flags=re.MULTILINE)
    if sm:
        indent = sm.group(1) + "  "
        ins = "\n" + _format_dsh_entry(indent, py_esc, mcp_esc, token)
        new_text = text[:sm.end()] + ins + text[sm.end():]
        with open(cfg_path, "w", encoding="utf-8", newline="\n") as f:
            f.write(new_text)
        return f"[OK] Added revit2018-bridge to existing mcp-manager servers in {cfg_path}"

    # Case 3: append mcp-manager plugin block under plugins: (if present) or top-level YAML array (DSH default)
    pm = re.search(r"^plugins\s*:[ \t]*$", text, flags=re.MULTILINE)
    if pm:
        plugin_block = (
            "\n  - id: mcp-manager\n"
            '    name: "@deepseek-ai/dsh-mcp-manager"\n'
            "    config:\n"
            "      servers:\n"
            + _format_dsh_entry("        ", py_esc, mcp_esc, token)
            + "\n"
        )
        new_text = text[:pm.end()] + plugin_block + text[pm.end():]
    else:
        sep = "" if text.endswith("\n") else "\n"
        top_block = (
            "- id: mcp-manager\n"
            '  name: "@deepseek-ai/dsh-mcp-manager"\n'
            "  config:\n"
            "    servers:\n"
            + _format_dsh_entry("      ", py_esc, mcp_esc, token)
            + "\n"
        )
        new_text = text + sep + top_block
    with open(cfg_path, "w", encoding="utf-8", newline="\n") as f:
        f.write(new_text)
    return f"[OK] Appended mcp-manager + revit2018-bridge to {cfg_path}"


def detect_clients(home=None, appdata=None):
    home = home if home is not None else os.path.expanduser("~")
    appdata = appdata if appdata is not None else (os.environ.get("APPDATA") or "")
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

        cline_dir = os.path.join(appdata, "Code", "User", "globalStorage", "saoudrizwan.claude-dev", "settings")
        if os.path.isdir(cline_dir):
            found.append(("Cline (VS Code)", "json", os.path.join(cline_dir, "cline_mcp_settings.json")))

        for trae_name in ("Trae", "Trae CN"):
            trae_dir = os.path.join(appdata, trae_name, "User")
            if os.path.isdir(trae_dir):
                found.append((trae_name, "json", os.path.join(trae_dir, "mcp.json")))

        cherry_dir = os.path.join(appdata, "CherryStudio")
        cherry_cfg = os.path.join(cherry_dir, "mcp.json")
        if os.path.isfile(cherry_cfg):
            found.append(("Cherry Studio", "json", cherry_cfg))

    return found


def inspect_client_configs(expected_mcp_py=None, home=None, appdata=None):
    """Read-only inspection of detected AI client MCP configs (used by revit_doctor.py)."""
    exp_norm = os.path.normcase(os.path.abspath(expected_mcp_py)) if expected_mcp_py else None
    results = []
    for name, kind, path in detect_clients(home=home, appdata=appdata):
        entry = {"name": name, "kind": kind, "path": path, "exists": os.path.isfile(path), "configured": False, "issues": []}
        raw = ""
        if os.path.isfile(path):
            try:
                with open(path, "r", encoding="utf-8-sig") as f:
                    raw = f.read()
            except Exception as e:
                entry["issues"].append(f"无法读取配置文件: {e}")
                results.append(entry)
                continue
        elif kind != "dsh":
            results.append(entry)
            continue

        if kind == "json":
            try:
                data = json.loads(raw) if raw.strip() else {}
                srv = (data.get("mcpServers") or {}).get("revit2018-bridge")
                if isinstance(srv, dict):
                    entry["configured"] = True
                    cmd = str(srv.get("command") or "")
                    args = srv.get("args") or []
                    mcp_arg = str(args[0]) if isinstance(args, list) and args else ""
                    if cmd and "windowsapps" in cmd.lower():
                        entry["issues"].append("command 指向 Windows Store Python 空壳")
                    elif cmd and os.path.sep in cmd and not os.path.isfile(cmd):
                        entry["issues"].append(f"Python 不存在: {cmd}")
                    if mcp_arg:
                        if not os.path.isfile(mcp_arg):
                            entry["issues"].append(f"MCP 脚本不存在: {mcp_arg}")
                        elif exp_norm and os.path.normcase(os.path.abspath(mcp_arg)) != exp_norm:
                            entry["issues"].append(f"指向其他目录的旧脚本: {mcp_arg}")
                    else:
                        entry["issues"].append("缺少 revit2018_mcp.py 启动参数")
            except Exception as e:
                entry["issues"].append(f"JSON 格式无效: {e}")
        else:
            bundle_installed, bundle_enabled = _dsh_bundle_status(path, raw)
            has_manual, manual_enabled, block = _extract_dsh_manual_bridge(raw)
            if bundle_enabled:
                entry["configured"] = True
                prof_dir = os.path.dirname(path)
                nm_dir = os.path.join(prof_dir, "node_modules")
                bundle_mcp = os.path.join(nm_dir, "revit2018-mcp", "src", "revit2018_mcp.py")
                if os.path.isdir(nm_dir) and not os.path.isfile(bundle_mcp):
                    entry["issues"].append(f"DSH 插件包缺少 MCP 脚本: {bundle_mcp}")
                if manual_enabled:
                    entry["issues"].append(
                        "同时启用了 DSH 插件包 revit2018-mcp 与 cordis.patch.yml 手动 revit2018-bridge（会导致 serverName 冲突），请移除手动配置或禁用插件包"
                    )
            if has_manual:
                if manual_enabled:
                    entry["configured"] = True
                # Unfold YAML double-quoted backslash-newline continuations (e.g. js-yaml 80-col wrapping)
                unfolded = re.sub(r"\\[ \t]*\r?\n[ \t]*", "", block)
                cm = re.search(r'command\s*:\s*["\']?([^"\'\r\n]+)["\']?', unfolded)
                am = re.search(r'-\s*["\']?([^"\'\r\n]*revit2018_mcp\.py)["\']?', unfolded)
                if manual_enabled and cm:
                    cmd = cm.group(1).replace("\\\\", "\\").strip()
                    if "windowsapps" in cmd.lower():
                        entry["issues"].append("command 指向 Windows Store Python 空壳")
                    elif os.path.sep in cmd and not os.path.isfile(cmd):
                        entry["issues"].append(f"Python 不存在: {cmd}")
                if manual_enabled and am:
                    mcp_arg = am.group(1).replace("\\\\", "\\").strip()
                    if not os.path.isfile(mcp_arg):
                        entry["issues"].append(f"MCP 脚本不存在: {mcp_arg}")
                    elif exp_norm and os.path.normcase(os.path.abspath(mcp_arg)) != exp_norm:
                        entry["issues"].append(f"指向其他目录的旧脚本: {mcp_arg}")
        results.append(entry)
    return results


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
            msg = upsert_dsh_yaml(path, args.python, args.mcp, token=args.token, dry_run=args.dry_run)
        print(f"{name}: {msg}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())

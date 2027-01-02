# -*- coding: utf-8 -*-
"""Zero-dependency one-click diagnostics (doctor) for Revit 2018 Bridge MCP v5.2.0."""
import argparse
import datetime
import json
import os
import platform
import re
import socket
import sys
import urllib.error
import urllib.parse
import urllib.request
import xml.etree.ElementTree as ET

SRC_DIR = os.path.dirname(os.path.abspath(__file__))
REPO_ROOT = os.path.dirname(SRC_DIR)
if SRC_DIR not in sys.path:
    sys.path.insert(0, SRC_DIR)

_MCP_IMPORT_ERR = None
_CFG_IMPORT_ERR = None
try:
    import revit2018_mcp as mcp_mod
except Exception as _e:
    mcp_mod = None
    _MCP_IMPORT_ERR = str(_e)

try:
    import configure_clients as cfg_mod
except Exception as _e:
    cfg_mod = None
    _CFG_IMPORT_ERR = str(_e)


def _mask_token(tok):
    if not tok:
        return "(empty)"
    if len(tok) <= 8:
        return "*" * len(tok)
    return tok[:4] + "****" + tok[-4:]


def _find_revit2018_dir():
    candidates = []
    env_dir = (os.environ.get("REVIT_2018_DIR") or "").strip()
    if env_dir:
        candidates.append(env_dir)

    if sys.platform == "win32":
        try:
            import winreg
            reg_paths = [
                r"SOFTWARE\Autodesk\Revit\2018",
                r"SOFTWARE\Autodesk\Revit\Autodesk Revit 2018",
                r"SOFTWARE\Autodesk\Revit\2018\REVIT-05:0804",
                r"SOFTWARE\Autodesk\Revit\2018\REVIT-05:0409",
            ]
            for rp in reg_paths:
                try:
                    with winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, rp) as k:
                        for vname in ("InstallationLocation", "InstallLocation", "RevitPath"):
                            try:
                                val, _ = winreg.QueryValueEx(k, vname)
                                if val:
                                    candidates.append(str(val))
                            except OSError:
                                pass
                except OSError:
                    pass
        except Exception:
            pass

    for d in ("C", "D", "E", "F"):
        candidates.extend([
            f"{d}:\\Program Files\\Autodesk\\Revit 2018",
            f"{d}:\\Autodesk\\Revit 2018",
            f"{d}:\\BIM\\Revit 2018",
            f"{d}:\\Revit 2018",
        ])

    seen = set()
    for c in candidates:
        clean = c.strip('"').rstrip("\\/")
        if not clean or clean.lower() in seen:
            continue
        seen.add(clean.lower())
        if os.path.isfile(os.path.join(clean, "RevitAPI.dll")) and os.path.isfile(os.path.join(clean, "RevitAPIUI.dll")):
            return clean
    return ""


def _http_get_json(url, headers=None, timeout=4.0):
    req = urllib.request.Request(url, headers=headers or {"Accept": "application/json"}, method="GET")
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    try:
        with opener.open(req, timeout=timeout) as resp:
            raw = resp.read().decode("utf-8", errors="replace")
            return resp.status, json.loads(raw)
    except urllib.error.HTTPError as e:
        raw = e.read().decode("utf-8", errors="replace")
        try:
            return e.code, json.loads(raw)
        except Exception:
            return e.code, {"ok": False, "error": raw}
    except Exception as e:
        return 0, {"ok": False, "error": str(e)}


def _tcp_open(host, port, timeout=1.5):
    try:
        with socket.create_connection((host, port), timeout=timeout):
            return True
    except OSError:
        return False


def _read_addin_assembly(addin_xml):
    if not os.path.isfile(addin_xml):
        return None, "manifest_missing"
    try:
        tree = ET.parse(addin_xml)
        root = tree.getroot()
        asm = root.find(".//Assembly")
        if asm is not None and asm.text:
            return asm.text.strip(), None
        return None, "assembly_tag_missing"
    except Exception as e:
        return None, f"xml_parse_error: {e}"


def run_diagnostics(base_url=None, expected_mcp_py=None, local_appdata=None, appdata=None, home=None):
    checks = []

    def add(check_id, status, title, detail, fix=""):
        checks.append({
            "id": check_id,
            "status": status,  # PASS | WARN | FAIL
            "title": title,
            "detail": detail,
            "fix": fix,
        })

    if _MCP_IMPORT_ERR:
        add("module_mcp", "FAIL", "核心模块 revit2018_mcp.py 导入", _MCP_IMPORT_ERR, "检查 src/revit2018_mcp.py 文件是否损坏或语法错误。")
    if _CFG_IMPORT_ERR:
        add("module_cfg", "FAIL", "客户端配置模块 configure_clients.py 导入", _CFG_IMPORT_ERR, "检查 src/configure_clients.py 文件是否损坏或语法错误。")

    default_url = getattr(mcp_mod, "BASE_URL", None) or (os.environ.get("REVIT_BRIDGE_URL") or "http://127.0.0.1:48884")
    url = (base_url or default_url).rstrip("/")
    parsed_url = urllib.parse.urlparse(url)
    host = parsed_url.hostname or "127.0.0.1"
    port = 48884
    url_valid = True
    try:
        if parsed_url.port is not None:
            port = parsed_url.port
        elif parsed_url.scheme == "https":
            port = 443
        elif parsed_url.scheme == "http":
            port = 80
    except ValueError as e:
        url_valid = False
        add("bridge_url", "FAIL", "桥接服务 URL 配置", f"非法端口/URL '{url}': {e}", "请将 REVIT_BRIDGE_URL 设为合法本地地址，例如 http://127.0.0.1:48884。")
    mcp_ver = mcp_mod.SERVER_INFO["version"] if mcp_mod is not None else "unknown"
    expected_mcp = os.path.abspath(expected_mcp_py or os.path.join(SRC_DIR, "revit2018_mcp.py"))
    local_app = local_appdata if local_appdata is not None else (os.environ.get("LOCALAPPDATA") or "")
    roaming_app = appdata if appdata is not None else (os.environ.get("APPDATA") or "")

    # 1. Python runtime
    py_exe = sys.executable or ""
    py_ver = platform.python_version()
    is_store_stub = "windowsapps" in py_exe.lower()
    if sys.version_info < (3, 8):
        add("python", "FAIL", "Python 版本", f"{py_ver} ({py_exe})", "请安装 Python 3.8+ 官方版本（https://www.python.org/downloads/）。")
    elif is_store_stub:
        add("python", "WARN", "Python 路径", f"{py_ver} 指向 Windows Store 路径 ({py_exe})", "建议改用官网安装的 Python 3.8+，避免 MCP 客户端启动超时。")
    else:
        add("python", "PASS", "Python 运行环境", f"Python {py_ver} ({py_exe})")

    # 2. Revit 2018 & .NET compiler & family library
    if sys.platform == "win32":
        try:
            import winreg
            with winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, r"SYSTEM\CurrentControlSet\Control\Nls\CodePage") as k:
                acp_val, _ = winreg.QueryValueEx(k, "ACP")
            host_name = platform.node() or ""
            if str(acp_val).strip() == "65001" and any(ord(ch) > 127 for ch in host_name):
                add(
                    "win_utf8_hostname",
                    "WARN",
                    "Revit 2018 启动兼容性（UTF-8 Beta + 中文计算机名）",
                    f"检测到系统开启了 UTF-8 (ACP=65001) 且计算机名含中文 ({host_name})，可能触发 Revit 2018 老版 FlexNet (adlmint_libFNP.dll) 启动闪退！",
                    "运行 intl.cpl -> 管理 -> 更改系统区域设置 -> 取消勾选「Beta: 使用 Unicode UTF-8」，或把计算机名改为纯英文后重启。",
                )
        except Exception:
            pass

    revit_dir = _find_revit2018_dir()
    if revit_dir:
        add("revit_install", "PASS", "Revit 2018 安装目录", revit_dir)
    else:
        add("revit_install", "WARN", "Revit 2018 安装目录", "未在常见路径/注册表自动找到 RevitAPI.dll", '安装时可手动指定: .\\install.ps1 -RevitDir "你的Revit 2018目录"')

    csc_path = r"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
    if sys.platform == "win32":
        if os.path.isfile(csc_path):
            add("dotnet_csc", "PASS", ".NET Framework 4.x 编译器", csc_path)
        else:
            add("dotnet_csc", "FAIL", ".NET Framework 4.x 编译器", f"未找到 {csc_path}", "请启用 Windows .NET Framework 4.6+。")

    lib_root = mcp_mod.LIBRARY_ROOT if mcp_mod is not None else (os.environ.get("REVIT_LIBRARY_ROOT") or r"C:\ProgramData\Autodesk\RVT 2018\Libraries\China")
    if os.path.isdir(lib_root):
        add("family_library", "PASS", "Revit 2018 族库目录", lib_root)
    else:
        add("family_library", "WARN", "Revit 2018 族库目录", f"未找到默认族库: {lib_root}", '在 MCP 配置 env 中设置 "REVIT_LIBRARY_ROOT" 指向本机 .rfa 族库根目录。')

    # 3. Add-in manifest & DLL
    install_dir = os.path.join(local_app, "Revit2018Bridge") if local_app else ""
    addin_xml = os.path.join(roaming_app, "Autodesk", "Revit", "Addins", "2018", "Revit2018Bridge.addin") if roaming_app else ""
    asm_path, asm_err = _read_addin_assembly(addin_xml) if addin_xml else (None, "appdata_unset")
    if asm_err:
        add("addin_manifest", "FAIL", "Revit 插件清单 (.addin)", f"未就绪 ({asm_err}): {addin_xml}", "请关闭 Revit 2018 后双击 install.bat 自动编译并注册插件。")
    else:
        if os.path.isfile(asm_path):
            sz = os.path.getsize(asm_path)
            mtime = datetime.datetime.fromtimestamp(os.path.getmtime(asm_path)).strftime("%Y-%m-%d %H:%M:%S")
            add("addin_manifest", "PASS", "Revit 插件清单与 DLL", f"{asm_path} ({sz:,} bytes, 更新于 {mtime})")
        else:
            add("addin_manifest", "FAIL", "Revit 插件 DLL 缺失", f".addin 指向的 DLL 不存在: {asm_path}", "请关闭 Revit 2018 后重新双击 install.bat 编译生成 DLL。")

    if install_dir and os.path.isdir(install_dir):
        legacy_dll = os.path.join(install_dir, "Revit2018Bridge.dll")
        v2_dll = os.path.join(install_dir, "Revit2018Bridge_v2.dll")
        if os.path.isfile(legacy_dll) and os.path.isfile(v2_dll):
            add("legacy_dll", "WARN", "历史旧版 DLL 残留", f"检测到旧文件 {legacy_dll}（当前使用 Revit2018Bridge_v2.dll）", "可忽略，或在关闭 Revit 后删除旧的 Revit2018Bridge.dll 保持目录整洁。")

    # 4. Security token
    tok_file = os.path.join(install_dir, "bridge.token") if install_dir else ""
    file_tok = ""
    if tok_file and os.path.isfile(tok_file):
        try:
            with open(tok_file, "r", encoding="utf-8") as f:
                file_tok = f.read().strip()
        except Exception:
            pass
    env_tok = (os.environ.get("REVIT_BRIDGE_TOKEN") or "").strip()
    active_tok = env_tok or file_tok
    if not active_tok:
        add("token", "FAIL", "本地安全令牌 (X-Bridge-Token)", f"未找到 {tok_file} 且未设置 REVIT_BRIDGE_TOKEN", "请运行 install.bat 自动生成 bridge.token。")
    elif env_tok and file_tok and env_tok != file_tok:
        add("token", "FAIL", "本地安全令牌不一致", f"环境变量 ({_mask_token(env_tok)}) 与 bridge.token ({_mask_token(file_tok)}) 不匹配！", "更新 MCP 客户端配置里的 REVIT_BRIDGE_TOKEN，或删除环境变量让其自动读取 bridge.token。")
    else:
        src_note = "env + bridge.token 一致" if (env_tok and file_tok) else ("bridge.token 自动读取" if file_tok else "仅环境变量")
        add("token", "PASS", "本地安全令牌 (X-Bridge-Token)", f"已加载 {_mask_token(active_tok)} ({src_note})")

    # 5. Live bridge port + /ping + /health + version match
    if url_valid:
        port_up = _tcp_open(host, port)
        if not port_up:
            add("bridge_port", "FAIL", f"本地桥接端口 ({host}:{port})", "端口未监听（连接被拒绝）", "请先启动 Autodesk Revit 2018，并在首次弹窗时点击「总是加载 (Always Load)」。")
        else:
            add("bridge_port", "PASS", f"本地桥接端口 ({host}:{port})", "TCP 端口正在监听")
            headers = {"Accept": "application/json"}
            if active_tok:
                headers["X-Bridge-Token"] = active_tok
            p_code, p_res = _http_get_json(f"{url}/ping", headers=headers)
            if p_code == 401:
                add("version_sync", "FAIL", "桥接服务 /ping 鉴权", "HTTP 401 Unauthorized（令牌不匹配或被拒绝）", "请确认 REVIT_BRIDGE_TOKEN 与 bridge.token 一致，或关闭 Revit 后重跑 install.bat。")
            elif p_code == 200 and isinstance(p_res, dict) and p_res.get("ok"):
                ping_ver = str(p_res.get("version") or "unknown")
                if mcp_ver != "unknown" and ping_ver != mcp_ver:
                    add("version_sync", "WARN", "前后端版本一致性", f"Revit 已加载 DLL 为 v{ping_ver}，而当前 Python MCP 为 v{mcp_ver}！", "关闭 Revit 2018 -> 重新双击 install.bat 编译最新 DLL -> 重启 Revit 2018。")
                else:
                    add("version_sync", "PASS", "前后端版本一致性", f"Revit DLL v{ping_ver} == Python MCP v{mcp_ver}")
            else:
                err_txt = p_res.get("error", p_res) if isinstance(p_res, dict) else p_res
                add("version_sync", "FAIL", "桥接服务 /ping 响应", f"HTTP {p_code}: {err_txt}", f"端口 {port} 可能被其他程序占用，请检查是否安装了冲突软件。")

            h_code, h_res = _http_get_json(f"{url}/health", headers=headers, timeout=6.0)
            if h_code == 401:
                add("bridge_auth", "FAIL", "桥接鉴权与主线程 (/health)", "HTTP 401 Unauthorized（令牌不匹配）", "确认客户端 REVIT_BRIDGE_TOKEN 与 bridge.token 一致，或关闭 Revit 后重跑 install.bat。")
            elif h_code == 504:
                add("bridge_auth", "WARN", "桥接鉴权与主线程 (/health)", "HTTP 504 主线程响应超时", "检查 Revit 2018 界面是否正开着弹窗、族编辑器或处于编辑模式。")
            elif h_code == 200 and isinstance(h_res, dict) and h_res.get("ok"):
                rv = h_res.get("revit_version", "Revit 2018")
                doc_info = f"当前文档: {h_res.get('doc_title')}" if h_res.get("has_document") else "当前在起始页（可用 revit_new_document 新建）"
                add("bridge_auth", "PASS", "桥接鉴权与 Revit 主线程", f"{rv} | {doc_info}")
            else:
                err_txt = h_res.get("error", h_res) if isinstance(h_res, dict) else h_res
                add("bridge_auth", "FAIL", "桥接鉴权与主线程 (/health)", f"HTTP {h_code}: {err_txt}", "查看 bridge.log 排查插件加载异常。")

    # 6. Recent bridge.log errors
    log_file = os.path.join(install_dir, "bridge.log") if install_dir else ""
    log_tail = []
    if log_file and os.path.isfile(log_file):
        try:
            with open(log_file, "r", encoding="utf-8", errors="replace") as f:
                lines = [ln.rstrip() for ln in f.readlines() if ln.strip()]
            log_tail = lines[-6:]
            recent_err = [ln for ln in log_tail if "error" in ln.lower() or "exception" in ln.lower()]
            if recent_err:
                add("bridge_log", "WARN", "插件日志 (bridge.log)", f"最近日志包含异常: {recent_err[-1][:120]}", f"打开 {log_file} 查看完整堆栈。")
            else:
                add("bridge_log", "PASS", "插件日志 (bridge.log)", f"最近记录正常: {log_tail[-1][:120]}" if log_tail else "日志文件为空")
        except Exception as e:
            add("bridge_log", "WARN", "插件日志 (bridge.log)", f"无法读取: {e}")

    # 7. AI client MCP configs (forward explicit appdata/home & guard against corrupt configs / malformed shapes!)
    client_reports = []
    client_inspect_err = None
    malformed_client_count = 0
    if cfg_mod is not None:
        try:
            raw_reports = cfg_mod.inspect_client_configs(expected_mcp_py=expected_mcp, home=home, appdata=roaming_app)
            if raw_reports is None:
                raw_reports = []
            if not isinstance(raw_reports, list):
                client_inspect_err = f"inspect_client_configs 返回了非列表结构 ({type(raw_reports).__name__})"
            else:
                for idx, entry in enumerate(raw_reports):
                    if (
                        not isinstance(entry, dict)
                        or not {"name", "configured", "path"}.issubset(entry.keys())
                        or not isinstance(entry.get("configured"), bool)
                        or not isinstance(entry.get("name"), str)
                        or not isinstance(entry.get("path"), str)
                    ):
                        malformed_client_count += 1
                        continue
                    raw_issues = entry.get("issues")
                    if raw_issues is None:
                        norm_issues = []
                    elif isinstance(raw_issues, list):
                        norm_issues = [str(x) for x in raw_issues]
                    else:
                        norm_issues = [f"malformed issues field: {raw_issues}"]
                    client_reports.append({
                        "name": entry["name"] or f"client_{idx}",
                        "configured": entry["configured"],
                        "path": entry["path"],
                        "issues": norm_issues,
                    })
                if malformed_client_count > 0 and not client_reports:
                    client_inspect_err = f"inspect_client_configs 返回了 {malformed_client_count} 条结构异常的客户端记录"
        except Exception as e:
            client_inspect_err = str(e)
    if client_inspect_err is not None:
        add("clients", "WARN", "AI 客户端 MCP 配置", f"读取客户端配置时异常: {client_inspect_err}", "检查对应客户端的 mcp.json / cordis.patch.yml 权限或格式是否损坏。")
    elif not client_reports:
        add("clients", "WARN", "AI 客户端 MCP 配置", "未探测到常见客户端配置目录（DSH/Cursor/Claude/Cline/Trae/Cherry Studio）", "若使用其他客户端，请按 README 手动粘贴 MCP JSON 配置。")
    else:
        configured = [c for c in client_reports if c.get("configured")]
        stale = [c for c in configured if c.get("issues")]
        extra_malformed = f"（另有 {malformed_client_count} 条结构异常记录已跳过）" if malformed_client_count > 0 else ""
        if not configured:
            names = ", ".join(c["name"] for c in client_reports)
            add("clients", "WARN", "AI 客户端 MCP 配置", f"检测到客户端 [{names}]，但尚未写入 revit2018-bridge{extra_malformed}", "运行 install.bat 并在最后一步按 Y 自动写入配置。")
        elif stale or malformed_client_count > 0:
            details = "; ".join(f"{c['name']}: {', '.join(c['issues'])}" for c in stale)
            detail_msg = f"已配置 {len(configured)} 个客户端，但发现隐患 -> {details}{extra_malformed}" if stale else f"已配置 {len(configured)} 个客户端{extra_malformed}"
            add("clients", "WARN", "AI 客户端 MCP 配置", detail_msg, "运行 install.bat (或 configure_clients.py) 自动刷新客户端配置并重启客户端。")
        else:
            names = ", ".join(c["name"] for c in configured)
            add("clients", "PASS", "AI 客户端 MCP 配置", f"已正确接入 {len(configured)} 个客户端: {names}")

    fail_cnt = sum(1 for c in checks if c["status"] == "FAIL")
    warn_cnt = sum(1 for c in checks if c["status"] == "WARN")
    pass_cnt = sum(1 for c in checks if c["status"] == "PASS")
    overall = "FAIL" if fail_cnt > 0 else ("WARN" if warn_cnt > 0 else "PASS")

    return {
        "ok": fail_cnt == 0,
        "overall": overall,
        "mcp_version": mcp_ver,
        "tool_count": len(mcp_mod.TOOLS) if mcp_mod is not None else 0,
        "repo_root": REPO_ROOT,
        "bridge_url": url,
        "counts": {"pass": pass_cnt, "warn": warn_cnt, "fail": fail_cnt},
        "checks": checks,
        "clients": client_reports,
        "log_tail": log_tail,
    }


def format_report_text(report):
    lines = [
        "==================================================================",
        f"  Revit 2018 Bridge MCP Doctor v{report['mcp_version']} ({report['tool_count']} tools)",
        f"  Overall: {report['overall']}  |  PASS={report['counts']['pass']}  WARN={report['counts']['warn']}  FAIL={report['counts']['fail']}",
        "==================================================================",
    ]
    for c in report["checks"]:
        tag = f"[{c['status']}]".ljust(6)
        lines.append(f"{tag} {c['title']}: {c['detail']}")
        if c["fix"]:
            lines.append(f"       -> 建议: {c['fix']}")
    if isinstance(report.get("clients"), list) and report["clients"]:
        lines.append("")
        lines.append("--- 检测到的 AI 客户端配置明细 ---")
        for cl in report["clients"]:
            if not isinstance(cl, dict):
                lines.append(f"  * (malformed entry: {cl!r})")
                continue
            st = "已配置" if cl.get("configured") else "未配置"
            raw_iss = cl.get("issues")
            iss_list = [str(x) for x in raw_iss] if isinstance(raw_iss, list) else ([str(raw_iss)] if raw_iss else [])
            extra = f" | 问题: {'; '.join(iss_list)}" if iss_list else ""
            lines.append(f"  * {cl.get('name', '(unknown)')} [{st}]: {cl.get('path', '')}{extra}")
    lines.append("==================================================================")
    return "\n".join(lines)


def main(argv=None):
    try:
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    except Exception:
        pass
    parser = argparse.ArgumentParser(description="One-click diagnostic tool for Revit 2018 Bridge MCP")
    parser.add_argument("--json", action="store_true", help="Output structured JSON report")
    parser.add_argument("--url", default=None, help="Override bridge URL (default http://127.0.0.1:48884)")
    args = parser.parse_args(argv)

    rep = run_diagnostics(base_url=args.url)
    if args.json:
        print(json.dumps(rep, ensure_ascii=False, indent=2))
    else:
        print(format_report_text(rep))
    return 0 if rep["ok"] else 1


if __name__ == "__main__":
    raise SystemExit(main())

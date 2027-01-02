# -*- coding: utf-8 -*-
"""CLI client v5.2.0 for Revit2018Bridge (http://127.0.0.1:48884)."""
import argparse
import json
import os
import sys
import urllib.error
import urllib.request

SRC_DIR = os.path.dirname(os.path.abspath(__file__))
if SRC_DIR not in sys.path:
    sys.path.insert(0, SRC_DIR)

BASE_URL = (os.environ.get("REVIT_BRIDGE_URL") or "http://127.0.0.1:48884").rstrip("/")


def _load_token():
    tok = (os.environ.get("REVIT_BRIDGE_TOKEN") or "").strip()
    if tok:
        return tok
    local_app = os.environ.get("LOCALAPPDATA") or ""
    if local_app:
        p = os.path.join(local_app, "Revit2018Bridge", "bridge.token")
        if os.path.isfile(p):
            try:
                with open(p, "r", encoding="utf-8") as f:
                    return f.read().strip()
            except Exception:
                pass
    return ""


def call_bridge(route, payload=None, timeout=65):
    url = BASE_URL + route
    data = None
    headers = {"Accept": "application/json"}
    tok = _load_token()
    if tok:
        headers["X-Bridge-Token"] = tok
    if payload is not None:
        data = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        headers["Content-Type"] = "application/json; charset=utf-8"
        method = "POST"
    else:
        method = "GET"
    req = urllib.request.Request(url, data=data, headers=headers, method=method)
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    try:
        with opener.open(req, timeout=timeout) as resp:
            status = getattr(resp, "status", 200)
            raw = resp.read().decode("utf-8", errors="replace")
            parsed = json.loads(raw)
            if not isinstance(parsed, dict):
                return {"ok": False, "http_status": status, "error": f"Bridge returned non-object JSON ({type(parsed).__name__})", "raw": parsed}
            if status >= 400 and "ok" not in parsed:
                parsed["ok"] = False
                parsed["http_status"] = status
            return parsed
    except urllib.error.HTTPError as e:
        raw = e.read().decode("utf-8", errors="replace")
        try:
            parsed = json.loads(raw)
            if not isinstance(parsed, dict):
                return {"ok": False, "http_status": e.code, "error": f"Non-object HTTP {e.code} JSON", "raw": parsed}
            if "ok" not in parsed:
                parsed["ok"] = False
            parsed.setdefault("http_status", e.code)
            return parsed
        except Exception:
            return {"ok": False, "http_status": e.code, "error": raw}
    except Exception as e:
        return {"ok": False, "error": str(e)}


def main():
    try:
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    except Exception:
        pass

    p = argparse.ArgumentParser(description="Revit2018Bridge CLI v5.2.0")
    sub = p.add_subparsers(dest="cmd", required=True)

    pdoc = sub.add_parser("doctor", help="Run full one-click environment, DLL, token & client diagnostics")
    pdoc.add_argument("--json", action="store_true", help="Output JSON diagnostics")

    sub.add_parser("ping")
    sub.add_parser("health")
    sub.add_parser("summary")
    sub.add_parser("spatial")
    sub.add_parser("clash")

    pbom = sub.add_parser("bom")
    pbom.add_argument("--out", dest="out_path", default=None)

    prb2 = sub.add_parser("rebar")
    prb2.add_argument("--pingfa", default=None)
    prb2.add_argument("--host-id", type=int, default=-1)
    prb2.add_argument("--category", default=None)
    prb2.add_argument("--level", default=None)
    prb2.add_argument("--dry-run", action="store_true")

    pnew = sub.add_parser("new_doc")
    pnew.add_argument("--path", default=None)
    pnew.add_argument("--template", default=None)

    po = sub.add_parser("open_doc")
    po.add_argument("--path", required=True)

    pq = sub.add_parser("query")
    pq.add_argument("--level", default=None)
    pq.add_argument("--cats", nargs="*", default=None)

    pi = sub.add_parser("inspect_rfa")
    pi.add_argument("--path", required=True)

    pl = sub.add_parser("load_family")
    pl.add_argument("--path", required=True)
    pl.add_argument("--symbol", default=None)
    pl.add_argument("--overwrite", action="store_true")

    pe = sub.add_parser("exec")
    pe.add_argument("--code", help="Inline C# 5 snippet")
    pe.add_argument("--file", help="Path to C# 5 snippet file")
    pe.add_argument("--tx", choices=["none", "auto"], default="none")
    pe.add_argument("--tx-name", default="Revit2018Bridge Exec")

    pv = sub.add_parser("export_view")
    pv.add_argument("--view", dest="view_name", default=None)
    pv.add_argument("--view-type", dest="view_type", default=None)
    pv.add_argument("--out", dest="out_path", default=None)
    pv.add_argument("--width", type=int, default=1600)

    psv = sub.add_parser("switch_view")
    psv.add_argument("--view", dest="view_name", required=True)
    psv.add_argument("--view-type", dest="view_type", default=None)

    ps = sub.add_parser("save")
    ps.add_argument("--path", default=None)

    sub.add_parser("audit")
    sub.add_parser("batches")
    pdel = sub.add_parser("delete", help="Delete one or more elements by ElementId")
    pdel.add_argument("ids", nargs="+", type=int)
    pdel.add_argument("--dry-run", action="store_true")
    prb = sub.add_parser("rollback")
    prb.add_argument("--batch", default="latest")
    prb.add_argument("--dry-run", action="store_true")
    pcp = sub.add_parser("checkpoint")
    pcp.add_argument("--label", default="checkpoint")

    args = p.parse_args()
    if args.cmd == "doctor":
        import revit_doctor
        rep = revit_doctor.run_diagnostics(base_url=BASE_URL)
        if args.json:
            print(json.dumps(rep, ensure_ascii=False, indent=2))
        else:
            print(revit_doctor.format_report_text(rep))
        sys.exit(0 if rep.get("ok") else 1)
    if args.cmd == "ping":
        res = call_bridge("/ping")
    elif args.cmd == "health":
        res = call_bridge("/health")
    elif args.cmd == "summary":
        res = call_bridge("/summary")
    elif args.cmd == "spatial":
        res = call_bridge("/spatial_summary", {})
    elif args.cmd == "clash":
        res = call_bridge("/clash_check", {}, timeout=90)
    elif args.cmd == "bom":
        payload = {}
        if args.out_path:
            payload["out_path"] = args.out_path
        res = call_bridge("/export_bom_csv", payload, timeout=90)
    elif args.cmd == "rebar":
        payload = {}
        if args.pingfa: payload["pingfa"] = args.pingfa
        if args.host_id > 0: payload["host_id"] = args.host_id
        if args.category: payload["target_category"] = args.category
        if args.level: payload["level"] = args.level
        if args.dry_run: payload["dry_run"] = True
        res = call_bridge("/create_rebar", payload, timeout=120)
    elif args.cmd == "new_doc":
        payload = {}
        if args.path: payload["path"] = args.path
        if args.template: payload["template_path"] = args.template
        res = call_bridge("/new_doc", payload, timeout=120)
    elif args.cmd == "open_doc":
        res = call_bridge("/open_doc", {"path": args.path}, timeout=120)
    elif args.cmd == "query":
        payload = {}
        if args.level: payload["level"] = args.level
        if args.cats: payload["categories"] = args.cats
        res = call_bridge("/query_elements", payload)
    elif args.cmd == "inspect_rfa":
        res = call_bridge("/inspect_rfa", {"path": args.path})
    elif args.cmd == "load_family":
        payload = {"path": args.path, "overwrite": args.overwrite}
        if args.symbol: payload["symbol_name"] = args.symbol
        res = call_bridge("/load_family", payload, timeout=90)
    elif args.cmd == "exec":
        code = args.code
        if args.file:
            with open(args.file, "r", encoding="utf-8-sig") as f:
                code = f.read()
        if not code:
            print(json.dumps({"ok": False, "error": "Provide --code or --file"}, ensure_ascii=False))
            sys.exit(1)
        res = call_bridge("/exec", {"code": code, "transaction": args.tx, "transaction_name": args.tx_name})
    elif args.cmd == "export_view":
        payload = {"width_px": args.width}
        if args.view_name: payload["view_name"] = args.view_name
        if args.view_type: payload["view_type"] = args.view_type
        if args.out_path: payload["out_path"] = args.out_path
        res = call_bridge("/export_view", payload, timeout=90)
    elif args.cmd == "switch_view":
        payload = {"view_name": args.view_name}
        if args.view_type: payload["view_type"] = args.view_type
        res = call_bridge("/switch_view", payload)
    elif args.cmd == "save":
        payload = {}
        if args.path: payload["path"] = args.path
        res = call_bridge("/save", payload, timeout=90)
    elif args.cmd == "audit":
        res = call_bridge("/audit_model", {})
    elif args.cmd == "batches":
        res = call_bridge("/list_batches")
    elif args.cmd == "delete":
        res = call_bridge("/delete_elements", {"element_ids": args.ids, "dry_run": args.dry_run})
    elif args.cmd == "rollback":
        payload = {"batch_id": args.batch}
        if args.dry_run: payload["dry_run"] = True
        res = call_bridge("/rollback_batch", payload)
    elif args.cmd == "checkpoint":
        res = call_bridge("/checkpoint", {"label": args.label}, timeout=90)
    else:
        res = {"ok": False, "error": "Unknown command"}

    if not isinstance(res, dict):
        res = {"ok": False, "error": f"Unexpected non-object response ({type(res).__name__})", "raw": res}
    print(json.dumps(res, ensure_ascii=False, indent=2))
    if not res.get("ok"):
        sys.exit(1)


if __name__ == "__main__":
    main()

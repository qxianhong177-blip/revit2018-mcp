# -*- coding: utf-8 -*-
"""Zero-dependency automated test suite for Revit 2018 Bridge MCP v5.2.3."""
import http.server
import json
import os
import re
import socketserver
import subprocess
import sys
import tempfile
import threading
import unittest

REPO_ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SRC_DIR = os.path.join(REPO_ROOT, "src")
if SRC_DIR not in sys.path:
    sys.path.insert(0, SRC_DIR)

import base64
import configure_clients as cfg_mod
import revit2018_mcp as mcp_mod
import revit_cli as cli_mod
import revit_doctor as doc_mod


def _load_csharp_routes():
    with open(os.path.join(SRC_DIR, "Revit2018Bridge.cs"), "r", encoding="utf-8") as f:
        return set(re.findall(r'case\s+"(/[a-z0-9_]+)"', f.read()))


KNOWN_CS_ROUTES = _load_csharp_routes()


class _MockBridgeServer:
    """Ephemeral local HTTP server simulating Revit2018Bridge for offline tests (strict route whitelist!)."""

    def __init__(self, expected_token="testtoken0123456789abcdef0123456", bridge_version=None, route_overrides=None):
        self.expected_token = expected_token
        self.bridge_version = bridge_version or mcp_mod.SERVER_INFO["version"]
        self.route_overrides = route_overrides or {}
        self.requests = []
        outer = self

        class Handler(http.server.BaseHTTPRequestHandler):
            def log_message(self, format, *args):
                pass

            def _send(self, code, obj):
                raw = json.dumps(obj, ensure_ascii=False).encode("utf-8")
                self.send_response(code)
                self.send_header("Content-Type", "application/json; charset=utf-8")
                self.send_header("Content-Length", str(len(raw)))
                self.end_headers()
                self.wfile.write(raw)

            def _handle(self, method):
                length = int(self.headers.get("Content-Length") or 0)
                body_raw = self.rfile.read(length).decode("utf-8") if length > 0 else ""
                payload = json.loads(body_raw) if body_raw.strip() else None
                # No trailing-slash normalization: catches accidental client URL typos!
                route = self.path.split("?")[0] or "/health"
                tok = self.headers.get("X-Bridge-Token") or ""
                outer.requests.append({"method": method, "route": route, "token": tok, "payload": payload})

                if outer.expected_token and tok != outer.expected_token:
                    self._send(401, {"ok": False, "error": "Unauthorized: invalid token"})
                    return

                if route in outer.route_overrides:
                    code, resp_obj = outer.route_overrides[route]
                    self._send(code, resp_obj)
                    return

                if route == "/ping":
                    self._send(200, {
                        "ok": True,
                        "bridge": "Revit2018Bridge",
                        "version": outer.bridge_version,
                        "port": outer.port,
                        "auth_required": True,
                    })
                    return

                if route == "/health":
                    self._send(200, {
                        "ok": True,
                        "bridge": "Revit2018Bridge",
                        "version": outer.bridge_version,
                        "auth_enabled": True,
                        "revit_version": "Autodesk Revit 2018",
                        "revit_build": "20180329_1100(x64)",
                        "has_document": True,
                        "doc_title": "MockProject",
                    })
                    return

                if route not in KNOWN_CS_ROUTES:
                    self._send(404, {"ok": False, "error": f"Unknown route: {route}"})
                    return

                self._send(200, {"ok": True, "route": route, "echo": payload})

            def do_GET(self):
                self._handle("GET")

            def do_POST(self):
                self._handle("POST")

        self.httpd = socketserver.TCPServer(("127.0.0.1", 0), Handler)
        self.port = self.httpd.server_address[1]
        self.url = f"http://127.0.0.1:{self.port}"
        self.thread = threading.Thread(target=self.httpd.serve_forever, daemon=True)

    def __enter__(self):
        self.thread.start()
        return self

    def __exit__(self, exc_type, exc, tb):
        self.httpd.shutdown()
        self.httpd.server_close()


class TestParityAndVersions(unittest.TestCase):
    def test_tool_count_and_schema_completeness(self):
        self.assertEqual(len(mcp_mod.TOOLS), 52)
        names = [t["name"] for t in mcp_mod.TOOLS]
        self.assertEqual(len(names), len(set(names)), "Duplicate tool names found")

        loose_object_arrays = []
        arrays_missing_items = []
        required_with_default = []
        for t in mcp_mod.TOOLS:
            schema = t["inputSchema"]
            self.assertEqual(schema.get("type"), "object")
            req_set = set(schema.get("required") or [])
            for k, prop in (schema.get("properties") or {}).items():
                if k in req_set and "default" in prop:
                    required_with_default.append((t["name"], k))
                if prop.get("type") == "array":
                    if "items" not in prop:
                        arrays_missing_items.append((t["name"], k))
                    items = prop.get("items") or {}
                    if items.get("type") == "object" and not items.get("properties"):
                        loose_object_arrays.append((t["name"], k))
        self.assertEqual(loose_object_arrays, [], f"Loose array object schemas without properties: {loose_object_arrays}")
        self.assertEqual(arrays_missing_items, [], f"Array properties missing items schema: {arrays_missing_items}")
        self.assertEqual(required_with_default, [], f"Required fields must not also declare default: {required_with_default}")
        # Verify resolve_arch_family.role declares exact enum of ARCH_ROLE_PRESETS
        role_schema = mcp_mod.TOOLS_BY_NAME["revit_resolve_arch_family"]["inputSchema"]["properties"]["role"]
        self.assertEqual(set(role_schema.get("enum") or []), set(mcp_mod.ARCH_ROLE_PRESETS.keys()))
        # Verify export_view.views declares maxItems=4
        ev_views_schema = mcp_mod.TOOLS_BY_NAME["revit_export_view"]["inputSchema"]["properties"]["views"]
        self.assertEqual(ev_views_schema.get("maxItems"), 4)

    def test_python_and_csharp_routes_1_to_1(self):
        with open(os.path.join(SRC_DIR, "Revit2018Bridge.cs"), "r", encoding="utf-8") as f:
            cs_text = f.read()
        with open(os.path.join(SRC_DIR, "revit2018_mcp.py"), "r", encoding="utf-8") as f:
            py_text = f.read()

        cs_routes = set(re.findall(r'case\s+"(/[a-z0-9_]+)"', cs_text))
        py_routes = set(re.findall(r'"(/[a-z0-9_]+)"', py_text))
        self.assertEqual(cs_routes, py_routes, f"Route mismatch: C# only={cs_routes - py_routes}, Py only={py_routes - cs_routes}")
        self.assertEqual(len(cs_routes), 50)

    def test_version_consistency_across_repo(self):
        expected = mcp_mod.SERVER_INFO["version"]
        with open(os.path.join(SRC_DIR, "Revit2018Bridge.cs"), "r", encoding="utf-8") as f:
            cs_text = f.read()
        m_cs = re.search(r'public const string BridgeVersion = "([^"]+)"', cs_text)
        self.assertIsNotNone(m_cs, "BridgeVersion constant missing in Revit2018Bridge.cs")
        self.assertEqual(m_cs.group(1), expected)
        # Ensure /ping no longer hardcodes stale 5.0.0
        self.assertNotIn('"version", "5.0.0"', cs_text)

        with open(os.path.join(REPO_ROOT, "install.ps1"), "r", encoding="utf-8") as f:
            ps_text = f.read()
        self.assertIn(f"v{expected}", ps_text)

        with open(os.path.join(REPO_ROOT, "README.md"), "r", encoding="utf-8") as f:
            readme = f.read()
        self.assertIn(f"`v{expected}`", readme)
        self.assertIn(f"revit2018-mcp-v{expected}.zip", readme)

    def test_dry_run_declared_on_high_impact_tools(self):
        for tname in ("revit_rollback_batch", "revit_copy_level_elements", "revit_create_rebar", "revit_delete_elements"):
            props = mcp_mod.TOOLS_BY_NAME[tname]["inputSchema"]["properties"]
            self.assertIn("dry_run", props, f"{tname} missing dry_run schema property")
            self.assertEqual(props["dry_run"]["type"], "boolean")


class TestValidationAndProfiles(unittest.TestCase):
    def test_wall_typo_and_zero_length_rejected_locally(self):
        # Mistyped start/end instead of p0/p1
        res = mcp_mod.validate_tool_args("revit_create_walls", {
            "walls": [{"start": [0, 0], "end": [6000, 0]}]
        })
        self.assertIsNotNone(res)
        self.assertFalse(res["ok"])
        joined = " ".join(res["validation_errors"])
        self.assertIn("p0", joined)
        self.assertIn("p1", joined)

        # Zero-length wall
        res2 = mcp_mod.validate_tool_args("revit_create_walls", {
            "walls": [{"p0": [1000, 2000], "p1": [1000, 2000]}]
        })
        self.assertIsNotNone(res2)
        self.assertIn("重合", " ".join(res2["validation_errors"]))

        # Valid wall
        self.assertIsNone(mcp_mod.validate_tool_args("revit_create_walls", {
            "walls": [{"p0": [0, 0], "p1": [6000, 0]}]
        }))

    def test_column_and_rebar_typo_suggestions(self):
        res_col = mcp_mod.validate_tool_args("revit_create_columns", {
            "columns": [{"x": 0, "y": 6000, "width": 500}]
        })
        self.assertIsNotNone(res_col)
        txt = " ".join(res_col["validation_errors"])
        self.assertIn("x_mm", txt)
        self.assertIn("y_mm", txt)

        res_rb = mcp_mod.validate_tool_args("revit_create_rebar", {
            "category": "beams",
            "pingfa": "KL1 250x600 2C20; 4C22"
        })
        self.assertIsNotNone(res_rb)
        self.assertIn("target_category", " ".join(res_rb["validation_errors"]))

        # Missing both host_id and target_category
        res_rb2 = mcp_mod.validate_tool_args("revit_create_rebar", {"pingfa": "KL1 250x600"})
        self.assertIsNotNone(res_rb2)
        self.assertIn("target_category", " ".join(res_rb2["validation_errors"]))

    def test_type_bool_enum_and_geometry_guards(self):
        # Boolean should NOT pass integer/number validation
        res_bool = mcp_mod.validate_tool_args("revit_create_beams", {
            "beams": [{"p0": [0, 0], "p1": [6000, 0]}],
            "width_mm": True
        })
        self.assertIsNotNone(res_bool)

        # Invalid enum
        res_enum = mcp_mod.validate_tool_args("revit_create_stair", {
            "mode": "curved",
            "base_level": "1F",
            "top_level": "2F"
        })
        self.assertIsNotNone(res_enum)
        self.assertIn("straight", " ".join(res_enum["validation_errors"]))

        # Straight stair missing p0/p1
        res_st = mcp_mod.validate_tool_args("revit_create_stair", {
            "mode": "straight",
            "base_level": "1F",
            "top_level": "2F"
        })
        self.assertIsNotNone(res_st)

        # Floor polygon < 3 vertices
        res_fl = mcp_mod.validate_tool_args("revit_create_floor", {"points_mm": [[0, 0], [6000, 0]]})
        self.assertIsNotNone(res_fl)

        # Inverted floor opening
        res_op = mcp_mod.validate_tool_args("revit_cut_floor_opening", {
            "floor_id": 100, "min_x_mm": 5000, "max_x_mm": 1000, "min_y_mm": 0, "max_y_mm": 3000
        })
        self.assertIsNotNone(res_op)

        # Ramp quad wrong pts count
        res_rmp = mcp_mod.validate_tool_args("revit_create_sloped_ramp", {
            "quads_mm": [{"pts": [[0, 0], [1000, 0]], "z_offsets": [0, -100]}]
        })
        self.assertIsNotNone(res_rmp)

        # Railing with neither stair_id nor points_mm
        res_rl = mcp_mod.validate_tool_args("revit_create_railing", {"level": "2F"})
        self.assertIsNotNone(res_rl)

        # v5.2 U/L-shaped stairs validation
        res_u_bad = mcp_mod.validate_tool_args("revit_create_stair", {
            "mode": "u_shaped", "base_level": "1F", "top_level": "2F"
        })
        self.assertIsNotNone(res_u_bad)
        self.assertIsNone(mcp_mod.validate_tool_args("revit_create_stair", {
            "mode": "u_shaped", "base_level": "1F", "top_level": "2F",
            "p0": [1000, 2000], "direction": [0, 1], "turn": "left", "risers": 18
        }))
        self.assertIsNone(mcp_mod.validate_tool_args("revit_create_stair", {
            "mode": "l_shaped", "base_level": "1F", "top_level": "2F",
            "p0": [1000, 2000], "direction": [1, 0], "turn": "right"
        }))

        # v5.2 delete_elements, set_parameters, custom_window_rfa validation
        self.assertIsNotNone(mcp_mod.validate_tool_args("revit_delete_elements", {}))
        self.assertIsNone(mcp_mod.validate_tool_args("revit_delete_elements", {"element_ids": [101, 102], "dry_run": True}))
        self.assertIsNotNone(mcp_mod.validate_tool_args("revit_set_parameters", {"element_id": 101}))
        self.assertIsNone(mcp_mod.validate_tool_args("revit_set_parameters", {"element_id": 101, "thickness_mm": 180}))
        self.assertIsNotNone(mcp_mod.validate_tool_args("revit_create_custom_window_rfa", {"width_mm": -500}))
        self.assertIsNotNone(mcp_mod.validate_tool_args("revit_create_custom_window_rfa", {"frame_rgb": [255, 0]}))
        self.assertIsNone(mcp_mod.validate_tool_args("revit_create_custom_window_rfa", {
            "style": "bay_3sided", "width_mm": 2400, "height_mm": 1800, "protrusion_mm": 600, "type_mark": "C5"
        }))

        # v5.2.1 oneOf + shape validation, maxItems=4, NaN/Inf rejection, read_linked_cad dwg_path/cad_id check
        self.assertIsNotNone(mcp_mod.validate_tool_args("revit_export_view", {
            "views": ["v1", "v2", "v3", "v4", "v5"]
        }))
        self.assertIsNotNone(mcp_mod.validate_tool_args("revit_export_view", {"views": [""]}))
        self.assertIsNotNone(mcp_mod.validate_tool_args("revit_export_view", {"views": ["   "]}))
        self.assertIsNotNone(mcp_mod.validate_tool_args("revit_export_view", {"views": [{}]}))
        self.assertIsNotNone(mcp_mod.validate_tool_args("revit_export_view", {"views": [{"view_type": "FloorPlan"}]}))
        self.assertIsNotNone(mcp_mod.validate_tool_args("revit_export_view", {"views": [{"view_id": 0}]}))
        self.assertIsNone(mcp_mod.validate_tool_args("revit_export_view", {
            "views": ["1F", {"view_name": "2F"}, {"view_id": 123}, "3F"]
        }))
        self.assertIsNotNone(mcp_mod.validate_tool_args("revit_create_floor", {
            "points_mm": [[0, 0], [5000, 0], [5000, 5000]],
            "thickness_mm": float("nan"),
        }))
        self.assertIsNotNone(mcp_mod.validate_tool_args("revit_create_floor", {
            "points_mm": [[0, 0], [5000, 0], [5000, 5000]],
            "openings_mm": ["invalid_opening_type"],
        }))
        self.assertIsNotNone(mcp_mod.validate_tool_args("revit_create_floor", {
            "points_mm": [[0, 0], [5000, 0], [5000, 5000]],
            "openings_mm": [{"min_x_mm": 3000, "max_x_mm": 1000, "min_y_mm": 0, "max_y_mm": 2000}],
        }))
        self.assertIsNone(mcp_mod.validate_tool_args("revit_create_floor", {
            "points_mm": [[0, 0], [5000, 0], [5000, 5000]],
            "openings_mm": [
                {"min_x_mm": 1000, "max_x_mm": 2500, "min_y_mm": 1000, "max_y_mm": 2500},
                [[3000, 3000], [4000, 3000], [4000, 4000]],
            ],
        }))
        self.assertIsNotNone(mcp_mod.validate_tool_args("revit_create_sheet", {
            "views": [12345]
        }))
        self.assertIsNotNone(mcp_mod.validate_tool_args("revit_create_sheet", {
            "views": [{"scale": 100}]
        }))
        self.assertIsNone(mcp_mod.validate_tool_args("revit_create_sheet", {
            "views": ["1F", {"view_name": "2F", "scale": 100}]
        }))
        self.assertIsNotNone(mcp_mod.validate_tool_args("revit_create_topography_and_pad", {
            "bounds_mm": [0, 0, 10000, 10000],
            "pad_polygon_mm": [[0, 0], [1000, 0]],
        }))
        self.assertIsNotNone(mcp_mod.validate_tool_args("revit_read_linked_cad", {
            "summary_only": True
        }))
        self.assertIsNone(mcp_mod.validate_tool_args("revit_read_linked_cad", {
            "dwg_path": "C:/test/plan.dwg"
        }))
        self.assertIsNone(mcp_mod.validate_tool_args("revit_read_linked_cad", {
            "cad_id": 42001
        }))
    def test_profiles_and_rpc_handshake(self):
        all_tools = mcp_mod.get_tools_for_profile("all")
        arch_tools = mcp_mod.get_tools_for_profile("arch")
        civil_tools = mcp_mod.get_tools_for_profile("civil")
        self.assertEqual(len(all_tools), 52)
        self.assertLess(len(arch_tools), 52)
        self.assertLess(len(civil_tools), 52)
        self.assertNotIn("revit_create_rebar", {t["name"] for t in arch_tools})
        self.assertNotIn("revit_place_trees", {t["name"] for t in civil_tools})
        self.assertNotIn("revit_create_custom_window_rfa", {t["name"] for t in civil_tools})

        init_resp = mcp_mod.handle_rpc_message({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {}})
        self.assertEqual(init_resp["result"]["serverInfo"]["version"], mcp_mod.SERVER_INFO["version"])
        self.assertIn("instructions", init_resp["result"])
        self.assertIn("prompts", init_resp["result"]["capabilities"])

        # MCP native prompts/list & prompts/get + revit_get_workflow parity
        plist = mcp_mod.handle_rpc_message({"jsonrpc": "2.0", "id": 10, "method": "prompts/list", "params": {}})
        pnames = {p["name"] for p in plist["result"]["prompts"]}
        self.assertEqual(pnames, {"bim_exam", "cad_to_bim", "rc_frame", "custom_family"})
        pget = mcp_mod.handle_rpc_message({"jsonrpc": "2.0", "id": 11, "method": "prompts/get", "params": {"name": "bim_exam"}})
        self.assertIn("revit_create_custom_window_rfa", pget["result"]["messages"][0]["content"]["text"])
        pbad = mcp_mod.handle_rpc_message({"jsonrpc": "2.0", "id": 12, "method": "prompts/get", "params": {"name": "nope"}})
        self.assertEqual(pbad["error"]["code"], -32602)

        wf = mcp_mod.dispatch_tool("revit_get_workflow", {"scene": "custom_family"})
        self.assertTrue(wf["ok"])
        self.assertIn("MM(", wf["workflow"])

        unk_resp = mcp_mod.handle_rpc_message({"jsonrpc": "2.0", "id": 2, "method": "no/such/method"})
        self.assertEqual(unk_resp["error"]["code"], -32601)

    def test_compact_json_warning_dedup_and_next_step(self):
        compacted = mcp_mod._compact_response("revit_create_walls", {
            "ok": True,
            "warnings": ["Wall overlap", "Wall overlap", "Wall overlap", "Minor note"],
            "created": list(range(50)),
        })
        self.assertEqual(compacted["warnings"], ["Wall overlap (x3)", "Minor note"])
        self.assertEqual(compacted["created_total"], 50)
        self.assertLess(len(compacted["created"]), 25)

        empty_warn = mcp_mod._compact_response("revit_health", {"ok": True, "has_document": False, "warnings": []})
        self.assertNotIn("warnings", empty_warn)
        self.assertIn("revit_new_document", empty_warn["next_step"])

        # Verify tools/call serializes compact single-line JSON (no indent=2 bloat)
        rpc_res = mcp_mod.handle_rpc_message({
            "jsonrpc": "2.0", "id": 99, "method": "tools/call",
            "params": {"name": "revit_get_workflow", "arguments": {"scene": "cad_to_bim"}}
        })
        raw_txt = rpc_res["result"]["content"][0]["text"]
        self.assertNotIn("\n  ", raw_txt)

    def test_stdio_subprocess_roundtrip(self):
        proc = subprocess.Popen(
            [sys.executable, os.path.join(SRC_DIR, "revit2018_mcp.py"), "--profile", "civil"],
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            text=True,
            encoding="utf-8",
        )
        req_lines = "\n".join([
            json.dumps({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {}}),
            json.dumps({"jsonrpc": "2.0", "method": "notifications/initialized"}),
            json.dumps({"jsonrpc": "2.0", "id": 2, "method": "tools/list", "params": {}}),
            json.dumps({"jsonrpc": "2.0", "id": 3, "method": "tools/call", "params": {
                "name": "revit_create_walls", "arguments": {"walls": [{"start": [0, 0], "end": [1000, 0]}]}
            }}),
        ]) + "\n"
        out, err = proc.communicate(req_lines, timeout=10)
        self.assertEqual(proc.returncode, 0, f"stderr: {err}")
        resps = [json.loads(ln) for ln in out.strip().splitlines() if ln.strip()]
        self.assertEqual(len(resps), 3)
        self.assertEqual(resps[0]["id"], 1)
        self.assertEqual(len(resps[1]["result"]["tools"]), len(mcp_mod.get_tools_for_profile("civil")))
        self.assertTrue(resps[2]["result"]["isError"])
        payload = json.loads(resps[2]["result"]["content"][0]["text"])
        self.assertIn("validation_errors", payload)


class TestMockBridgeDispatch(unittest.TestCase):
    def setUp(self):
        self._orig_url = mcp_mod.BASE_URL
        self._orig_tok = os.environ.get("REVIT_BRIDGE_TOKEN")

    def tearDown(self):
        mcp_mod.BASE_URL = self._orig_url
        if self._orig_tok is None:
            os.environ.pop("REVIT_BRIDGE_TOKEN", None)
        else:
            os.environ["REVIT_BRIDGE_TOKEN"] = self._orig_tok

    def test_health_version_match_and_mismatch(self):
        tok = "abcdef0123456789abcdef0123456789"
        os.environ["REVIT_BRIDGE_TOKEN"] = tok
        with _MockBridgeServer(expected_token=tok, bridge_version=mcp_mod.SERVER_INFO["version"]) as srv:
            mcp_mod.BASE_URL = srv.url
            res = mcp_mod.dispatch_tool("revit_health", {})
            self.assertTrue(res["ok"])
            self.assertFalse(res["version_mismatch"])
            self.assertEqual(srv.requests[0]["token"], tok)

        with _MockBridgeServer(expected_token=tok, bridge_version="5.0.0") as srv_old:
            mcp_mod.BASE_URL = srv_old.url
            res_old = mcp_mod.dispatch_tool("revit_health", {})
            self.assertTrue(res_old["ok"])
            self.assertTrue(res_old["version_mismatch"])
            self.assertIn("install.bat", res_old["warning"])

    def test_401_includes_hint_and_dry_run_forwarded(self):
        tok = "goodtoken0123456789abcdef0123456"
        with _MockBridgeServer(expected_token=tok) as srv:
            mcp_mod.BASE_URL = srv.url
            os.environ["REVIT_BRIDGE_TOKEN"] = "wrongtoken"
            res_unauth = mcp_mod.dispatch_tool("revit_summary", {})
            self.assertFalse(res_unauth["ok"])
            self.assertIn("hint", res_unauth)

            os.environ["REVIT_BRIDGE_TOKEN"] = tok
            r1 = mcp_mod.dispatch_tool("revit_rollback_batch", {"batch_id": "latest", "dry_run": True})
            self.assertTrue(r1["ok"])
            self.assertEqual(r1["route"], "/rollback_batch")
            self.assertTrue(r1["echo"]["dry_run"])

            r2 = mcp_mod.dispatch_tool("revit_copy_level_elements", {
                "source_level": "2F", "target_levels": ["3F", "4F"], "dry_run": True
            })
            self.assertTrue(r2["ok"])
            self.assertEqual(r2["route"], "/copy_level_elements")
            self.assertTrue(r2["echo"]["dry_run"])

            r3 = mcp_mod.dispatch_tool("revit_create_rebar", {
                "target_category": "beams", "pingfa": "KL1 250x600 2C20; 4C22", "dry_run": True
            })
            self.assertTrue(r3["ok"])
            self.assertEqual(r3["route"], "/create_rebar")
            self.assertTrue(r3["echo"]["dry_run"])
            # v5.2: timeout_ms automatically propagated to C# bridge
            self.assertGreaterEqual(r3["echo"]["timeout_ms"], 115000)

            r4 = mcp_mod.dispatch_tool("revit_create_custom_window_rfa", {
                "style": "bay_3sided", "width_mm": 2400, "height_mm": 1800, "type_mark": "C5"
            })
            self.assertTrue(r4["ok"])
            self.assertEqual(r4["route"], "/create_custom_window_rfa")
            self.assertEqual(r4["echo"]["style"], "bay_3sided")

    def test_export_view_inline_return_image_end_to_end(self):
        tok = "imgtok0123456789abcdef0123456789"
        os.environ["REVIT_BRIDGE_TOKEN"] = tok
        with tempfile.TemporaryDirectory() as tmp:
            png_path = os.path.join(tmp, "test_view.png")
            fake_path = os.path.join(tmp, "not_a_png.png")
            png_bytes = b"\x89PNG\r\n\x1a\n\x00\x00\x00\rIHDR\x00\x00\x00\x01\x00\x00\x00\x01"
            with open(png_path, "wb") as f:
                f.write(png_bytes)
            with open(fake_path, "wb") as f:
                f.write(b"NOT_A_REAL_PNG_FILE")
            overrides = {
                "/export_view": (200, {
                    "ok": True,
                    "exported": [
                        {"view_name": "{三维}", "file_path": png_path},
                        {"view_name": "BadView", "file_path": fake_path},
                    ],
                }),
            }
            with _MockBridgeServer(expected_token=tok, route_overrides=overrides) as srv:
                mcp_mod.BASE_URL = srv.url
                rpc_resp = mcp_mod.handle_rpc_message({
                    "jsonrpc": "2.0", "id": 77, "method": "tools/call",
                    "params": {"name": "revit_export_view", "arguments": {"views": ["{三维}", "BadView"], "return_image": True}}
                })
                self.assertFalse(rpc_resp["result"]["isError"])
                content = rpc_resp["result"]["content"]
                # Only the genuine PNG (valid magic header) is embedded; corrupt non-PNG is skipped!
                self.assertEqual(len(content), 2)
                self.assertEqual(content[0]["type"], "text")
                self.assertEqual(content[1]["type"], "image")
                self.assertEqual(content[1]["mimeType"], "image/png")
                decoded = base64.b64decode(content[1]["data"])
                self.assertTrue(decoded.startswith(b"\x89PNG\r\n\x1a\n"))
                self.assertEqual(decoded, png_bytes)

    def test_malformed_rpc_non_dict_bridge_profile_and_protocol_negotiation(self):
        # 1. Malformed JSON-RPC inputs must return JSON-RPC errors without crashing
        r_list = mcp_mod.handle_rpc_message([1, 2, 3])
        self.assertEqual(r_list["error"]["code"], -32600)
        r_bad_params = mcp_mod.handle_rpc_message({"jsonrpc": "2.0", "id": 5, "method": "tools/call", "params": ["bad"]})
        self.assertEqual(r_bad_params["error"]["code"], -32602)

        # 2. Subprocess survives malformed JSON lines & bad REVIT_MCP_PROFILE env var
        env = dict(os.environ)
        env["REVIT_MCP_PROFILE"] = "invalid_profile_xyz"
        proc = subprocess.Popen(
            [sys.executable, os.path.join(SRC_DIR, "revit2018_mcp.py")],
            stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
            text=True, encoding="utf-8", env=env,
        )
        lines = "\n".join([
            "{not valid json",
            json.dumps([1, 2, 3]),
            json.dumps({"jsonrpc": "2.0", "id": 1, "method": "initialize", "params": {"protocolVersion": "9999-99-99"}}),
            json.dumps({"jsonrpc": "2.0", "id": 2, "method": "initialize", "params": {"protocolVersion": "2025-03-26"}}),
        ]) + "\n"
        out, err = proc.communicate(lines, timeout=10)
        self.assertEqual(proc.returncode, 0, f"stderr: {err}")
        resps = [json.loads(ln) for ln in out.strip().splitlines() if ln.strip()]
        self.assertEqual(resps[0]["error"]["code"], -32700)
        self.assertEqual(resps[1]["error"]["code"], -32600)
        # Unsupported protocolVersion falls back to default, supported version is negotiated
        self.assertEqual(resps[2]["result"]["protocolVersion"], mcp_mod.DEFAULT_PROTOCOL_VERSION)
        self.assertEqual(resps[3]["result"]["protocolVersion"], "2025-03-26")

        # 3. --profile enforced on tools/call too
        r_blocked = mcp_mod.handle_rpc_message({
            "jsonrpc": "2.0", "id": 6, "method": "tools/call",
            "params": {"name": "revit_create_rebar", "arguments": {"target_category": "beams"}}
        }, profile="arch")
        self.assertTrue(r_blocked["result"]["isError"])
        self.assertIn("disabled under active profile", r_blocked["result"]["content"][0]["text"])

        # 4. Empty-call guards & role enum rejection
        for tname in ("revit_create_levels_grids", "revit_create_rooms", "revit_switch_view", "revit_export_view", "revit_read_linked_cad"):
            err_empty = mcp_mod.validate_tool_args(tname, {})
            self.assertIsNotNone(err_empty, f"{tname} should reject empty {{}} call")
        self.assertIsNotNone(mcp_mod.validate_tool_args("revit_resolve_arch_family", {"role": "garag_shutter"}))

        # 5. Non-dict bridge response & missing-ok success response & unknown 404 route
        tok = "nondict0123456789abcdef012345678"
        os.environ["REVIT_BRIDGE_TOKEN"] = tok
        overrides = {
            "/summary": (200, ["not", "a", "dict"]),
            "/list_batches": (200, {"batches": []}),  # missing ok field, no error -> not isError!
        }
        with _MockBridgeServer(expected_token=tok, route_overrides=overrides) as srv:
            mcp_mod.BASE_URL = srv.url
            r_nd = mcp_mod.call_bridge("/summary")
            self.assertFalse(r_nd["ok"])
            self.assertIn("non-object", r_nd["error"])

            r_no_ok = mcp_mod.handle_rpc_message({
                "jsonrpc": "2.0", "id": 8, "method": "tools/call",
                "params": {"name": "revit_list_batches", "arguments": {}}
            })
            self.assertFalse(r_no_ok["result"]["isError"])

            r_404 = mcp_mod.call_bridge("/nonexistent_route_xyz")
            self.assertFalse(r_404["ok"])
            self.assertEqual(r_404["http_status"], 404)

    def test_cli_http_error_non_dict_and_subprocess(self):
        tok = "clitok0123456789abcdef0123456789"
        overrides = {
            "/summary": (200, [1, 2, 3]),
            "/list_batches": (500, {"ok": True, "error": "boom"}),  # HTTP 500 + ok:true MUST be forced to ok:False!
        }
        old_cli_url = cli_mod.BASE_URL
        try:
            os.environ["REVIT_BRIDGE_TOKEN"] = tok
            with _MockBridgeServer(expected_token=tok, route_overrides=overrides) as srv:
                cli_mod.BASE_URL = srv.url
                r_nd = cli_mod.call_bridge("/summary")
                self.assertFalse(r_nd["ok"])
                r_500 = cli_mod.call_bridge("/list_batches")
                self.assertFalse(r_500["ok"])
                self.assertEqual(r_500["http_status"], 500)

                env = dict(os.environ)
                env["REVIT_BRIDGE_URL"] = srv.url
                env["REVIT_BRIDGE_TOKEN"] = tok

                # Subprocess CLI roundtrip across ALL subcommands (asserting both route AND exact forwarded payload!)
                for cli_args, expected_route, expected_payload in [
                    (["ping"], "/ping", None),
                    (["health"], "/health", None),
                    (["spatial"], "/spatial_summary", {}),
                    (["clash"], "/clash_check", {}),
                    (["audit"], "/audit_model", {}),
                    (["bom", "--out", "C:/mock/bom.csv"], "/export_bom_csv", {"out_path": "C:/mock/bom.csv"}),
                    (["rebar", "--category", "beams", "--dry-run"], "/create_rebar", {"target_category": "beams", "dry_run": True}),
                    (["new_doc", "--path", "C:/mock/new.rvt"], "/new_doc", {"path": "C:/mock/new.rvt"}),
                    (["open_doc", "--path", "C:/mock/existing.rvt"], "/open_doc", {"path": "C:/mock/existing.rvt"}),
                    (["inspect_rfa", "--path", "C:/mock/win.rfa"], "/inspect_rfa", {"path": "C:/mock/win.rfa"}),
                    (["load_family", "--path", "C:/mock/win.rfa", "--symbol", "1200x1500", "--overwrite"], "/load_family", {"path": "C:/mock/win.rfa", "symbol_name": "1200x1500", "overwrite": True}),
                    (["query", "--level", "1F", "--cats", "Walls"], "/query_elements", {"level": "1F", "categories": ["Walls"]}),
                    (["delete", "101", "102", "--dry-run"], "/delete_elements", {"element_ids": [101, 102], "dry_run": True}),
                    (["rollback", "--batch", "latest", "--dry-run"], "/rollback_batch", {"batch_id": "latest", "dry_run": True}),
                    (["checkpoint", "--label", "snap1"], "/checkpoint", {"label": "snap1"}),
                    (["export_view", "--view", "1F"], "/export_view", {"view_name": "1F", "width_px": 1600}),
                    (["switch_view", "--view", "1F"], "/switch_view", {"view_name": "1F"}),
                    (["save"], "/save", {}),
                    (["exec", "--code", "return 1;"], "/exec", {"code": "return 1;", "transaction": "none", "transaction_name": "Revit2018Bridge Exec"}),
                ]:
                    p_run = subprocess.run([sys.executable, os.path.join(SRC_DIR, "revit_cli.py")] + cli_args,
                                           capture_output=True, text=True, encoding="utf-8", env=env, timeout=10)
                    self.assertEqual(p_run.returncode, 0, f"{cli_args} failed: {p_run.stderr} {p_run.stdout}")
                    body = json.loads(p_run.stdout)
                    self.assertTrue(body["ok"], f"{cli_args} not ok: {body}")
                    if expected_route not in ("/ping", "/health"):
                        self.assertEqual(body["route"], expected_route)
                        for pk, pv in expected_payload.items():
                            self.assertEqual(body["echo"].get(pk), pv, f"{cli_args} payload mismatch on '{pk}': {body['echo']}")

                # Subprocess CLI `doctor --json` exit code assertions (0 when healthy, 1 when failing)
                with tempfile.TemporaryDirectory() as doc_tmp:
                    lapp = os.path.join(doc_tmp, "local")
                    rapp = os.path.join(doc_tmp, "roam")
                    bdir = os.path.join(lapp, "Revit2018Bridge")
                    adir = os.path.join(rapp, "Autodesk", "Revit", "Addins", "2018")
                    os.makedirs(bdir)
                    os.makedirs(adir)
                    fdll = os.path.join(bdir, "Revit2018Bridge_v2.dll")
                    with open(fdll, "wb") as f:
                        f.write(b"MZ" + b"\x00" * 64)
                    with open(os.path.join(bdir, "bridge.token"), "w", encoding="utf-8") as f:
                        f.write(tok)
                    with open(os.path.join(adir, "Revit2018Bridge.addin"), "w", encoding="utf-8") as f:
                        f.write(f"<RevitAddIns><AddIn><Assembly>{fdll}</Assembly></AddIn></RevitAddIns>")
                    doc_env = dict(env)
                    doc_env["LOCALAPPDATA"] = lapp
                    doc_env["APPDATA"] = rapp
                    doc_env["USERPROFILE"] = doc_tmp
                    p_doc_ok = subprocess.run([sys.executable, os.path.join(SRC_DIR, "revit_cli.py"), "doctor", "--json"],
                                              capture_output=True, text=True, encoding="utf-8", env=doc_env, timeout=15)
                    doc_json = json.loads(p_doc_ok.stdout)
                    self.assertEqual(p_doc_ok.returncode, 0, f"doctor --json failed unexpectedly: {doc_json}")
                    self.assertTrue(doc_json["ok"])
                    self.assertEqual(doc_json["bridge_url"], srv.url)

                    doc_env_bad = dict(doc_env)
                    doc_env_bad["REVIT_BRIDGE_URL"] = "http://127.0.0.1:notaport"
                    p_doc_fail = subprocess.run([sys.executable, os.path.join(SRC_DIR, "revit_cli.py"), "doctor", "--json"],
                                                capture_output=True, text=True, encoding="utf-8", env=doc_env_bad, timeout=15)
                    self.assertEqual(p_doc_fail.returncode, 1)
                    self.assertFalse(json.loads(p_doc_fail.stdout)["ok"])

                # HTTP 500 even with ok:true MUST exit non-zero in CLI!
                p_500 = subprocess.run([sys.executable, os.path.join(SRC_DIR, "revit_cli.py"), "batches"],
                                       capture_output=True, text=True, encoding="utf-8", env=env, timeout=10)
                self.assertNotEqual(p_500.returncode, 0)
                self.assertFalse(json.loads(p_500.stdout)["ok"])

                # Non-dict JSON MUST exit non-zero in CLI
                p_bad = subprocess.run([sys.executable, os.path.join(SRC_DIR, "revit_cli.py"), "summary"],
                                       capture_output=True, text=True, encoding="utf-8", env=env, timeout=10)
                self.assertNotEqual(p_bad.returncode, 0)
        finally:
            cli_mod.BASE_URL = old_cli_url


class TestClientConfiguratorAndDoctor(unittest.TestCase):
    def test_json_client_upsert_preserves_siblings(self):
        with tempfile.TemporaryDirectory() as tmp:
            cfg = os.path.join(tmp, "mcp.json")
            with open(cfg, "w", encoding="utf-8") as f:
                json.dump({"mcpServers": {"other-server": {"command": "node"}}}, f)
            msg = cfg_mod.upsert_json_client(cfg, r"C:\Python312\python.exe", r"C:\repo\src\revit2018_mcp.py", "tok1234567890abcdef")
            self.assertIn("[OK]", msg)
            with open(cfg, "r", encoding="utf-8") as f:
                data = json.load(f)
            self.assertIn("other-server", data["mcpServers"])
            self.assertEqual(data["mcpServers"]["revit2018-bridge"]["env"]["REVIT_BRIDGE_TOKEN"], "tok1234567890abcdef")
            # Backup created
            baks = [fn for fn in os.listdir(tmp) if ".bak_" in fn]
            self.assertEqual(len(baks), 1)

    def test_dsh_yaml_create_add_and_idempotent_update(self):
        with tempfile.TemporaryDirectory() as tmp:
            yml = os.path.join(tmp, "cordis.patch.yml")
            # Case A: create from scratch (top-level YAML list matching DSH format)
            m1 = cfg_mod.upsert_dsh_yaml(yml, r"C:\Py\python.exe", r"C:\v1\revit2018_mcp.py", token="tok_aaa")
            self.assertIn("[OK]", m1)
            with open(yml, "r", encoding="utf-8") as f:
                t1 = f.read()
            self.assertTrue(t1.startswith("- id: mcp-manager"))
            self.assertIn('REVIT_BRIDGE_TOKEN: "tok_aaa"', t1)

            # Case B: add alongside an existing sibling server, then update in-place
            with open(yml, "w", encoding="utf-8") as f:
                f.write(
                    "- id: mcp-manager\n"
                    '  name: "@deepseek-ai/dsh-mcp-manager"\n'
                    "  config:\n"
                    "    servers:\n"
                    "      sibling-tool:\n"
                    "        enabled: true\n"
                )
            m2 = cfg_mod.upsert_dsh_yaml(yml, r"C:\Py\python.exe", r"C:\v1\revit2018_mcp.py", token="tok_bbb")
            self.assertIn("Added", m2)
            m3 = cfg_mod.upsert_dsh_yaml(yml, r"C:\Py\python.exe", r"C:\v2\revit2018_mcp.py", token="tok_ccc")
            self.assertIn("Updated", m3)
            with open(yml, "r", encoding="utf-8") as f:
                t3 = f.read()
            self.assertEqual(t3.count("revit2018-bridge:"), 1)
            self.assertIn("sibling-tool:", t3)
            self.assertIn("v2\\\\revit2018_mcp.py", t3)
            self.assertIn('REVIT_BRIDGE_TOKEN: "tok_ccc"', t3)

    def test_dsh_wrapped_yaml_strings_inspected_cleanly(self):
        with tempfile.TemporaryDirectory() as tmp:
            home = os.path.join(tmp, "home")
            dsh_dir = os.path.join(home, ".dsh", "profiles", "desktop")
            os.makedirs(dsh_dir)
            yml = os.path.join(dsh_dir, "cordis.patch.yml")
            py_esc = sys.executable.replace("\\", "\\\\")
            mcp_esc = os.path.join(SRC_DIR, "revit2018_mcp.py").replace("\\", "\\\\")
            # Simulate js-yaml 80-col backslash-newline line wrap
            split_py = py_esc[:-4] + "\\\n          " + py_esc[-4:]
            split_mcp = mcp_esc[:-8] + "\\\n            " + mcp_esc[-8:]
            with open(yml, "w", encoding="utf-8") as f:
                f.write(
                    "- id: mcp-manager\n"
                    '  name: "@deepseek-ai/dsh-mcp-manager"\n'
                    "  config:\n"
                    "    servers:\n"
                    "      revit2018-bridge:\n"
                    "        enabled: true\n"
                    f'        command: "{split_py}"\n'
                    "        args:\n"
                    f'          - "{split_mcp}"\n'
                )
            inspected = cfg_mod.inspect_client_configs(
                expected_mcp_py=os.path.join(SRC_DIR, "revit2018_mcp.py"),
                home=home,
                appdata="",
            )
            self.assertEqual(len(inspected), 1)
            self.assertTrue(inspected[0]["configured"])
            self.assertEqual(inspected[0]["issues"], [])

    def test_detect_and_inspect_all_supported_clients(self):
        with tempfile.TemporaryDirectory() as tmp:
            home = os.path.join(tmp, "home")
            appdata = os.path.join(tmp, "appdata")
            os.makedirs(os.path.join(home, ".dsh", "profiles", "desktop"))
            os.makedirs(os.path.join(home, ".cursor"))
            os.makedirs(os.path.join(appdata, "Claude"))
            os.makedirs(os.path.join(appdata, "Code", "User", "globalStorage", "saoudrizwan.claude-dev", "settings"))
            os.makedirs(os.path.join(appdata, "Trae", "User"))
            os.makedirs(os.path.join(appdata, "CherryStudio"))
            with open(os.path.join(appdata, "CherryStudio", "mcp.json"), "w", encoding="utf-8") as f:
                json.dump({"mcpServers": {}}, f)

            found = cfg_mod.detect_clients(home=home, appdata=appdata)
            names = {n for n, _, _ in found}
            self.assertTrue({"DeepSeek Harness (dsh)", "Cursor", "Claude Desktop", "Cline (VS Code)", "Trae", "Cherry Studio"}.issubset(names))

            # Configure Cursor with stale MCP path -> inspect should flag it
            cur_cfg = os.path.join(home, ".cursor", "mcp.json")
            cfg_mod.upsert_json_client(cur_cfg, sys.executable, os.path.join(tmp, "missing_old_mcp.py"), "tok")
            inspected = cfg_mod.inspect_client_configs(
                expected_mcp_py=os.path.join(SRC_DIR, "revit2018_mcp.py"),
                home=home,
                appdata=appdata,
            )
            cur = [c for c in inspected if c["name"] == "Cursor"][0]
            self.assertTrue(cur["configured"])
            self.assertTrue(any("不存在" in i for i in cur["issues"]))

    def test_doctor_diagnostics_and_token_masking(self):
        secret_tok = "supersecret1234567890abcdef12345"
        with tempfile.TemporaryDirectory() as tmp:
            local_app = os.path.join(tmp, "local")
            roam_app = os.path.join(tmp, "roam")
            bridge_dir = os.path.join(local_app, "Revit2018Bridge")
            addin_dir = os.path.join(roam_app, "Autodesk", "Revit", "Addins", "2018")
            os.makedirs(bridge_dir)
            os.makedirs(addin_dir)
            fake_dll = os.path.join(bridge_dir, "Revit2018Bridge_v2.dll")
            with open(fake_dll, "wb") as f:
                f.write(b"MZ" + b"\x00" * 100)
            with open(os.path.join(bridge_dir, "bridge.token"), "w", encoding="utf-8") as f:
                f.write(secret_tok)
            with open(os.path.join(addin_dir, "Revit2018Bridge.addin"), "w", encoding="utf-8") as f:
                f.write(f"<RevitAddIns><AddIn><Assembly>{fake_dll}</Assembly></AddIn></RevitAddIns>")

            old_env_tok = os.environ.pop("REVIT_BRIDGE_TOKEN", None)
            try:
                with _MockBridgeServer(expected_token=secret_tok, bridge_version=mcp_mod.SERVER_INFO["version"]) as srv:
                    rep = doc_mod.run_diagnostics(
                        base_url=srv.url,
                        expected_mcp_py=os.path.join(SRC_DIR, "revit2018_mcp.py"),
                        local_appdata=local_app,
                        appdata=roam_app,
                    )
                    by_id = {c["id"]: c for c in rep["checks"]}
                    self.assertEqual(by_id["addin_manifest"]["status"], "PASS")
                    self.assertEqual(by_id["token"]["status"], "PASS")
                    self.assertEqual(by_id["bridge_port"]["status"], "PASS")
                    self.assertEqual(by_id["version_sync"]["status"], "PASS")
                    self.assertEqual(by_id["bridge_auth"]["status"], "PASS")
                    txt = doc_mod.format_report_text(rep)
                    # Raw secret token MUST never appear in printed report
                    self.assertNotIn(secret_tok, txt)
                    self.assertIn("supe****2345", txt)

                # Version mismatch scenario
                with _MockBridgeServer(expected_token=secret_tok, bridge_version="5.0.0") as srv_old:
                    rep_old = doc_mod.run_diagnostics(
                        base_url=srv_old.url,
                        expected_mcp_py=os.path.join(SRC_DIR, "revit2018_mcp.py"),
                        local_appdata=local_app,
                        appdata=roam_app,
                        home=tmp,
                    )
                    by_id = {c["id"]: c for c in rep_old["checks"]}
                    self.assertEqual(by_id["version_sync"]["status"], "WARN")

                # Bad URL port must report FAIL gracefully without raising ValueError, and appdata must forward to client inspector
                os.makedirs(os.path.join(roam_app, "Claude"), exist_ok=True)
                rep_bad = doc_mod.run_diagnostics(
                    base_url="http://127.0.0.1:notaport",
                    expected_mcp_py=os.path.join(SRC_DIR, "revit2018_mcp.py"),
                    local_appdata=local_app,
                    appdata=roam_app,
                    home=tmp,
                )
                by_id_bad = {c["id"]: c for c in rep_bad["checks"]}
                self.assertEqual(by_id_bad["bridge_url"]["status"], "FAIL")
                self.assertTrue(any(c["name"] == "Claude Desktop" for c in rep_bad["clients"]))

                # /ping 401 reports dedicated auth failure instead of port conflict
                with _MockBridgeServer(expected_token="different_expected_token_12345678") as srv_401:
                    rep_401 = doc_mod.run_diagnostics(
                        base_url=srv_401.url,
                        expected_mcp_py=os.path.join(SRC_DIR, "revit2018_mcp.py"),
                        local_appdata=local_app,
                        appdata=roam_app,
                        home=tmp,
                    )
                    by_id_401 = {c["id"]: c for c in rep_401["checks"]}
                    self.assertEqual(by_id_401["version_sync"]["status"], "FAIL")
                    self.assertIn("401", by_id_401["version_sync"]["detail"])

                # Portless http:// URL probes default HTTP port 80 (NOT 48884)
                rep_p80 = doc_mod.run_diagnostics(
                    base_url="http://127.0.0.1",
                    expected_mcp_py=os.path.join(SRC_DIR, "revit2018_mcp.py"),
                    local_appdata=local_app,
                    appdata=roam_app,
                    home=tmp,
                )
                by_id_p80 = {c["id"]: c for c in rep_p80["checks"]}
                self.assertIn(":80)", by_id_p80["bridge_port"]["title"])

                # inspect_client_configs exception AND malformed return structures are handled cleanly without crashing
                orig_inspect = doc_mod.cfg_mod.inspect_client_configs
                try:
                    def _boom(*a, **kw):
                        raise PermissionError("simulated unreadable config")
                    doc_mod.cfg_mod.inspect_client_configs = _boom
                    rep_err = doc_mod.run_diagnostics(
                        base_url="http://127.0.0.1:notaport",
                        expected_mcp_py=os.path.join(SRC_DIR, "revit2018_mcp.py"),
                        local_appdata=local_app,
                        appdata=roam_app,
                        home=tmp,
                    )
                    by_id_err = {c["id"]: c for c in rep_err["checks"]}
                    self.assertEqual(by_id_err["clients"]["status"], "WARN")
                    self.assertIn("simulated unreadable config", by_id_err["clients"]["detail"])

                    for bad_ret in [
                        "not-a-list",
                        [123, None],
                        [{"missing_required_keys": True}],
                        [{"name": "Cursor", "configured": "false", "path": "/tmp/mcp.json", "issues": []}],
                        [{"name": "Cursor", "configured": True, "path": "/tmp/mcp.json", "issues": "non-list-issue"}, 999],
                    ]:
                        doc_mod.cfg_mod.inspect_client_configs = lambda *a, _r=bad_ret, **kw: _r
                        rep_mal = doc_mod.run_diagnostics(
                            base_url="http://127.0.0.1:notaport",
                            expected_mcp_py=os.path.join(SRC_DIR, "revit2018_mcp.py"),
                            local_appdata=local_app,
                            appdata=roam_app,
                            home=tmp,
                        )
                        by_id_mal = {c["id"]: c for c in rep_mal["checks"]}
                        self.assertEqual(by_id_mal["clients"]["status"], "WARN")
                        if bad_ret == [{"name": "Cursor", "configured": "false", "path": "/tmp/mcp.json", "issues": []}]:
                            # String "false" MUST be rejected as malformed, NEVER coerced to configured=True!
                            self.assertEqual(rep_mal["clients"], [])
                        # format_report_text must also render without raising!
                        rendered = doc_mod.format_report_text(rep_mal)
                        self.assertIn("Revit 2018 Bridge MCP Doctor", rendered)
                finally:
                    doc_mod.cfg_mod.inspect_client_configs = orig_inspect
            finally:
                if old_env_tok is not None:
                    os.environ["REVIT_BRIDGE_TOKEN"] = old_env_tok

    def test_dsh_market_bundle_and_dedup(self):
        # 1. Verify DSH plugin manifest, version sync, zero build scripts, screenshots.json, icon PNG, skill & cordis patch
        pkg_path = os.path.join(REPO_ROOT, "package.json")
        self.assertTrue(os.path.isfile(pkg_path))
        with open(pkg_path, "r", encoding="utf-8") as f:
            pkg = json.load(f)
        self.assertEqual(pkg["name"], "revit2018-mcp")
        self.assertEqual(pkg["version"], mcp_mod.SERVER_INFO["version"])
        self.assertFalse(pkg.get("private", False))
        self.assertEqual(pkg.get("os"), ["win32"])
        self.assertEqual(pkg.get("engines", {}).get("dsh"), ">=0.2.0-rc.1")
        self.assertEqual(pkg.get("dsh", {}).get("bundle", {}).get("patch"), "./cordis.patch.yml")
        self.assertIn("dsh-plugin", pkg.get("keywords", []))
        self.assertIn("qxianhong177-blip/revit2018-mcp", pkg.get("repository", {}).get("url", ""))
        self.assertIn("REVIT_BRIDGE_DISABLE_EXEC=1", pkg.get("description", ""))
        scripts = pkg.get("scripts") or {}
        for forbidden in ("install", "preinstall", "postinstall", "prepare"):
            self.assertNotIn(forbidden, scripts)
        pkg_files = pkg.get("files", [])
        for rel in pkg_files:
            full = os.path.join(REPO_ROOT, rel.rstrip("/"))
            self.assertTrue(os.path.exists(full), f"package.json files entry missing: {rel}")

        # Sync check against C# BridgeVersion
        cs_core = os.path.join(SRC_DIR, "Revit2018Bridge.cs")
        with open(cs_core, "r", encoding="utf-8") as f:
            m_ver = re.search(r'BridgeVersion\s*=\s*"([^"]+)"', f.read())
        self.assertIsNotNone(m_ver)
        self.assertEqual(m_ver.group(1), pkg["version"])

        # screenshots.json integrity (1-8 relative existing images, no .. or leading /, ALL bundled in package.json files)
        shots_path = os.path.join(REPO_ROOT, "screenshots.json")
        with open(shots_path, "r", encoding="utf-8") as f:
            shots = json.load(f)
        self.assertIsInstance(shots, list)
        self.assertTrue(1 <= len(shots) <= 8)
        for s in shots:
            self.assertIsInstance(s, str)
            self.assertFalse(s.startswith("/"))
            self.assertNotIn("..", s.split("/"))
            self.assertTrue(os.path.isfile(os.path.join(REPO_ROOT, s)), f"screenshot missing: {s}")
            self.assertIn(s, pkg_files, f"screenshot not included in package.json files: {s}")

        # Icon PNG magic header check
        icon_path = os.path.join(REPO_ROOT, "assets", "icon.png")
        with open(icon_path, "rb") as f:
            self.assertEqual(f.read(8), b"\x89PNG\r\n\x1a\n")

        # Skill frontmatter & safety guardrail check (canonical kebab-case, no legacy userInvocable)
        skill_path = os.path.join(REPO_ROOT, "skills", "revit2018-mcp", "SKILL.md")
        with open(skill_path, "r", encoding="utf-8") as f:
            skill_txt = f.read()
        self.assertTrue(skill_txt.startswith("---\n"))
        self.assertIn("name: revit2018-mcp", skill_txt)
        self.assertIn("description:", skill_txt)
        self.assertNotIn("userInvocable:", skill_txt)
        self.assertIn("revit_exec", skill_txt)
        self.assertIn("REVIT_BRIDGE_DISABLE_EXEC=1", skill_txt)
        self.assertIn("dry_run=true", skill_txt)
        self.assertIn("install.bat", skill_txt)

        # install.ps1 safety defaults: opt-in [y/N] client mutation & no default plaintext token echo
        with open(os.path.join(REPO_ROOT, "install.ps1"), "r", encoding="utf-8") as f:
            inst_txt = f.read()
        self.assertIn("[y/N]", inst_txt)
        self.assertNotIn("[Y/n]", inst_txt)
        self.assertIn("[switch]$ShowToken", inst_txt)

        # cordis.patch.yml essential keys
        with open(os.path.join(REPO_ROOT, "cordis.patch.yml"), "r", encoding="utf-8") as f:
            patch_txt = f.read()
        self.assertIn("@deepseek-ai/dsh-mcp-client", patch_txt)
        self.assertIn("@deepseek-ai/dsh-skill-filesystem", patch_txt)
        self.assertIn("failOnStartupError: false", patch_txt)
        self.assertIn("startupTimeoutMs:", patch_txt)
        self.assertIn("node_modules/revit2018-mcp/src/revit2018_mcp.py", patch_txt)

        # 2. DSH bundle deduplication & collision detection in configure_clients.py
        with tempfile.TemporaryDirectory() as tmp:
            prof = os.path.join(tmp, ".dsh", "profiles", "desktop")
            os.makedirs(os.path.join(prof, "node_modules", "revit2018-mcp", "src"))
            fake_py = os.path.join(tmp, "python.exe")
            fake_mcp = os.path.join(prof, "node_modules", "revit2018-mcp", "src", "revit2018_mcp.py")
            with open(fake_py, "w", encoding="utf-8") as f:
                f.write("")
            with open(fake_mcp, "w", encoding="utf-8") as f:
                f.write("")
            with open(os.path.join(prof, "package.json"), "w", encoding="utf-8") as f:
                json.dump({"name": "dsh-profile-desktop", "dsh": {"profile": {"bundles": ["revit2018-mcp"]}}}, f)
            patch_file = os.path.join(prof, "cordis.patch.yml")

            # Bundle installed, no cordis.patch.yml yet -> doctor sees configured=True, upsert skips duplicate!
            insp = cfg_mod.inspect_client_configs(expected_mcp_py=fake_mcp, home=tmp, appdata="")
            self.assertEqual(len(insp), 1)
            self.assertTrue(insp[0]["configured"])
            self.assertEqual(insp[0]["issues"], [])
            msg_skip = cfg_mod.upsert_dsh_yaml(patch_file, fake_py, fake_mcp)
            self.assertIn("skipped duplicate", msg_skip)
            self.assertFalse(os.path.exists(patch_file))

            # Both bundle AND manual revit2018-bridge enabled -> doctor warns collision & upsert warns without duplicating!
            with open(patch_file, "w", encoding="utf-8") as f:
                f.write(
                    "- id: mcp-manager\n"
                    '  name: "@deepseek-ai/dsh-mcp-manager"\n'
                    "  config:\n"
                    "    servers:\n"
                    "      revit2018-bridge:\n"
                    "        enabled: true\n"
                    '        command: "' + fake_py.replace("\\", "\\\\") + '"\n'
                    "        args:\n"
                    '          - "' + fake_mcp.replace("\\", "\\\\") + '"\n'
                )
            insp_dup = cfg_mod.inspect_client_configs(expected_mcp_py=fake_mcp, home=tmp, appdata="")
            self.assertTrue(insp_dup[0]["configured"])
            self.assertTrue(any("serverName 冲突" in i for i in insp_dup[0]["issues"]), insp_dup[0]["issues"])
            msg_warn = cfg_mod.upsert_dsh_yaml(patch_file, fake_py, fake_mcp)
            self.assertTrue(msg_warn.startswith("[WARN]"))

            # Bundle explicitly disabled in cordis.patch.yml -> manual entry works cleanly with zero collision warning!
            with open(patch_file, "a", encoding="utf-8") as f:
                f.write("- id: revit2018-mcp\n  disabled: true\n")
            insp_dis = cfg_mod.inspect_client_configs(expected_mcp_py=fake_mcp, home=tmp, appdata="")
            self.assertTrue(insp_dis[0]["configured"])
            self.assertEqual(insp_dis[0]["issues"], [])

    def test_connection_failure_diagnoses_missing_addin_and_paths(self):
        with tempfile.TemporaryDirectory() as tmp:
            old_appdata = os.environ.get("APPDATA")
            try:
                os.environ["APPDATA"] = tmp
                diag = mcp_mod._diagnose_connection_failure(ConnectionRefusedError("refused"))
                self.assertFalse(diag["ok"])
                if os.name == "nt":
                    self.assertTrue(diag["setup_required"])
                    self.assertTrue(diag["install_bat"].endswith("install.bat"))
                    self.assertTrue(diag["install_ps1"].endswith("install.ps1"))
                    self.assertIn("install.ps1", diag["install_command"])
                    # Once .addin exists, setup_required flips to False
                    addin_dir = os.path.join(tmp, "Autodesk", "Revit", "Addins", "2018")
                    os.makedirs(addin_dir, exist_ok=True)
                    with open(os.path.join(addin_dir, "Revit2018Bridge.addin"), "w", encoding="utf-8") as f:
                        f.write("<RevitAddIns/>")
                    diag2 = mcp_mod._diagnose_connection_failure(ConnectionRefusedError("refused"))
                    self.assertFalse(diag2["setup_required"])
                    self.assertTrue(diag2["doctor_bat"].endswith("doctor.bat"))
                else:
                    self.assertTrue(diag["setup_required"])
                    self.assertIn("Windows", diag["hint"])
            finally:
                if old_appdata is None:
                    os.environ.pop("APPDATA", None)
                else:
                    os.environ["APPDATA"] = old_appdata


if __name__ == "__main__":
    unittest.main()

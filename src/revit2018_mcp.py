# -*- coding: utf-8 -*-
"""Zero-dependency stdio MCP Server v5.1.0 wrapping Revit2018Bridge (http://127.0.0.1:48884)."""
import argparse
import difflib
import json
import os
import sys
import urllib.error
import urllib.request


def _detect_library_root():
    env_lib = (os.environ.get("REVIT_LIBRARY_ROOT") or "").strip()
    if env_lib:
        return env_lib
    candidates = [
        r"C:\ProgramData\Autodesk\RVT 2018\Libraries\China",
        r"C:\ProgramData\Autodesk\RVT 2018\Libraries\Chinese",
        r"C:\ProgramData\Autodesk\RVT 2018\Libraries\US Metric",
        r"C:\ProgramData\Autodesk\RVT 2018\Libraries\Generic",
        r"C:\ProgramData\Autodesk\RVT 2018\Libraries",
    ]
    for path in candidates:
        if os.path.isdir(path):
            return path
    return candidates[0]


def _load_bridge_token():
    env_tok = (os.environ.get("REVIT_BRIDGE_TOKEN") or "").strip()
    if env_tok:
        return env_tok
    local_app = os.environ.get("LOCALAPPDATA") or ""
    if local_app:
        tok_path = os.path.join(local_app, "Revit2018Bridge", "bridge.token")
        if os.path.isfile(tok_path):
            try:
                with open(tok_path, "r", encoding="utf-8") as f:
                    return f.read().strip()
            except Exception:
                pass
    return ""


BASE_URL = (os.environ.get("REVIT_BRIDGE_URL") or "http://127.0.0.1:48884").rstrip("/")
LIBRARY_ROOT = _detect_library_root()
SERVER_INFO = {"name": "revit2018-bridge", "version": "5.1.0"}

MCP_INSTRUCTIONS = (
    "Revit 2018 Bridge v5.1 Mandatory Engineering Rules (48 Native Tools — Architecture + Civil Frame + 16G101 3D Rebar + Smart CAD):\n"
    "1. NEVER fake trees, columns, beams, foundations, rebar, railings, entrance steps, doors, windows, or stairs with DirectShape or OST_GenericModel gray blocks. "
    "ALWAYS use native tools: revit_create_columns, revit_create_beams, revit_create_foundations, revit_create_rebar (real 3D OST_Rebar!), revit_place_trees, "
    "revit_create_railing, revit_create_steps, revit_resolve_arch_family, revit_search_library, or user-provided .rfa files via revit_load_family.\n"
    "2. SMART CAD (.dwg/.dxf) AUTO-CONVERSION (v5.0): If the user provides or links a CAD drawing, ALWAYS call revit_read_linked_cad(summary_only=true, auto_recognize=true) first! "
    "The C# kernel automatically extracts suggested_x_grids_mm/suggested_y_grids_mm, merges parallel double wall lines into ready-to-build detected_walls (centerline p0/p1 + measured thickness_mm), "
    "and detects closed rectangular column boxes into detected_columns (x_mm, y_mm, width_mm, depth_mm) — pass them straight to revit_create_walls and revit_create_columns!\n"
    "3. CIVIL MULTI-STORY FRAME & 16G101 PINGFA 3D REBAR WORKFLOW (v4.5–v5.0): "
    "   (a) Create all levels & grids once with revit_create_levels_grids(cleanup_default_levels=true); "
    "   (b) Model 1F + standard floor 2F using revit_create_columns(structural=true), revit_create_foundations(auto_under_columns=true), "
    "       revit_create_beams, revit_create_floor(structural=true, openings_mm=[...]), revit_create_walls, and revit_place_openings; "
    "   (c) Replicate the finished standard floor to upper stories in one call via revit_copy_level_elements(source_level='2F', target_levels=['3F','4F','5F','6F']); "
    "   (d) Reinforce concrete beams, columns, foundations, or slabs with real 3D OST_Rebar via revit_create_rebar — accepts Chinese 16G101/22G101 Pingfa strings directly "
    "       (e.g. pingfa='KL1 250x600 C8@100/200(2) 2C20; 4C22 G4C12' or pingfa='KZ1 500x500 12C20 C10@100/200') and auto-enables 3D solid visibility! "
    "       (Note: columns MUST be structural=true OST_StructuralColumns to host rebar.); "
    "   (e) Call revit_spatial_summary() anytime to check compact per-floor topology & counts without flooding context!\n"
    "4. ALIGNING CUSTOM LOADABLE .RFA FAMILIES (porches 门廊, canopies 雨棚, custom stairs): Custom .rfa origins are often off-center! "
    "Call revit_inspect_rfa first to check alignment_hint/overall_solid_bbox_mm, then align with revit_place_furniture(snap={...}) or revit_align_element(snap={...}) for 0.0mm wall & ground flushness.\n"
    "5. FLOOR SLABS & BAY WINDOWS: Cut stairwell openings via revit_create_floor(openings_mm=[...]) or revit_cut_floor_opening. "
    "Always pass type_mark ('M1'/'C1'/'C5'/'KZ1'/'KL1') and keep auto_orient_exterior=true on windows.\n"
    "6. MANDATORY FINISH GATE — before declaring done, ALWAYS run in order:\n"
    "   (a) revit_fix_elevations()\n"
    "   (b) revit_auto_annotate_plan(view_name=...) on main FloorPlans\n"
    "   (c) Optional deliverables: revit_create_section, revit_create_rooms, revit_create_schedule, revit_create_sheet, revit_export_bom_csv (includes exact modeled 3D rebar kg by diameter!)\n"
    "   (d) revit_clash_check() + revit_audit_model() — fix EVERY reported issue until passed=true\n"
    "   (e) revit_export_view(...) for {三维} + FloorPlans + Elevations/Sections and visually inspect the exported PNGs."
)


def _detect_planting_rft():
    candidates = [
        r"C:\ProgramData\Autodesk\RVT 2018\Family Templates\Chinese\公制植物.rft",
        r"C:\ProgramData\Autodesk\RVT 2018\Family Templates\China\公制植物.rft",
        r"C:\ProgramData\Autodesk\RVT 2018\Family Templates\English\Metric Planting.rft",
        r"C:\ProgramData\Autodesk\RVT 2018\Family Templates\Chinese\公制RPC.rft",
    ]
    for p in candidates:
        if os.path.isfile(p):
            return p
    ft_root = r"C:\ProgramData\Autodesk\RVT 2018\Family Templates"
    if os.path.isdir(ft_root):
        for dp, _, fns in os.walk(ft_root):
            for fn in fns:
                fl = fn.lower()
                if fl.endswith(".rft") and ("植物" in fn or "planting" in fl):
                    return os.path.join(dp, fn)
    return ""


def _find_tag_rfa(kind):
    if not os.path.isdir(LIBRARY_ROOT):
        return ""
    # Prefer exact China/Metric architectural door & window tag families
    preferred = (
        ["标记_门.rfa", "门标记.rfa", "m_door tag.rfa", "door tag.rfa"]
        if kind == "door"
        else ["标记_窗.rfa", "标记_窗 - 编号.rfa", "窗标记.rfa", "m_window tag.rfa", "window tag.rfa"]
    )
    sub = os.path.join(LIBRARY_ROOT, "注释")
    roots = [sub, LIBRARY_ROOT] if os.path.isdir(sub) else [LIBRARY_ROOT]
    for target in preferred:
        for r in roots:
            for dp, _, fns in os.walk(r):
                for fn in fns:
                    if fn.lower() == target:
                        return os.path.join(dp, fn)
    keywords = ["标记_门", "门标记", "door tag"] if kind == "door" else ["标记_窗", "窗标记", "window tag"]
    for r in roots:
        for dp, _, fns in os.walk(r):
            for fn in fns:
                if not fn.lower().endswith(".rfa"):
                    continue
                fl = fn.lower()
                if any(k in fn or k in fl for k in keywords):
                    return os.path.join(dp, fn)
    return ""


def _find_room_tag_rfa():
    if not os.path.isdir(LIBRARY_ROOT):
        return ""
    sub = os.path.join(LIBRARY_ROOT, "注释")
    roots = [sub, LIBRARY_ROOT] if os.path.isdir(sub) else [LIBRARY_ROOT]
    preferred_kws = ["标记_房间 - 有面积 - 施工", "标记_房间 - 有面积", "房间标记", "m_room tag", "room tag"]
    for kw in preferred_kws:
        for r in roots:
            for dp, _, fns in os.walk(r):
                for fn in fns:
                    if not fn.lower().endswith(".rfa"):
                        continue
                    if kw in fn or kw in fn.lower():
                        return os.path.join(dp, fn)
    return ""


def _find_titleblock_rfa(paper_size="A1"):
    if not os.path.isdir(LIBRARY_ROOT):
        return ""
    ps = (paper_size or "A1").strip().upper()
    sub_cn = os.path.join(LIBRARY_ROOT, "标题栏")
    sub_en = os.path.join(LIBRARY_ROOT, "Titleblocks")
    roots = [p for p in (sub_cn, sub_en, LIBRARY_ROOT) if os.path.isdir(p)]
    for r in roots:
        for dp, _, fns in os.walk(r):
            for fn in fns:
                if not fn.lower().endswith(".rfa"):
                    continue
                if ps in fn.upper():
                    return os.path.join(dp, fn)
    return ""


ARCH_ROLE_PRESETS = {
    "garage_shutter":     (["卷帘门", "车库门"], "建筑\\门"),
    "casement_mul":       (["单扇平开窗2 - 带贴面", "单扇平开窗", "平开窗"], "建筑\\窗"),
    "combo_win_3x3":      (["组合窗 - 三层三列", "三层三列"], "建筑\\窗"),
    "combo_win_3x2":      (["组合窗 - 三层双列", "三层双列"], "建筑\\窗"),
    "combo_win_2x1":      (["组合窗 - 双层单列", "双层单列", "双层双列"], "建筑\\窗"),
    "awning_high_win":    (["上悬窗 - 带贴面", "上悬窗"], "建筑\\窗"),
    "bay_window":         (["飘窗", "凸窗", "转角窗", "组合窗"], "建筑\\窗"),
    "entrance_door":      (["防盗门", "入户门", "双面嵌板木门", "双面嵌板镶玻璃门"], "建筑\\门"),
    "glass_double_door":  (["双面嵌板镶玻璃门 3 - 带亮窗", "双面嵌板镶玻璃门", "嵌板玻璃门"], "建筑\\门"),
    "sliding_glass_door": (["双扇推拉门6 - 带亮窗", "双扇推拉门", "推拉门"], "建筑\\门"),
    "wood_panel_door":    (["单嵌板木门 1", "单嵌板木门", "木门"], "建筑\\门"),
    "double_wood_door":   (["双面嵌板木门 2", "双面嵌板木门", "双扇木门"], "建筑\\门"),
    "arch_column_rect":    (["矩形柱", "柱 - 矩形", "建筑柱", "装饰柱"], "建筑\\列"),
    "arch_column_round":   (["圆柱", "圆形柱", "多立克", "罗马柱"], "建筑\\列"),
    "struct_column_rect":  (["混凝土 - 矩形 - 柱", "混凝土 - 正方形 - 柱", "M_Concrete-Rectangular-Column", "Concrete-Rectangular-Column"], "结构\\柱\\混凝土"),
    "struct_column_round": (["混凝土 - 圆形 - 柱", "M_Concrete-Round-Column", "Concrete-Round-Column"], "结构\\柱\\混凝土"),
    "struct_beam_rect":    (["混凝土 - 矩形梁", "砼梁", "M_Concrete-Rectangular Beam", "Concrete-Rectangular Beam"], "结构\\框架\\混凝土"),
    "struct_beam_steel":   (["H 焊接型钢", "热轧H型钢", "M_W-Wide Flange", "W-Wide Flange"], "结构\\框架\\钢"),
    "struct_footing_rect": (["基脚 - 矩形", "M_Footing-Rectangular", "Footing-Rectangular"], "结构\\基础"),
    "struct_footing_sloped": (["独立基础 - 坡形截面", "坡形"], "结构\\基础"),
    "struct_footing_stepped": (["独立基础 - 三阶", "杯口基础 - 二阶", "杯口基础 - 单阶"], "结构\\基础"),
    "struct_pile_cap":     (["桩帽 - 矩形", "桩基承台 - 4 根桩", "桩基承台"], "结构\\基础"),
    "tree":                (["乔木", "落叶", "常绿", "RPC 树", "树"], "建筑\\植物"),
    "shrub":               (["灌木", "绿篱", "花草"], "建筑\\植物"),
}

TOOLS = [
    # --- 1. Connectivity, Discovery & Safe Multi-File Inspection ---
    {
        "name": "revit_health",
        "description": "Check Revit 2018 Bridge v5.1 connectivity, auth status, version match (Python vs Revit DLL), Revit version, active document path, active view, and detected family library root.",
        "inputSchema": {"type": "object", "properties": {}}
    },
    {
        "name": "revit_summary",
        "description": "Instant read-only X-ray of the active Revit 2018 document: levels (mm), grids (mm), printable views, and element counts by category (including beams, structural columns, foundations, rooms).",
        "inputSchema": {"type": "object", "properties": {}}
    },
    {
        "name": "revit_spatial_summary",
        "description": "v4.5 Anti-amnesia ultra-compact topological summary for multi-story buildings: reports sorted levels with story heights, per-floor counts (columns, beams, walls, slabs, slab areas, openings, stairs, rooms, foundations), X/Y grid coordinates & spans, and missing-member flags in a concise text digest (<1k tokens).",
        "inputSchema": {"type": "object", "properties": {}}
    },
    {
        "name": "revit_new_document",
        "description": "Silently create, save, and activate a brand-new .rvt project file from an installed Revit 2018 .rte template (auto-detects DefaultCHSCHS.rte) — works even when Revit 2018 is on the Start Page with no active document!",
        "inputSchema": {
            "type": "object",
            "properties": {
                "path": {"type": "string", "description": "Target absolute Windows .rvt file path (defaults to Desktop\\RevitProject_<timestamp>.rvt)."},
                "template_path": {"type": "string", "description": "Optional explicit .rte template path (auto-detects China DefaultCHSCHS.rte if omitted)."},
                "overwrite": {"type": "boolean", "default": True}
            }
        }
    },
    {
        "name": "revit_open_document",
        "description": "Silently open and activate a local .rvt project file inside the running Revit 2018 instance without UI clicks.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "path": {"type": "string", "description": "Absolute Windows path to the .rvt file."}
            },
            "required": ["path"]
        }
    },
    {
        "name": "revit_inspect_rvt_readonly",
        "description": "Crash-safe background read-only X-ray of any local .rvt file (native C# OpenDocumentFile + Close(false), never opens UI tabs or modifies the file).",
        "inputSchema": {
            "type": "object",
            "properties": {
                "path": {"type": "string", "description": "Absolute Windows path to the .rvt file to inspect."}
            },
            "required": ["path"]
        }
    },
    {
        "name": "revit_read_linked_cad",
        "description": "v5.0 Smart CAD-to-BIM Recognizer: Link a local .dwg/.dxf drawing (optional dwg_path) and extract layers, suggested X/Y grid lines, AND natively merge parallel double wall lines into ready-to-build wall centerlines + measured thickness (detected_walls) and detect closed rectangular column boxes (detected_columns) — feed straight into revit_create_walls & revit_create_columns!",
        "inputSchema": {
            "type": "object",
            "properties": {
                "dwg_path": {"type": "string", "description": "Optional absolute path to a .dwg/.dxf file to link onto 'level' automatically."},
                "cad_id": {"type": "integer", "description": "Optional ElementId of an existing ImportInstance (auto-selects latest if omitted)."},
                "level": {"type": "string", "description": "Target FloorPlan level name when linking a new dwg_path (e.g. '1F')."},
                "layer_filter": {
                    "type": "array",
                    "items": {"type": "string"},
                    "description": "Optional CAD layer substring filters (e.g. ['WALL', 'AXIS', 'DOTE', '墙', '柱'])."
                },
                "auto_recognize": {"type": "boolean", "default": True, "description": "Enable v5.0 native C# parallel double-wall centerline merging (detected_walls) and rectangular column box recognition (detected_columns)."},
                "detect_walls": {"type": "boolean", "default": True},
                "detect_columns": {"type": "boolean", "default": True},
                "min_wall_thickness_mm": {"type": "number", "default": 90},
                "max_wall_thickness_mm": {"type": "number", "default": 400},
                "min_wall_length_mm": {"type": "number", "default": 300},
                "min_col_size_mm": {"type": "number", "default": 180},
                "max_col_size_mm": {"type": "number", "default": 1500},
                "min_length_mm": {"type": "number", "default": 100},
                "max_segments": {"type": "integer", "default": 800},
                "summary_only": {"type": "boolean", "default": False, "description": "Set true to skip raw scatter segments while still returning layers_summary, suggested grids, detected_walls, and detected_columns (ultra-compact for DSH!)."}
            }
        }
    },
    {
        "name": "revit_query_elements",
        "description": "Query elements by optional level name and categories, returning IDs, types, exact bounding boxes (mm), wall endpoints/orientations, floor offsets/areas, and door/window/furniture coordinates.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "level": {"type": "string", "description": "Optional level name filter (e.g. 'F2'). Omit for all levels."},
                "categories": {
                    "type": "array",
                    "items": {
                        "type": "string",
                        "enum": [
                            "Walls", "Floors", "Doors", "Windows", "Stairs", "Railings", "Roofs",
                            "Columns", "StructuralColumns", "Beams", "StructuralFraming",
                            "Foundations", "StructuralFoundations", "Rebar", "Rooms",
                            "GenericModels", "FloorOpenings", "Furniture", "PlumbingFixtures", "LightingFixtures"
                        ]
                    }
                }
            }
        }
    },

    # --- 2. Pure-JSON Modeling Building Blocks (zero C# required for any LLM!) ---
    {
        "name": "revit_create_levels_grids",
        "description": "Batch-create or update Levels (with optional FloorPlan views) and X/Y Grids from pure JSON coordinates in mm. Auto-tags created elements with batch_id for easy rollback.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "levels": {
                    "type": "array",
                    "description": "List of levels in mm, e.g. [{'name': '1F', 'elevation_mm': 0, 'create_plan': true}].",
                    "items": {
                        "type": "object",
                        "properties": {
                            "name": {"type": "string"},
                            "elevation_mm": {"type": "number"},
                            "create_plan": {"type": "boolean", "default": True}
                        },
                        "required": ["name", "elevation_mm"]
                    }
                },
                "x_grids": {
                    "type": "array",
                    "description": "Vertical grid lines along Y at fixed X (mm), e.g. [{'name': '1', 'x_mm': 0}].",
                    "items": {
                        "type": "object",
                        "properties": {
                            "name": {"type": "string"},
                            "x_mm": {"type": "number"}
                        },
                        "required": ["name", "x_mm"]
                    }
                },
                "y_grids": {
                    "type": "array",
                    "description": "Horizontal grid lines along X at fixed Y (mm), e.g. [{'name': 'A', 'y_mm': 0}].",
                    "items": {
                        "type": "object",
                        "properties": {
                            "name": {"type": "string"},
                            "y_mm": {"type": "number"}
                        },
                        "required": ["name", "y_mm"]
                    }
                },
                "grid_extension_mm": {"type": "number", "default": 3000},
                "cleanup_default_levels": {"type": "boolean", "default": False, "description": "Set true on new projects to safely delete unused leftover template levels ('标高 1', '标高 2', 'Level 1', 'Level 2')."},
                "batch_id": {"type": "string", "description": "Optional custom batch tag for rollback."}
            }
        }
    },
    {
        "name": "revit_create_walls",
        "description": "Batch-create straight or curved Basic Walls OR Glass Curtain Walls (e.g. wall_type='店面' / '幕墙' / '外部玻璃') from pure JSON coordinates in mm (supports CoreCenterline / WallCenterline / FinishFaceExterior, base/top level constraints, and automatic batch_id rollback tagging).",
        "inputSchema": {
            "type": "object",
            "properties": {
                "walls": {
                    "type": "array",
                    "description": "Wall segment list in mm; each wall requires p0=[x0,y0] and p1=[x1,y1].",
                    "items": {
                        "type": "object",
                        "properties": {
                            "p0": {"type": "array", "items": {"type": "number"}},
                            "p1": {"type": "array", "items": {"type": "number"}},
                            "mid": {"type": "array", "items": {"type": "number"}, "description": "Optional arc midpoint [xm, ym] in mm for curved walls."},
                            "wall_type": {"type": "string"},
                            "base_level": {"type": "string"},
                            "top_level": {"type": "string"},
                            "height_mm": {"type": "number"},
                            "base_offset_mm": {"type": "number"},
                            "location_line": {"type": "string", "enum": ["WallCenterline", "CoreCenterline", "FinishFaceExterior", "FinishFaceInterior"]},
                            "flip": {"type": "boolean"},
                            "structural": {"type": "boolean"}
                        },
                        "required": ["p0", "p1"]
                    }
                },
                "base_level": {"type": "string", "default": "1F"},
                "top_level": {"type": "string"},
                "wall_type": {"type": "string"},
                "height_mm": {"type": "number", "default": 3600},
                "location_line": {"type": "string", "enum": ["WallCenterline", "CoreCenterline", "FinishFaceExterior", "FinishFaceInterior"], "default": "WallCenterline"},
                "batch_id": {"type": "string"}
            },
            "required": ["walls"]
        }
    },
    {
        "name": "revit_create_floor",
        "description": "Create OR reshape/replace (via replace_floor_id) a native Floor slab from a 2D polygon in mm (points_mm), with optional inline stairwell/shaft openings_mm, floor_type, level, height offset, and automatic batch_id rollback tagging.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "points_mm": {"type": "array", "description": "Ordered 2D polygon vertices [[x0,y0], [x1,y1], ...] in mm.", "items": {"type": "array"}},
                "replace_floor_id": {"type": "integer", "description": "Optional existing Floor ElementId to atomically replace in one transaction (inherits its floor_type/level/offset_mm if omitted — solves Revit 2018's lack of in-place Floor sketch editing!)."},
                "openings_mm": {
                    "type": "array",
                    "description": "Optional inline floor openings to cut in the same transaction (e.g. stairwell holes): array of {'min_x_mm':..., 'max_x_mm':..., 'min_y_mm':..., 'max_y_mm':...} OR 2D polygons [[x0,y0],...]."
                },
                "level": {"type": "string", "default": "1F"},
                "floor_type": {"type": "string"},
                "offset_mm": {"type": "number"},
                "structural": {"type": "boolean", "default": False},
                "batch_id": {"type": "string"}
            },
            "required": ["points_mm"]
        }
    },
    {
        "name": "revit_create_roof",
        "description": "Create a native sloped or flat FootPrintRoof from a 2D polygon in mm (points_mm), with default_slope (e.g. 0.40 for 40% hipped roof) or per-edge edge_slopes, returning verified z_range_mm and batch_id.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "points_mm": {"type": "array", "description": "Ordered 2D eave polygon [[x0,y0], ...] in mm.", "items": {"type": "array"}},
                "level": {"type": "string", "default": "RF"},
                "roof_type": {"type": "string"},
                "offset_mm": {"type": "number", "default": 0},
                "default_slope": {"type": "number", "default": 0.40, "description": "Default rise/run slope (0.40 = 40%, 0 = flat)."},
                "edge_slopes": {"type": "array", "items": {"type": "number"}, "description": "Optional per-edge slope overrides matching points_mm edges."},
                "batch_id": {"type": "string"}
            },
            "required": ["points_mm"]
        }
    },
    {
        "name": "revit_place_openings",
        "description": "Batch-place Doors and Windows hosted on walls from JSON — auto-matching nearest wall by (x_mm, y_mm) or wall_id. Built-in 3D protrusion exterior auto-orientation (auto_orient_exterior=true by default for windows: measures actual 3D solid protrusion and auto-flips inverted bay windows like C5 outward!). Supports type_mark ('M1'/'C1'/'C5') & batch_id.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "openings": {
                    "type": "array",
                    "description": "List of doors/windows to place on walls.",
                    "items": {
                        "type": "object",
                        "properties": {
                            "symbol_id": {"type": "integer"},
                            "family_name": {"type": "string"},
                            "symbol_name": {"type": "string"},
                            "type_mark": {"type": "string"},
                            "mark": {"type": "string"},
                            "level": {"type": "string"},
                            "wall_id": {"type": "integer"},
                            "offset_along_wall_mm": {"type": "number"},
                            "x_mm": {"type": "number"},
                            "y_mm": {"type": "number"},
                            "sill_height_mm": {"type": "number"},
                            "exterior_dir": {"type": "array", "items": {"type": "number"}},
                            "auto_orient_exterior": {"type": "boolean"},
                            "flip_facing": {"type": "boolean"},
                            "flip_hand": {"type": "boolean"}
                        }
                    }
                },
                "level": {"type": "string", "default": "1F"},
                "auto_orient_exterior": {"type": "boolean", "default": True, "description": "Auto-orient exterior windows/protruding bay windows outward using 2D wall raycast + 3D solid protrusion check."},
                "batch_id": {"type": "string"}
            },
            "required": ["openings"]
        }
    },
    {
        "name": "revit_create_stair",
        "description": "Create a native Revit straight or spiral staircase via StairsEditScope from pure JSON parameters (center_mm/radius_mm/start_deg/sweep_deg for spiral; p0/p1 for straight). Returns actual_risers, verified bbox_mm (check footprint against plan!), and batch_id.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "mode": {"type": "string", "enum": ["straight", "spiral"], "default": "straight"},
                "base_level": {"type": "string", "default": "1F"},
                "top_level": {"type": "string", "default": "2F"},
                "width_mm": {"type": "number", "default": 1200},
                "risers": {"type": "integer", "default": 20},
                "p0": {"type": "array", "items": {"type": "number"}, "description": "Start [x,y] mm for straight stair."},
                "p1": {"type": "array", "items": {"type": "number"}, "description": "End [x,y] mm for straight stair."},
                "center_mm": {"type": "array", "items": {"type": "number"}, "description": "Center [x,y] mm for spiral stair."},
                "radius_mm": {"type": "number", "default": 1200},
                "start_deg": {"type": "number", "default": 0},
                "sweep_deg": {"type": "number", "default": 180},
                "clockwise": {"type": "boolean", "default": False},
                "batch_id": {"type": "string"}
            },
            "required": ["mode", "base_level", "top_level"]
        }
    },
    {
        "name": "revit_create_steps",
        "description": "Create solid, fully grounded outdoor entrance steps from top_z_mm down to bottom_z_mm (every tier extends solidly to bottom_z_mm with ZERO air gaps — NEVER build floating thin slabs for steps!). Auto-tags batch_id.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "origin_mm": {"type": "array", "items": {"type": "number"}, "description": "Center [x, y] mm of the top step edge flush against the entrance doorway/porch."},
                "direction": {"type": "array", "items": {"type": "number"}, "description": "Outward step-down direction vector [dx, dy] (e.g. [0, -1] stepping south)."},
                "width_mm": {"type": "number", "default": 1800},
                "top_z_mm": {"type": "number", "default": 0, "description": "Top elevation of highest step/threshold in mm."},
                "bottom_z_mm": {"type": "number", "default": -450, "description": "Outdoor ground/walkway elevation in mm where steps sit firmly."},
                "step_count": {"type": "integer", "default": 3},
                "tread_mm": {"type": "number", "default": 300},
                "top_landing_mm": {"type": "number", "description": "Depth of the top step/landing closest to the doorway (defaults to tread_mm)."},
                "level": {"type": "string", "default": "1F"},
                "material_name": {"type": "string", "default": "室外台阶石材"},
                "rgb": {"type": "array", "items": {"type": "integer"}},
                "batch_id": {"type": "string"}
            },
            "required": ["origin_mm"]
        }
    },
    {
        "name": "revit_create_columns",
        "description": "Batch-create native Revit architectural or structural Columns (OST_Columns / OST_StructuralColumns) from pure JSON coordinates in mm. When structural=true, auto-loads official China '混凝土 - 矩形 - 柱.rfa' / '混凝土 - 圆形 - 柱.rfa' and resizes into clean parametric types (e.g. KZ1 500x500) — NEVER fake columns with DirectShape!",
        "inputSchema": {
            "type": "object",
            "properties": {
                "columns": {
                    "type": "array",
                    "description": "Column placement list in mm; each item requires x_mm and y_mm.",
                    "items": {
                        "type": "object",
                        "properties": {
                            "x_mm": {"type": "number"},
                            "y_mm": {"type": "number"},
                            "base_level": {"type": "string"},
                            "top_level": {"type": "string"},
                            "base_offset_mm": {"type": "number"},
                            "top_offset_mm": {"type": "number"},
                            "shape": {"type": "string", "enum": ["rect", "round"]},
                            "width_mm": {"type": "number"},
                            "depth_mm": {"type": "number"},
                            "diameter_mm": {"type": "number"},
                            "rotate_deg": {"type": "number"},
                            "structural": {"type": "boolean"},
                            "type_mark": {"type": "string"},
                            "mark": {"type": "string"}
                        },
                        "required": ["x_mm", "y_mm"]
                    }
                },
                "base_level": {"type": "string", "default": "1F"},
                "top_level": {"type": "string", "default": "2F"},
                "shape": {"type": "string", "enum": ["rect", "round"], "default": "rect"},
                "structural": {"type": "boolean", "default": False, "description": "Set true for RC frame structural columns (OST_StructuralColumns)."},
                "batch_id": {"type": "string"}
            },
            "required": ["columns"]
        }
    },
    {
        "name": "revit_create_beams",
        "description": "v4.5 Civil Frame Core: Batch-create native structural Beams (OST_StructuralFraming, concrete rectangular girders/secondary beams or steel H-beams) from pure JSON endpoints p0/p1 in mm. Auto-loads China '混凝土 - 矩形梁.rfa', duplicates b×h section types (e.g. KL1_250x600), and aligns beam top to level + z_offset_mm.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "beams": {
                    "type": "array",
                    "description": "Beam segment list in mm; each item requires p0=[x0,y0] and p1=[x1,y1].",
                    "items": {
                        "type": "object",
                        "properties": {
                            "p0": {"type": "array", "items": {"type": "number"}},
                            "p1": {"type": "array", "items": {"type": "number"}},
                            "level": {"type": "string"},
                            "width_mm": {"type": "number"},
                            "height_mm": {"type": "number"},
                            "z_offset_mm": {"type": "number"},
                            "type_mark": {"type": "string"},
                            "mark": {"type": "string"},
                            "material": {"type": "string", "enum": ["concrete", "steel"]}
                        },
                        "required": ["p0", "p1"]
                    }
                },
                "level": {"type": "string", "default": "2F", "description": "Reference level for beam top (e.g. '2F' for beams supporting the 2F floor slab)."},
                "width_mm": {"type": "number", "default": 250},
                "height_mm": {"type": "number", "default": 500},
                "z_offset_mm": {"type": "number", "default": 0, "description": "Vertical offset of beam top relative to reference level in mm."},
                "material": {"type": "string", "enum": ["concrete", "steel"], "default": "concrete"},
                "disallow_join": {"type": "boolean", "default": False},
                "batch_id": {"type": "string"}
            },
            "required": ["beams"]
        }
    },
    {
        "name": "revit_create_foundations",
        "description": "v4.5 Civil Frame Core: Batch-create native isolated structural Foundations / Pile Caps (OST_StructuralFoundation) — either automatically centered under every lowest-level column (auto_under_columns=true, zero coordinate repetition!) OR at explicit foundations=[{x_mm, y_mm, ...}]. Auto-loads China '基脚 - 矩形.rfa' / '独立基础' / '桩帽'.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "auto_under_columns": {"type": "boolean", "default": True, "description": "Automatically place isolated footings under all lowest-level columns that do not yet have a footing."},
                "foundations": {
                    "type": "array",
                    "description": "Optional explicit footing list in mm; each item requires x_mm and y_mm.",
                    "items": {
                        "type": "object",
                        "properties": {
                            "x_mm": {"type": "number"},
                            "y_mm": {"type": "number"},
                            "level": {"type": "string"},
                            "length_mm": {"type": "number"},
                            "width_mm": {"type": "number"},
                            "thickness_mm": {"type": "number"},
                            "z_offset_mm": {"type": "number"},
                            "type_mark": {"type": "string"}
                        },
                        "required": ["x_mm", "y_mm"]
                    }
                },
                "level": {"type": "string", "description": "Optional base level name (auto-detects lowest column base level if omitted)."},
                "kind": {"type": "string", "enum": ["rect", "sloped", "stepped", "pile_cap"], "default": "rect"},
                "length_mm": {"type": "number", "default": 1800},
                "width_mm": {"type": "number", "default": 1800},
                "thickness_mm": {"type": "number", "default": 500},
                "z_offset_mm": {"type": "number", "default": 0, "description": "Top-of-footing Z offset from level in mm (auto-snaps to column base Z when auto_under_columns=true and omitted)."},
                "type_mark": {"type": "string", "default": "JC1"},
                "batch_id": {"type": "string"}
            }
        }
    },
    {
        "name": "revit_copy_level_elements",
        "description": "v4.5 Multi-Story Accelerator: Replicate a finished standard floor (e.g. source_level='2F' columns, beams, walls, slabs with stairwell openings, doors, windows, railings, stairs) onto multiple upper stories (target_levels=['3F','4F','5F','6F']) in one call, cleanly rebinding base/top level constraints with zero offset drift! Supports dry_run=true preview.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "source_level": {"type": "string", "description": "Finished standard floor level name to copy from (e.g. '2F')."},
                "target_levels": {
                    "type": "array",
                    "items": {"type": "string"},
                    "description": "Target upper/lower level names to copy onto (e.g. ['3F', '4F', '5F', '6F'])."
                },
                "categories": {
                    "type": "array",
                    "items": {"type": "string"},
                    "description": "Optional subset of categories to copy (defaults to ['Columns','Beams','Walls','Floors','Doors','Windows','Railings','Stairs'])."
                },
                "adjust_top_constraints": {"type": "boolean", "default": True, "description": "Automatically rebind copied walls/columns/stairs top level to the level immediately above each target_level."},
                "include_ceiling_beams": {"type": "boolean", "default": False, "description": "Set true if source_level's ceiling beams are referenced to the next level above (e.g. 3F) and should also be replicated upward."},
                "dry_run": {"type": "boolean", "default": False, "description": "Set true to preview source element counts and target level dz/top-rebind plan without modifying the model."},
                "batch_id": {"type": "string"}
            },
            "required": ["source_level", "target_levels"]
        }
    },
    {
        "name": "revit_create_rebar",
        "description": "v5.0 Flagship — 16G101 / 22G101 Chinese Pingfa to True 3D Revit Rebar (OST_Rebar): Automatically generates true 3D longitudinal bars, waist bars (G/N), 3-zone seismic dense/normal closed stirrups with 135° hooks, and orthogonal footing/slab rebar mats inside concrete Beams, Structural Columns, Foundations, or Structural Floors! Accepts raw Chinese Pingfa strings directly (e.g. pingfa='KL1 250x600 C8@100/200(2) 2C20; 4C22 G4C12' or pingfa='KZ1 500x500 12C20 C10@100/200') AND/OR explicit JSON parameters. Auto-enables 3D solid & unobscured visibility in {三维} and returns exact steel weight in kg!",
        "inputSchema": {
            "type": "object",
            "properties": {
                "host_id": {"type": "integer", "description": "Single concrete host ElementId (beam, structural column, foundation, or structural floor)."},
                "host_ids": {
                    "type": "array",
                    "items": {"type": "integer"},
                    "description": "Batch list of concrete host ElementIds to reinforce together."
                },
                "target_category": {
                    "type": "string",
                    "enum": ["beams", "columns", "foundations", "floors"],
                    "description": "Alternative to host_ids: batch-reinforce all matching concrete hosts of this category (optionally filtered by level / type_mark)."
                },
                "level": {"type": "string", "description": "Optional level filter when using target_category (e.g. '1F', '2F')."},
                "type_mark": {"type": "string", "description": "Optional Type Mark / Type Name substring filter when using target_category (e.g. 'KZ1', 'KL1')."},
                "pingfa": {
                    "type": "string",
                    "description": "Chinese 16G101/22G101 Pingfa notation string, e.g. 'KZ1 500x500 12C20 C10@100/200', 'KL1 250x600 C8@100/200(2) 2C20; 4C22 G4C12', or 'DJJ01 B:C12@150/C12@150'. Explicit JSON parameters below override parsed values."
                },
                "cover_mm": {"type": "number", "description": "Concrete cover thickness in mm (GB50010 defaults: Beam 25, Column 30, Foundation 40, Slab 15)."},
                "top_count": {"type": "integer", "description": "Beam upper longitudinal bar count."},
                "top_dia_mm": {"type": "number", "description": "Beam upper longitudinal bar diameter in mm."},
                "bottom_count": {"type": "integer", "description": "Beam lower longitudinal bar count."},
                "bottom_dia_mm": {"type": "number", "description": "Beam lower longitudinal bar diameter in mm."},
                "waist_count": {"type": "integer", "description": "Beam side waist bar total count (both faces combined, e.g. 4 for G4C12)."},
                "waist_dia_mm": {"type": "number", "description": "Beam side waist bar diameter in mm."},
                "total_count": {"type": "integer", "description": "Column total perimeter longitudinal bars (e.g. 8, 12, 16)."},
                "main_dia_mm": {"type": "number", "description": "Column longitudinal bar diameter in mm."},
                "stirrup_dia_mm": {"type": "number", "description": "Closed stirrup diameter in mm (default 8)."},
                "stirrup_dense_spacing_mm": {"type": "number", "description": "Seismic dense-zone stirrup spacing in mm (default 100)."},
                "stirrup_normal_spacing_mm": {"type": "number", "description": "Mid-span / mid-height normal stirrup spacing in mm (default 200)."},
                "dense_zone_ratio": {"type": "number", "description": "Optional explicit end dense-zone length ratio (0..0.4); omit for automatic 16G101 seismic formula."},
                "stirrup_hooks": {"type": "boolean", "default": True, "description": "Attach 135-degree 10d seismic stirrup hooks."},
                "x_dia_mm": {"type": "number", "description": "Foundation/Slab bottom X-direction bar diameter in mm."},
                "x_spacing_mm": {"type": "number", "description": "Foundation/Slab X-direction bar spacing in mm."},
                "y_dia_mm": {"type": "number", "description": "Foundation/Slab bottom Y-direction bar diameter in mm."},
                "y_spacing_mm": {"type": "number", "description": "Foundation/Slab Y-direction bar spacing in mm."},
                "top_mesh": {"type": "boolean", "description": "Include top orthogonal X/Y mesh (default true for slabs, false for isolated footings)."},
                "top_mesh_dia_mm": {"type": "number"},
                "top_mesh_spacing_mm": {"type": "number"},
                "anchorage_inset_mm": {"type": "number", "default": 40},
                "show_solid_in_3d": {"type": "boolean", "default": True, "description": "Auto-set SetSolidInView & SetUnobscuredInView on 3D views so steel bars shine clearly inside concrete."},
                "replace_existing": {"type": "boolean", "default": False, "description": "Delete existing OST_Rebar inside target hosts before generating new rebar."},
                "dry_run": {"type": "boolean", "default": False, "description": "Set true to preview parsed Pingfa rebar specs and matched valid/invalid host elements without creating any rebar."},
                "batch_id": {"type": "string"}
            }
        }
    },
    {
        "name": "revit_create_railing",
        "description": "Create a native Revit Railing along a 2D polyline (points_mm for balconies/terraces/openings) OR attach railings directly to an existing staircase (stair_id). Auto-tags batch_id.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "points_mm": {"type": "array", "description": "Ordered 2D vertices [[x0,y0], [x1,y1], ...] in mm.", "items": {"type": "array"}},
                "closed": {"type": "boolean", "default": False},
                "level": {"type": "string", "default": "2F"},
                "offset_mm": {"type": "number", "default": 0},
                "railing_type": {"type": "string"},
                "stair_id": {"type": "integer", "description": "Optional Stair ElementId to host railings directly on stair treads/stringer."},
                "position": {"type": "string", "enum": ["treads", "stringer"], "default": "treads"},
                "batch_id": {"type": "string"}
            }
        }
    },
    {
        "name": "revit_create_section",
        "description": "Create a native architectural Section view (e.g. '1-1剖面图') from two cut-line endpoints p0/p1 in mm, automatically computing right-handed viewing direction, full building Z height, Fine + ShadingWithEdges display, and hiding planting.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "name": {"type": "string", "default": "1-1剖面图"},
                "p0": {"type": "array", "items": {"type": "number"}, "description": "Start [x0, y0] mm of the section cut line."},
                "p1": {"type": "array", "items": {"type": "number"}, "description": "End [x1, y1] mm of the section cut line."},
                "look_dir": {"type": "array", "items": {"type": "number"}, "description": "Optional viewing direction [dx, dy] perpendicular to p0->p1 (auto-points into building center if omitted)."},
                "depth_mm": {"type": "number", "default": 8000},
                "min_z_mm": {"type": "number", "description": "Optional bottom crop elevation in mm (auto-detects model min Z - 1500mm)."},
                "max_z_mm": {"type": "number", "description": "Optional top crop elevation in mm (auto-detects model max Z + 2000mm)."},
                "scale": {"type": "integer", "default": 100},
                "hide_planting": {"type": "boolean", "default": True}
            },
            "required": ["p0", "p1"]
        }
    },
    {
        "name": "revit_create_rooms",
        "description": "Batch-create native Revit Rooms on a level — either at explicit named points (rooms=[{'name':'客厅','x_mm':...,'y_mm':...}]) OR auto-detecting every enclosed room circuit (auto_detect=true) — and automatically place Room Area Tags (auto-loading China '标记_房间 - 有面积'). Returns exact room areas in m2.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "level": {"type": "string", "default": "1F"},
                "view_name": {"type": "string", "description": "Optional FloorPlan view name for RoomTags (defaults to matching level's FloorPlan)."},
                "rooms": {
                    "type": "array",
                    "description": "Optional list of rooms in mm. Omit or set auto_detect=true to auto-discover all enclosed spaces.",
                    "items": {
                        "type": "object",
                        "properties": {
                            "name": {"type": "string"},
                            "number": {"type": "string"},
                            "x_mm": {"type": "number"},
                            "y_mm": {"type": "number"}
                        },
                        "required": ["x_mm", "y_mm"]
                    }
                },
                "auto_detect": {"type": "boolean", "default": False},
                "tag_rooms": {"type": "boolean", "default": True},
                "batch_id": {"type": "string"}
            }
        }
    },
    {
        "name": "revit_create_schedule",
        "description": "Create a native national-standard Revit Schedule (门明细表 / 窗明细表 / 房间面积明细表 / 墙体工程量明细表 / 柱明细表 / 结构框架梁明细表 / 独立基础明细表) grouped by Type Mark with counts and grand totals, and return the tabulated rows as JSON.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "category": {"type": "string", "enum": ["doors", "windows", "rooms", "walls", "columns", "beams", "foundations"], "default": "doors"},
                "name": {"type": "string", "description": "Optional custom schedule title (defaults to '门明细表', '窗明细表', '结构框架梁明细表', etc.)."},
                "itemize_every_instance": {"type": "boolean", "description": "False (default for doors/windows) groups identical Type Marks with Count; True (default for rooms) lists every room."}
            },
            "required": ["category"]
        }
    },
    {
        "name": "revit_export_bom_csv",
        "description": "v5.0 Civil Quantity Takeoff & Exact Steel BOM: Computes per-floor and grand-total cast-in-place Concrete Volume (m3), B-Rep Formwork Contact Area (m2), Masonry Wall Volume (m3), Empirical Rebar Estimate, AND Exact 3D Modeled OST_Rebar Weight (kg/t grouped by bar grade & diameter!), plus Door/Window counts — writing an Excel-ready UTF-8-BOM .csv file (zero Chinese garbling in Windows Excel!).",
        "inputSchema": {
            "type": "object",
            "properties": {
                "out_path": {"type": "string", "description": "Optional output .csv file path (defaults to '<rvt_dir>\\<doc_title>_BIM工程量汇总表.csv')."},
                "rebar_ratio_foundation": {"type": "number", "default": 70, "description": "Empirical rebar kg/m3 for foundations."},
                "rebar_ratio_column": {"type": "number", "default": 115, "description": "Empirical rebar kg/m3 for RC columns."},
                "rebar_ratio_beam": {"type": "number", "default": 105, "description": "Empirical rebar kg/m3 for RC beams."},
                "rebar_ratio_slab": {"type": "number", "default": 75, "description": "Empirical rebar kg/m3 for RC floor slabs."},
                "rebar_ratio_concrete_wall": {"type": "number", "default": 90, "description": "Empirical rebar kg/m3 for RC shear/retaining walls."}
            }
        }
    },
    {
        "name": "revit_create_sheet",
        "description": "Create a native Revit Sheet (图纸) with auto-loaded A0/A1/A2/A3 metric TitleBlock and automatically arrange requested views (FloorPlans, Elevations, Sections, 3D) and Schedules into a clean non-overlapping grid layout.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "sheet_number": {"type": "string", "default": "A-101"},
                "sheet_name": {"type": "string", "default": "建筑平立剖面及门窗表"},
                "paper_size": {"type": "string", "enum": ["A0", "A1", "A2", "A3"], "default": "A1"},
                "views": {
                    "type": "array",
                    "description": "List of view names (e.g. ['1F', '2F', '南', '1-1剖面图']) OR objects [{'view_name':'1F', 'view_type':'FloorPlan', 'scale':100}]."
                },
                "schedules": {
                    "type": "array",
                    "items": {"type": "string"},
                    "description": "Optional list of schedule names to place along the right side of the sheet (e.g. ['门明细表', '窗明细表'])."
                },
                "default_scale": {"type": "integer", "default": 100},
                "auto_crop_plans": {"type": "boolean", "default": True, "description": "Auto-enable tidy CropBox & AnnotationCrop on uncropped FloorPlans so distant elevation markers never push viewports off-sheet."},
                "auto_fit_scale": {"type": "boolean", "default": True, "description": "Auto-step large FloorPlans to the next standard national scale (1:150/200/250/300) if default_scale would overflow their sheet cell."}
            }
        }
    },
    {
        "name": "revit_place_trees",
        "description": "Batch-place real OST_Planting 3D trees (auto-builds a crisp green sculpted 3D planting .rfa family or loads an official library tree .rfa — NEVER fake trees with gray DirectShape GenericModel octagons!). Auto-grounds to TopographySurface and tags batch_id.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "trees": {
                    "type": "array",
                    "description": "Tree coordinates in mm; each item requires x_mm and y_mm.",
                    "items": {
                        "type": "object",
                        "properties": {
                            "x_mm": {"type": "number"},
                            "y_mm": {"type": "number"},
                            "z_mm": {"type": "number"},
                            "rotate_deg": {"type": "number"}
                        },
                        "required": ["x_mm", "y_mm"]
                    }
                },
                "style": {"type": "string", "enum": ["sculpted_3d", "rpc"], "default": "sculpted_3d"},
                "height_mm": {"type": "number", "default": 4500},
                "crown_radius_mm": {"type": "number", "default": 1400},
                "level": {"type": "string"},
                "z_mm": {"type": "number", "description": "Optional explicit ground elevation in mm (auto-detects TopographySurface Z if omitted)."},
                "rfa_path": {"type": "string", "description": "Optional explicit .rfa path to a planting family."},
                "batch_id": {"type": "string"}
            },
            "required": ["trees"]
        }
    },

    # --- 3. Batch Rollback & Snapshot Checkpoint ---
    {
        "name": "revit_list_batches",
        "description": "List all MCP-created element batches (MCP:<batch_id>) currently in the document with element counts and category breakdown.",
        "inputSchema": {"type": "object", "properties": {}}
    },
    {
        "name": "revit_rollback_batch",
        "description": "Cleanly delete all elements created in a specific MCP batch_id (or pass batch_id='latest' to undo the most recent MCP modeling batch). Supports dry_run=true preview.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "batch_id": {"type": "string", "default": "latest", "description": "Target batch_id or 'latest'."},
                "dry_run": {"type": "boolean", "default": False, "description": "Set true to preview which elements/categories would be deleted without modifying the model."}
            }
        }
    },
    {
        "name": "revit_checkpoint",
        "description": "Save the active .rvt and copy a timestamped backup snapshot into <project_dir>\\checkpoints\\ before risky modeling operations.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "label": {"type": "string", "default": "checkpoint", "description": "Short label for the snapshot filename (e.g. 'before_roof')."}
            }
        }
    },

    # --- 4. Family Library, Asymmetric Walls, Furniture & Openings ---
    {
        "name": "revit_search_library",
        "description": "Search the local official Revit 2018 .rfa family library on disk without touching Revit. Flags sibling .txt type catalogs.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "keyword": {"type": "string"},
                "subfolder": {"type": "string"},
                "only_3d": {"type": "boolean", "default": True},
                "limit": {"type": "integer", "default": 25}
            },
            "required": ["keyword"]
        }
    },
    {
        "name": "revit_resolve_arch_family",
        "description": "Resolve and natively load official Revit 2018 China architectural & structural families by semantic role ('garage_shutter', 'casement_mul', 'combo_win_3x3', 'combo_win_3x2', 'combo_win_2x1', 'awning_high_win', 'bay_window', 'entrance_door', 'glass_double_door', 'sliding_glass_door', 'wood_panel_door', 'double_wood_door', 'arch_column_rect', 'arch_column_round', 'struct_column_rect', 'struct_column_round', 'struct_beam_rect', 'struct_beam_steel', 'struct_footing_rect', 'struct_footing_sloped', 'struct_footing_stepped', 'struct_pile_cap', 'tree', 'shrub'), optionally duplicating a resized type and setting type_mark.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "role": {"type": "string"},
                "load": {"type": "boolean", "default": False},
                "new_type_name": {"type": "string"},
                "type_mark": {"type": "string", "description": "Optional Type Mark (类型标记) such as 'M1', 'C1', 'C5' for automatic plan tags."},
                "width_mm": {"type": "number"},
                "height_mm": {"type": "number"}
            },
            "required": ["role"]
        }
    },
    {
        "name": "revit_inspect_rfa",
        "description": "Open any .rfa family file read-only inside Revit 2018 and inspect category, FamilyPlacementType, solid bounding boxes, and writable parameters.",
        "inputSchema": {
            "type": "object",
            "properties": {"path": {"type": "string"}},
            "required": ["path"]
        }
    },
    {
        "name": "revit_load_family",
        "description": "Safely load an .rfa family into the active document (auto-handles .txt type catalogs and swallows non-fatal warnings).",
        "inputSchema": {
            "type": "object",
            "properties": {
                "path": {"type": "string"},
                "symbol_name": {"type": "string"},
                "overwrite": {"type": "boolean", "default": False}
            },
            "required": ["path"]
        }
    },
    {
        "name": "revit_create_asymmetric_wall_type",
        "description": "Natively create a compound WallType with structural core + exterior insulation/finish layer (e.g. 200mm core + 100mm exterior finish) for 0mm exterior dimension accuracy with CoreCenterline.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "name": {"type": "string"},
                "core_thickness_mm": {"type": "number", "default": 200},
                "exterior_finish_mm": {"type": "number", "default": 100},
                "core_material": {"type": "string", "default": "加气混凝土砌块"},
                "exterior_material": {"type": "string", "default": "米黄色涂料"},
                "exterior_rgb": {"type": "array", "items": {"type": "integer"}}
            },
            "required": ["name"]
        }
    },
    {
        "name": "revit_place_furniture",
        "description": "One-call parametric resize, placement, orientation, and exact 0.0mm 3D SOLID bounding-box snapping (X/Y/Z) for ANY loadable non-hosted or wall-hosted family (porches 门廊, entrance canopies 雨棚, custom stairs, columns, furniture, plumbing, lighting). Returns exact solid_bbox_mm.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "symbol_id": {"type": "integer"},
                "level": {"type": "string", "default": "1F"},
                "new_type_name": {"type": "string"},
                "params_mm": {"type": "object"},
                "x_mm": {"type": "number", "default": 0},
                "y_mm": {"type": "number", "default": 0},
                "elevation_mm": {"type": "number", "default": 0},
                "host_wall_id": {"type": "integer", "default": -1},
                "facing": {"type": "array", "items": {"type": "number"}, "description": "Target facing vector [dx, dy] (e.g. [0, -1] facing south)."},
                "rotate_deg": {"type": "number", "default": 0},
                "snap": {
                    "type": "object",
                    "description": "Exact 0.0mm 3D solid bounding-box snap targets in mm (ignores off-center .rfa origins!): supports min_x_mm, max_x_mm, cx_mm, min_y_mm, max_y_mm, cy_mm, min_z_mm, max_z_mm (e.g. {'max_y_mm': -100, 'cx_mm': 6000, 'min_z_mm': -450} to snap a porch flush to a south exterior wall and ground).",
                    "properties": {
                        "min_x_mm": {"type": "number"}, "max_x_mm": {"type": "number"}, "cx_mm": {"type": "number"},
                        "min_y_mm": {"type": "number"}, "max_y_mm": {"type": "number"}, "cy_mm": {"type": "number"},
                        "min_z_mm": {"type": "number"}, "max_z_mm": {"type": "number"}
                    }
                },
                "batch_id": {"type": "string"}
            },
            "required": ["symbol_id"]
        }
    },
    {
        "name": "revit_align_element",
        "description": "Align, rotate, flip, nudge, or snap ANY already-placed element (loadable porch/gate/canopy, bay window C5, door, column, stair, furniture) to exact target X/Y/Z wall or ground coordinates with 0.0mm precision using its true 3D solid bounding box.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "element_id": {"type": "integer", "description": "Target ElementId to align or flip."},
                "flip_facing": {"type": "boolean", "default": False, "description": "Flip inside/outside facing of a hosted window/door (e.g. fix inverted C5 bay window)."},
                "flip_hand": {"type": "boolean", "default": False, "description": "Flip left/right hand of a hosted door/window."},
                "facing": {"type": "array", "items": {"type": "number"}, "description": "Rotate free-standing family to face [dx, dy]."},
                "rotate_deg": {"type": "number", "default": 0},
                "dx_mm": {"type": "number", "default": 0},
                "dy_mm": {"type": "number", "default": 0},
                "dz_mm": {"type": "number", "default": 0},
                "snap": {
                    "type": "object",
                    "description": "Exact 3D solid bounding-box snap targets in mm: min_x_mm, max_x_mm, cx_mm, min_y_mm, max_y_mm, cy_mm, min_z_mm, max_z_mm.",
                    "properties": {
                        "min_x_mm": {"type": "number"}, "max_x_mm": {"type": "number"}, "cx_mm": {"type": "number"},
                        "min_y_mm": {"type": "number"}, "max_y_mm": {"type": "number"}, "cy_mm": {"type": "number"},
                        "min_z_mm": {"type": "number"}, "max_z_mm": {"type": "number"}
                    }
                }
            },
            "required": ["element_id"]
        }
    },
    {
        "name": "revit_cut_floor_opening",
        "description": "Cut a rectangular opening in a floor slab and verify actual area_before_m2 vs area_after_m2.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "floor_id": {"type": "integer"},
                "min_x_mm": {"type": "number"},
                "max_x_mm": {"type": "number"},
                "min_y_mm": {"type": "number"},
                "max_y_mm": {"type": "number"},
                "replace_existing": {"type": "boolean", "default": True}
            },
            "required": ["floor_id", "min_x_mm", "max_x_mm", "min_y_mm", "max_y_mm"]
        }
    },

    # --- 5. Site Topography, Sloped Ramps & Escape-Hatch C# Exec ---
    {
        "name": "revit_create_topography_and_pad",
        "description": "Natively create a Revit TopographySurface and optionally excavate a BuildingPad footprint (auto-tags batch_id).",
        "inputSchema": {
            "type": "object",
            "properties": {
                "bounds_mm": {"type": "array", "items": {"type": "number"}},
                "elevation_mm": {"type": "number", "default": -1200},
                "material_name": {"type": "string", "default": "场地草坪"},
                "rgb": {"type": "array", "items": {"type": "integer"}},
                "pad_level": {"type": "string"},
                "pad_polygon_mm": {"type": "array"},
                "batch_id": {"type": "string"}
            },
            "required": ["bounds_mm"]
        }
    },
    {
        "name": "revit_create_sloped_ramp",
        "description": "Natively create a verified multi-segment straight or curved sloped concrete ramp (handles SlabShapeEditor.Enable() + doc.Regenerate() and returns verified_z_drop_mm + batch_id).",
        "inputSchema": {
            "type": "object",
            "properties": {
                "level": {"type": "string", "default": "1F"},
                "floor_type": {"type": "string", "default": "场地_车库坡道_250mm"},
                "quads_mm": {
                    "type": "array",
                    "description": "List of 4-vertex ramp quads: each item requires pts=[[x0,y0],[x1,y1],[x2,y2],[x3,y3]] and z_offsets=[z0,z1,z2,z3] in mm.",
                    "items": {
                        "type": "object",
                        "properties": {
                            "pts": {"type": "array", "items": {"type": "array"}},
                            "z_offsets": {"type": "array", "items": {"type": "number"}}
                        },
                        "required": ["pts", "z_offsets"]
                    }
                },
                "replace_existing_type": {"type": "boolean", "default": False},
                "batch_id": {"type": "string"}
            },
            "required": ["quads_mm"]
        }
    },
    {
        "name": "revit_exec",
        "description": (
            "Power-user escape hatch: compile (with SHA-256 assembly caching) and execute C# 5 Revit 2018 API code on Revit's main thread. "
            "Prefer dedicated JSON tools (revit_create_walls, revit_create_floor, revit_create_roof, revit_place_openings, revit_create_stair, etc.) first. "
            "In scope: uiapp, uidoc, doc (use doc.Application, NOT app), args, MM(mm), ToMM(ft), PT(x,y,z), GetLevel(name), GetView(name, viewType), "
            "DupOrGet(baseId, newName), SetMM(elem, param, mm), SolidBBoxMM(elem), RotateToFacing(fi, tx, ty), RotateDeg(el, deg), "
            "SnapBox(el, minX, maxX, cx, minY, maxY, cy), FlipWallKeepHosted(wall), SafeLoadFamily(path, sym, overwrite) -> returns Family, Log(msg)."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "code": {"type": "string"},
                "transaction": {"type": "string", "enum": ["none", "auto"], "default": "none"},
                "transaction_name": {"type": "string", "default": "Revit2018Bridge Exec"},
                "extra_usings": {"type": "array", "items": {"type": "string"}},
                "extra_classes": {"type": "string"},
                "args": {"type": "object"},
                "timeout_ms": {"type": "integer", "default": 60000}
            },
            "required": ["code"]
        }
    },

    # --- 6. Automated QA Audit, 3D Clash Radar, Annotation, View Switching, Export & Save ---
    {
        "name": "revit_clash_check",
        "description": "v4.5 Pure-Text 3D Spatial Clash & Support Radar (built for DeepSeek/DSH & LLMs): detects (1) beams crushing door/window openings, (2) floating/unsupported beam endpoints not resting on columns/walls/girders, (3) columns blocking doors/windows, (4) floating upper-story columns, (5) beams cutting stair headroom, and (6) duplicate overlapping structural members — returning actionable 1-line Chinese fix instructions in readable_report!",
        "inputSchema": {
            "type": "object",
            "properties": {
                "tolerance_mm": {"type": "number", "default": 20, "description": "Minimum 3D intrusion depth in mm to flag a hard clash (ignores flush 0mm face touches)."},
                "support_tolerance_mm": {"type": "number", "default": 220, "description": "Search radius in mm around beam endpoints to detect supporting columns, walls, or primary girders."},
                "min_stair_headroom_mm": {"type": "number", "default": 2000}
            }
        }
    },
    {
        "name": "revit_audit_model",
        "description": "Native v3.2 one-call architectural QA auditor (13 checks): catches stairwell-vs-upper-floor clashes (uncut stair openings!), inverted protruding bay windows (C5 sticking inward!), uncovered top-story walls (missing/partial roofs), DirectShape/GenericModel placeholder abuse, floating outdoor steps/slabs, missing door/window Type Marks, unannotated FloorPlans, floating furniture, unroofed indoor fixtures, columns piercing upper slabs, flat ramps, interior elevation cameras, and windows exceeding host wall height.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "ramp_keyword": {"type": "string", "default": "坡道"}
            }
        }
    },
    {
        "name": "revit_fix_elevations",
        "description": "Natively reposition any interior N/S/E/W elevation cameras outside the full model bounding box + margin_mm, disable Far Clipping, set Fine + ShadingWithEdges, and optionally hide OST_Planting.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "margin_mm": {"type": "number", "default": 3000},
                "hide_planting": {"type": "boolean", "default": True}
            }
        }
    },
    {
        "name": "revit_auto_annotate_plan",
        "description": "Natively add multi-tier exterior Grid Dimensions and Door/Window category tags to a FloorPlan view in one call.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "view_name": {"type": "string", "default": "1F"},
                "add_grid_dimensions": {"type": "boolean", "default": True},
                "tag_doors": {"type": "boolean", "default": True},
                "tag_windows": {"type": "boolean", "default": True},
                "dim_offset_mm": {"type": "number", "default": 1800}
            }
        }
    },
    {
        "name": "revit_export_view",
        "description": "Silently export one or multiple Revit 2018 views (FloorPlan, EngineeringPlan, ThreeD, Elevation, Section) to crisp white-background PNGs.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "view_name": {"type": "string"},
                "view_type": {"type": "string"},
                "view_id": {"type": "integer"},
                "out_path": {"type": "string"},
                "views": {"type": "array"},
                "out_dir": {"type": "string"},
                "width_px": {"type": "integer", "default": 1600}
            }
        }
    },
    {
        "name": "revit_switch_view",
        "description": "Switch the active view in Revit 2018 by view_name (and optional view_type).",
        "inputSchema": {
            "type": "object",
            "properties": {
                "view_name": {"type": "string"},
                "view_type": {"type": "string"},
                "view_id": {"type": "integer"}
            }
        }
    },
    {
        "name": "revit_save",
        "description": "Silently save the active Revit 2018 document (or SaveAs to path).",
        "inputSchema": {
            "type": "object",
            "properties": {"path": {"type": "string"}}
        }
    }
]


TOOLS_BY_NAME = {t["name"]: t for t in TOOLS}

# Optional profile filtering for small-context models (--profile arch|civil|all)
PROFILE_EXCLUDES = {
    "all": set(),
    "arch": {
        "revit_create_beams",
        "revit_create_foundations",
        "revit_create_rebar",
        "revit_clash_check",
        "revit_export_bom_csv",
    },
    "civil": {
        "revit_create_steps",
        "revit_place_trees",
        "revit_create_topography_and_pad",
        "revit_create_sloped_ramp",
        "revit_create_asymmetric_wall_type",
        "revit_place_furniture",
        "revit_create_roof",
    },
}

# Common parameter aliases weak models frequently hallucinate -> real parameter names
COMMON_ALIASES = {
    "start": "p0",
    "start_pt": "p0",
    "start_point": "p0",
    "start_mm": "p0",
    "from": "p0",
    "end": "p1",
    "end_pt": "p1",
    "end_point": "p1",
    "end_mm": "p1",
    "to": "p1",
    "x": "x_mm",
    "x_coord": "x_mm",
    "y": "y_mm",
    "y_coord": "y_mm",
    "z": "z_mm",
    "elevation": "elevation_mm",
    "elev_mm": "elevation_mm",
    "width": "width_mm",
    "height": "height_mm",
    "depth": "depth_mm",
    "length": "length_mm",
    "thickness": "thickness_mm",
    "diameter": "diameter_mm",
    "radius": "radius_mm",
    "offset": "offset_mm",
    "points": "points_mm",
    "polygon": "points_mm",
    "polygon_mm": "points_mm",
    "bounds": "bounds_mm",
    "category": "target_category",
    "levels_target": "target_levels",
    "target_level": "target_levels",
    "source": "source_level",
}

# Internal pass-through keys injected by Python dispatchers (allowed even if not listed in public schema)
INTERNAL_PASSTHROUGH_KEYS = {
    "rect_rfa_path",
    "round_rfa_path",
    "struct_rect_rfa_path",
    "struct_round_rfa_path",
    "beam_rfa_path",
    "steel_rfa_path",
    "footing_rfa_path",
    "room_tag_rfa",
    "titleblock_rfa",
    "rft_path",
    "door_tag_rfa",
    "window_tag_rfa",
}


def get_tools_for_profile(profile="all"):
    p = (profile or "all").strip().lower()
    excluded = PROFILE_EXCLUDES.get(p, set())
    if not excluded:
        return TOOLS
    return [t for t in TOOLS if t["name"] not in excluded]


def _is_number(v):
    return isinstance(v, (int, float)) and not isinstance(v, bool)


def _is_integer(v):
    return isinstance(v, int) and not isinstance(v, bool)


def _is_pt2(v):
    return isinstance(v, list) and len(v) == 2 and _is_number(v[0]) and _is_number(v[1])


def _suggest_key(bad_key, allowed_keys):
    if bad_key in COMMON_ALIASES and COMMON_ALIASES[bad_key] in allowed_keys:
        return COMMON_ALIASES[bad_key]
    matches = difflib.get_close_matches(bad_key, list(allowed_keys), n=1, cutoff=0.6)
    return matches[0] if matches else None


def _check_type(val, schema_type):
    if schema_type == "string":
        return isinstance(val, str)
    if schema_type == "boolean":
        return isinstance(val, bool)
    if schema_type == "integer":
        return _is_integer(val)
    if schema_type == "number":
        return _is_number(val)
    if schema_type == "array":
        return isinstance(val, list)
    if schema_type == "object":
        return isinstance(val, dict)
    return True


def _validate_object_fields(obj, schema, prefix, errors, allow_internal=False):
    props = schema.get("properties") or {}
    allowed = set(props.keys())
    if allow_internal:
        allowed |= INTERNAL_PASSTHROUGH_KEYS

    # 1) Required fields
    for req in schema.get("required") or []:
        if req not in obj or obj[req] is None:
            alias_hit = [k for k in obj.keys() if _suggest_key(k, {req}) == req]
            if alias_hit:
                errors.append(f"缺少必填参数 '{prefix}{req}'（你传了 '{prefix}{alias_hit[0]}'，请改名为 '{req}'）")
            else:
                errors.append(f"缺少必填参数 '{prefix}{req}'")
        elif props.get(req, {}).get("type") == "string" and isinstance(obj[req], str) and not obj[req].strip():
            errors.append(f"必填字符串参数 '{prefix}{req}' 不能为空")

    # 2) Unknown keys with typo suggestions
    if props:
        for k in obj.keys():
            if k not in allowed:
                sugg = _suggest_key(k, set(props.keys()))
                if sugg:
                    errors.append(f"未知参数 '{prefix}{k}'，你是不是想写 '{sugg}'？")
                else:
                    sample = ", ".join(sorted(props.keys())[:10])
                    errors.append(f"未知参数 '{prefix}{k}'（允许的参数包括: {sample}）")

    # 3) Type, enum & nested array-of-object checks
    for k, v in obj.items():
        if v is None or k not in props:
            continue
        ps = props[k]
        st = ps.get("type")
        if st and not _check_type(v, st):
            errors.append(f"参数 '{prefix}{k}' 类型错误：需要 {st}，但收到 {type(v).__name__} ({repr(v)[:60]})")
            continue
        if "enum" in ps and v not in ps["enum"]:
            errors.append(f"参数 '{prefix}{k}' 取值 '{v}' 不合法，可选值: {ps['enum']}")
            continue
        if st == "array" and isinstance(v, list):
            item_schema = ps.get("items")
            if isinstance(item_schema, dict):
                it_type = item_schema.get("type")
                for idx, elem in enumerate(v[:50]):
                    if it_type and not _check_type(elem, it_type):
                        errors.append(f"参数 '{prefix}{k}[{idx}]' 类型错误：需要 {it_type}，但收到 {type(elem).__name__}")
                        break
                    if it_type == "object" and item_schema.get("properties") and isinstance(elem, dict):
                        _validate_object_fields(elem, item_schema, f"{prefix}{k}[{idx}].", errors)
                        if len(errors) >= 6:
                            return


def validate_tool_args(name, args):
    """Fast zero-dependency pre-validation giving weak models exact fix hints before touching Revit."""
    tool = TOOLS_BY_NAME.get(name)
    if not tool:
        sugg = difflib.get_close_matches(name or "", list(TOOLS_BY_NAME.keys()), n=3, cutoff=0.5)
        hint = f"最接近的工具名: {sugg}" if sugg else "请先调用 tools/list 查看 48 个可用工具。"
        return {"ok": False, "error": f"Unknown tool: {name}", "hint": hint}

    if args is None:
        args = {}
    if not isinstance(args, dict):
        return {
            "ok": False,
            "error": f"Invalid arguments for {name}: expected JSON object, got {type(args).__name__}.",
            "hint": "工具 arguments 必须是 JSON 对象（字典）。",
        }

    schema = tool.get("inputSchema") or {}
    errors = []
    _validate_object_fields(args, schema, "", errors, allow_internal=True)

    # 4) Domain / geometry semantic sanity checks
    if not errors:
        if name in ("revit_create_walls", "revit_create_beams"):
            key = "walls" if name == "revit_create_walls" else "beams"
            items = args.get(key) or []
            if len(items) == 0:
                errors.append(f"'{key}' 数组不能为空，请至少传入 1 条构件数据。")
            for idx, it in enumerate(items[:100]):
                p0, p1 = it.get("p0"), it.get("p1")
                if not _is_pt2(p0) or not _is_pt2(p1):
                    errors.append(f"'{key}[{idx}]' 的 p0/p1 必须是二维毫米坐标数组 [x, y]，例如 [0, 0] 和 [6000, 0]。")
                    break
                if abs(p0[0] - p1[0]) < 1.0 and abs(p0[1] - p1[1]) < 1.0:
                    errors.append(f"'{key}[{idx}]' 起终点重合（长度 < 1mm）：p0={p0}, p1={p1}，请检查坐标。")
                    break

        elif name in ("revit_create_floor", "revit_create_roof"):
            pts = args.get("points_mm") or []
            if len(pts) < 3:
                errors.append("'points_mm' 多边形至少需要 3 个二维顶点 [[x0,y0], [x1,y1], [x2,y2]]。")
            else:
                for idx, pt in enumerate(pts[:100]):
                    if not _is_pt2(pt):
                        errors.append(f"'points_mm[{idx}]' 必须是 [x, y] 数值坐标，收到 {repr(pt)[:50]}。")
                        break

        elif name == "revit_create_columns":
            if len(args.get("columns") or []) == 0:
                errors.append("'columns' 数组不能为空，请至少传入 1 根柱坐标 {x_mm, y_mm}。")

        elif name == "revit_place_openings":
            ops = args.get("openings") or []
            if len(ops) == 0:
                errors.append("'openings' 数组不能为空。")
            for idx, op in enumerate(ops[:50]):
                if not any(op.get(k) is not None for k in ("symbol_id", "family_name", "symbol_name")):
                    errors.append(f"'openings[{idx}]' 缺少族标识，请传 symbol_id 或 family_name（先用 revit_resolve_arch_family(load=true) 获取）。")
                    break
                has_xy = op.get("x_mm") is not None and op.get("y_mm") is not None
                has_wall_off = op.get("wall_id") is not None and op.get("offset_along_wall_mm") is not None
                if not has_xy and not has_wall_off:
                    errors.append(f"'openings[{idx}]' 缺少定位坐标：请传 (x_mm, y_mm) 或 (wall_id, offset_along_wall_mm)。")
                    break

        elif name == "revit_create_stair":
            mode = args.get("mode", "straight")
            if mode == "straight":
                p0, p1 = args.get("p0"), args.get("p1")
                if not _is_pt2(p0) or not _is_pt2(p1):
                    errors.append("直跑楼梯 (mode='straight') 必须提供 p0=[x0,y0] 和 p1=[x1,y1] 毫米坐标。")
                elif abs(p0[0] - p1[0]) < 10.0 and abs(p0[1] - p1[1]) < 10.0:
                    errors.append("直跑楼梯 p0 与 p1 过于接近或重合，请检查梯段长度。")
            elif mode == "spiral":
                if not _is_pt2(args.get("center_mm")):
                    errors.append("螺旋楼梯 (mode='spiral') 必须提供 center_mm=[cx, cy] 圆心坐标。")

        elif name == "revit_create_section":
            p0, p1 = args.get("p0"), args.get("p1")
            if not _is_pt2(p0) or not _is_pt2(p1):
                errors.append("剖面切线 p0/p1 必须是二维坐标 [x, y]（单位 mm）。")
            elif abs(p0[0] - p1[0]) < 10.0 and abs(p0[1] - p1[1]) < 10.0:
                errors.append("剖面切线 p0 与 p1 不能重合。")

        elif name == "revit_create_railing":
            if not args.get("stair_id") and len(args.get("points_mm") or []) < 2:
                errors.append("revit_create_railing 必须提供 stair_id（绑定楼梯）或至少 2 个顶点的 points_mm 折线。")

        elif name == "revit_create_rebar":
            has_host = (args.get("host_id") is not None and args.get("host_id", 0) > 0) or bool(args.get("host_ids"))
            if not has_host and not args.get("target_category"):
                errors.append("请指定配筋宿主：传 host_id、host_ids=[...]，或 target_category='beams'|'columns'|'foundations'|'floors'。")

        elif name == "revit_create_foundations":
            if args.get("auto_under_columns") is False and len(args.get("foundations") or []) == 0:
                errors.append("当 auto_under_columns=false 时，必须提供非空的 foundations=[{x_mm, y_mm, ...}] 坐标列表。")

        elif name == "revit_copy_level_elements":
            if len(args.get("target_levels") or []) == 0:
                errors.append("'target_levels' 不能为空，例如 ['3F', '4F', '5F']。")

        elif name == "revit_cut_floor_opening":
            if args["min_x_mm"] >= args["max_x_mm"] or args["min_y_mm"] >= args["max_y_mm"]:
                errors.append(
                    f"洞口坐标范围无效：必须满足 min_x_mm < max_x_mm 且 min_y_mm < max_y_mm，"
                    f"收到 X=[{args['min_x_mm']}, {args['max_x_mm']}], Y=[{args['min_y_mm']}, {args['max_y_mm']}]。"
                )

        elif name == "revit_create_topography_and_pad":
            b = args.get("bounds_mm") or []
            if len(b) != 4 or not all(_is_number(x) for x in b):
                errors.append("'bounds_mm' 必须是 4 个毫米数值 [min_x, min_y, max_x, max_y]。")
            elif b[0] >= b[2] or b[1] >= b[3]:
                errors.append(f"'bounds_mm' 必须满足 min_x < max_x 且 min_y < max_y，收到 {b}。")

        elif name == "revit_create_sloped_ramp":
            quads = args.get("quads_mm") or []
            if len(quads) == 0:
                errors.append("'quads_mm' 不能为空。")
            for idx, q in enumerate(quads[:50]):
                pts = q.get("pts") or []
                zs = q.get("z_offsets") or []
                if len(pts) != 4 or not all(_is_pt2(pt) for pt in pts):
                    errors.append(f"'quads_mm[{idx}].pts' 必须是 4 个二维顶点 [[x0,y0], ..., [x3,y3]]。")
                    break
                if len(zs) != 4 or not all(_is_number(z) for z in zs):
                    errors.append(f"'quads_mm[{idx}].z_offsets' 必须是与 4 个顶点对应的 4 个 Z 偏移数值（mm）。")
                    break

        elif name == "revit_create_steps":
            if not _is_pt2(args.get("origin_mm")):
                errors.append("'origin_mm' 必须是二维坐标 [x, y]（单位 mm）。")

        elif name == "revit_place_trees":
            if len(args.get("trees") or []) == 0:
                errors.append("'trees' 数组不能为空。")

        elif name == "revit_resolve_arch_family":
            role = (args.get("role") or "").strip()
            if role and role not in ARCH_ROLE_PRESETS:
                # Allow Chinese/free keywords to fall through to disk search, only warn if clearly a typo of a preset
                pass

    if errors:
        return {
            "ok": False,
            "error": f"Parameter validation failed for '{name}': " + "; ".join(errors[:6]),
            "validation_errors": errors[:6],
            "hint": "请根据 validation_errors 修正参数名或坐标格式后重试（本次未向 Revit 发送请求，未修改模型）。",
        }
    return None


def call_bridge(route, payload=None, timeout=65):
    url = BASE_URL + route
    headers = {"Accept": "application/json"}
    token = _load_bridge_token()
    if token:
        headers["X-Bridge-Token"] = token
    data = None
    method = "GET"
    if payload is not None:
        data = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        headers["Content-Type"] = "application/json; charset=utf-8"
        method = "POST"
    req = urllib.request.Request(url, data=data, headers=headers, method=method)
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    try:
        with opener.open(req, timeout=timeout) as resp:
            return json.loads(resp.read().decode("utf-8", errors="replace"))
    except urllib.error.HTTPError as e:
        raw = e.read().decode("utf-8", errors="replace")
        try:
            parsed = json.loads(raw)
        except Exception:
            parsed = {"ok": False, "http_status": e.code, "error": raw}
        if e.code == 401 and "hint" not in parsed:
            parsed["hint"] = "本地 Token 校验失败。请核对 REVIT_BRIDGE_TOKEN 与 %LOCALAPPDATA%\\Revit2018Bridge\\bridge.token，或运行 doctor.bat 排查。"
        return parsed
    except Exception as e:
        return {
            "ok": False,
            "error": f"Bridge unreachable at {BASE_URL} (is Revit 2018 running with Revit2018Bridge loaded?): {e}",
            "hint": "请确认 Revit 2018 已启动并在插件提示中点击「总是加载」；若仍无法连接，请运行仓库根目录 doctor.bat 一键诊断。",
        }


def search_library(args):
    keyword = (args.get("keyword") or "").strip().lower()
    subfolder = (args.get("subfolder") or "").strip()
    only_3d = bool(args.get("only_3d", True))
    limit = int(args.get("limit", 25))
    root = os.path.join(LIBRARY_ROOT, subfolder) if subfolder else LIBRARY_ROOT
    if not os.path.isdir(root):
        return {
            "ok": False,
            "error": f"Library folder not found: {root}",
            "hint": "未找到 Revit 2018 族库目录。请在 MCP 配置的 env 中设置 REVIT_LIBRARY_ROOT 指向本机 .rfa 族库根目录，或运行 doctor.bat 检查。",
        }
    matches = []
    for dirpath, _, filenames in os.walk(root):
        if only_3d and (os.sep + "2D" + os.sep in dirpath + os.sep or dirpath.endswith(os.sep + "2D")):
            continue
        for fn in filenames:
            if not fn.lower().endswith(".rfa"):
                continue
            if only_3d and "2d" in fn.lower() and "3d" not in fn.lower():
                continue
            full = os.path.join(dirpath, fn)
            rel = os.path.relpath(full, LIBRARY_ROOT)
            if not keyword or keyword in rel.lower():
                has_txt = os.path.isfile(os.path.splitext(full)[0] + ".txt")
                matches.append({"rel": rel, "path": full, "has_txt_catalog": has_txt})
                if len(matches) >= limit:
                    return {"ok": True, "root": root, "count": len(matches), "truncated": True, "matches": matches}
    return {"ok": True, "root": root, "count": len(matches), "truncated": False, "matches": matches}


def resolve_arch_family(args):
    role = (args.get("role") or "").strip()
    keywords, sub = ARCH_ROLE_PRESETS.get(role, ([role], ""))
    best = None
    for kw in keywords:
        res = search_library({"keyword": kw, "subfolder": sub, "only_3d": True, "limit": 5})
        if res.get("ok") and res.get("matches"):
            best = res["matches"][0]
            break
    if not best and sub:
        for kw in keywords:
            res = search_library({"keyword": kw, "subfolder": "", "only_3d": True, "limit": 5})
            if res.get("ok") and res.get("matches"):
                best = res["matches"][0]
                break
    if not best:
        sugg = difflib.get_close_matches(role, list(ARCH_ROLE_PRESETS.keys()), n=3, cutoff=0.4)
        out = {
            "ok": False,
            "role": role,
            "error": f"No matching 3D .rfa found for role '{role}' under {LIBRARY_ROOT}",
            "available_roles": sorted(ARCH_ROLE_PRESETS.keys()),
        }
        if sugg:
            out["hint"] = f"未找到角色 '{role}'，你是不是想用 {sugg}？也可用 revit_search_library 按中文关键词搜索。"
        else:
            out["hint"] = "请从 available_roles 中选择预设角色，或调用 revit_search_library(keyword=...) 手动查找 .rfa 文件。"
        return out
    if not args.get("load", False):
        return {"ok": True, "role": role, "resolved": best}

    payload = {"rfa_path": best["path"]}
    if args.get("new_type_name"):
        payload["new_type_name"] = args["new_type_name"]
    if args.get("type_mark"):
        payload["type_mark"] = args["type_mark"]
    if args.get("width_mm") is not None:
        payload["width_mm"] = float(args["width_mm"])
    if args.get("height_mm") is not None:
        payload["height_mm"] = float(args["height_mm"])
    loaded = call_bridge("/load_arch_family", payload, timeout=90)
    if loaded.get("ok"):
        loaded["resolved"] = best
    return loaded


DIRECT_ROUTES = {
    "revit_summary": ("/summary", 65),
    "revit_spatial_summary": ("/spatial_summary", 65),
    "revit_new_document": ("/new_doc", 120),
    "revit_open_document": ("/open_doc", 120),
    "revit_inspect_rvt_readonly": ("/inspect_rvt_readonly", 120),
    "revit_read_linked_cad": ("/read_linked_cad", 120),
    "revit_query_elements": ("/query_elements", 65),
    "revit_create_levels_grids": ("/create_levels_grids", 65),
    "revit_create_walls": ("/create_walls", 65),
    "revit_create_floor": ("/create_floor", 65),
    "revit_create_roof": ("/create_roof", 65),
    "revit_place_openings": ("/place_openings", 65),
    "revit_create_stair": ("/create_stair", 90),
    "revit_create_steps": ("/create_steps", 65),
    "revit_create_railing": ("/create_railing", 65),
    "revit_copy_level_elements": ("/copy_level_elements", 120),
    "revit_create_rebar": ("/create_rebar", 120),
    "revit_create_section": ("/create_section", 65),
    "revit_create_schedule": ("/create_schedule", 65),
    "revit_export_bom_csv": ("/export_bom_csv", 90),
    "revit_list_batches": ("/list_batches", 65),
    "revit_rollback_batch": ("/rollback_batch", 65),
    "revit_checkpoint": ("/checkpoint", 90),
    "revit_inspect_rfa": ("/inspect_rfa", 65),
    "revit_load_family": ("/load_family", 90),
    "revit_create_asymmetric_wall_type": ("/create_asymmetric_wall_type", 65),
    "revit_place_furniture": ("/place_furniture", 65),
    "revit_align_element": ("/align_element", 65),
    "revit_cut_floor_opening": ("/cut_floor_opening", 65),
    "revit_create_topography_and_pad": ("/create_topography_and_pad", 65),
    "revit_create_sloped_ramp": ("/create_sloped_ramp", 90),
    "revit_clash_check": ("/clash_check", 90),
    "revit_audit_model": ("/audit_model", 65),
    "revit_fix_elevations": ("/fix_elevations", 65),
    "revit_auto_annotate_plan": ("/auto_annotate_plan", 65),
    "revit_export_view": ("/export_view", 90),
    "revit_switch_view": ("/switch_view", 65),
    "revit_save": ("/save", 90),
}


def dispatch_tool(name, args):
    val_err = validate_tool_args(name, args)
    if val_err is not None:
        return val_err
    args = args or {}
    if name == "revit_health":
        res = call_bridge("/health")
        res["bridge_url"] = BASE_URL
        res["library_root"] = LIBRARY_ROOT
        res["library_exists"] = os.path.isdir(LIBRARY_ROOT)
        res["token_loaded"] = bool(_load_bridge_token())
        res["mcp_version"] = SERVER_INFO["version"]
        if res.get("ok"):
            bridge_ver = str(res.get("version") or "").strip()
            res["bridge_version"] = bridge_ver
            if bridge_ver and bridge_ver != SERVER_INFO["version"]:
                res["version_mismatch"] = True
                res["warning"] = (
                    f"Version mismatch: Revit loaded DLL is v{bridge_ver}, while Python MCP is v{SERVER_INFO['version']}. "
                    "Close Revit 2018 and re-run install.bat to compile the latest DLL, then restart Revit."
                )
            else:
                res["version_mismatch"] = False
        return res
    if name == "revit_search_library":
        return search_library(args)
    if name == "revit_resolve_arch_family":
        return resolve_arch_family(args)
    if name == "revit_create_columns":
        payload = dict(args)
        if not payload.get("rect_rfa_path"):
            r1 = resolve_arch_family({"role": "arch_column_rect", "load": False})
            if r1.get("ok") and r1.get("resolved"):
                payload["rect_rfa_path"] = r1["resolved"]["path"]
        if not payload.get("round_rfa_path"):
            r2 = resolve_arch_family({"role": "arch_column_round", "load": False})
            if r2.get("ok") and r2.get("resolved"):
                payload["round_rfa_path"] = r2["resolved"]["path"]
        if not payload.get("struct_rect_rfa_path"):
            rs1 = resolve_arch_family({"role": "struct_column_rect", "load": False})
            if rs1.get("ok") and rs1.get("resolved"):
                payload["struct_rect_rfa_path"] = rs1["resolved"]["path"]
        if not payload.get("struct_round_rfa_path"):
            rs2 = resolve_arch_family({"role": "struct_column_round", "load": False})
            if rs2.get("ok") and rs2.get("resolved"):
                payload["struct_round_rfa_path"] = rs2["resolved"]["path"]
        return call_bridge("/create_columns", payload, timeout=90)
    if name == "revit_create_beams":
        payload = dict(args)
        if not payload.get("beam_rfa_path"):
            rb = resolve_arch_family({"role": "struct_beam_rect", "load": False})
            if rb.get("ok") and rb.get("resolved"):
                payload["beam_rfa_path"] = rb["resolved"]["path"]
        if not payload.get("steel_rfa_path"):
            rs = resolve_arch_family({"role": "struct_beam_steel", "load": False})
            if rs.get("ok") and rs.get("resolved"):
                payload["steel_rfa_path"] = rs["resolved"]["path"]
        return call_bridge("/create_beams", payload, timeout=90)
    if name == "revit_create_foundations":
        payload = dict(args)
        if not payload.get("footing_rfa_path"):
            kind = (payload.get("kind") or "rect").strip().lower()
            role_map = {
                "pile_cap": "struct_pile_cap",
                "sloped": "struct_footing_sloped",
                "stepped": "struct_footing_stepped",
                "rect": "struct_footing_rect",
            }
            rf = resolve_arch_family({"role": role_map.get(kind, "struct_footing_rect"), "load": False})
            if rf.get("ok") and rf.get("resolved"):
                payload["footing_rfa_path"] = rf["resolved"]["path"]
        return call_bridge("/create_foundations", payload, timeout=90)
    if name == "revit_create_rooms":
        payload = dict(args)
        if not payload.get("room_tag_rfa"):
            rt = _find_room_tag_rfa()
            if rt:
                payload["room_tag_rfa"] = rt
        return call_bridge("/create_rooms", payload, timeout=65)
    if name == "revit_create_sheet":
        payload = dict(args)
        if not payload.get("titleblock_rfa"):
            tb = _find_titleblock_rfa(payload.get("paper_size", "A1"))
            if tb:
                payload["titleblock_rfa"] = tb
        return call_bridge("/create_sheet", payload, timeout=90)
    if name == "revit_place_trees":
        payload = dict(args)
        if not payload.get("rft_path"):
            rft = _detect_planting_rft()
            if rft:
                payload["rft_path"] = rft
        if not payload.get("rfa_path"):
            res_tree = resolve_arch_family({"role": "tree", "load": False})
            if res_tree.get("ok") and res_tree.get("resolved"):
                payload["rfa_path"] = res_tree["resolved"]["path"]
        return call_bridge("/place_trees", payload, timeout=90)
    if name == "revit_auto_annotate_plan":
        payload = dict(args)
        if not payload.get("door_tag_rfa"):
            dt = _find_tag_rfa("door")
            if dt:
                payload["door_tag_rfa"] = dt
        if not payload.get("window_tag_rfa"):
            wt = _find_tag_rfa("window")
            if wt:
                payload["window_tag_rfa"] = wt
        return call_bridge("/auto_annotate_plan", payload, timeout=65)
    if name == "revit_exec":
        t_s = max(65, int(args.get("timeout_ms", 60000)) // 1000 + 10)
        return call_bridge("/exec", args, timeout=t_s)
    if name in DIRECT_ROUTES:
        route, timeout = DIRECT_ROUTES[name]
        payload = None if name in ("revit_summary", "revit_list_batches") else args
        return call_bridge(route, payload, timeout=timeout)
    return {"ok": False, "error": f"Unknown tool: {name}"}


def send_msg(obj):
    line = json.dumps(obj, ensure_ascii=False)
    sys.stdout.write(line + "\n")
    sys.stdout.flush()


def handle_rpc_message(msg, profile="all"):
    """Process a single JSON-RPC 2.0 MCP message and return response dict (or None for notifications)."""
    req_id = msg.get("id")
    method = msg.get("method")
    params = msg.get("params") or {}

    if method == "initialize":
        return {
            "jsonrpc": "2.0",
            "id": req_id,
            "result": {
                "protocolVersion": params.get("protocolVersion", "2024-11-05"),
                "capabilities": {"tools": {}},
                "serverInfo": SERVER_INFO,
                "instructions": MCP_INSTRUCTIONS,
            },
        }
    if method == "notifications/initialized":
        return None
    if method == "ping":
        return {"jsonrpc": "2.0", "id": req_id, "result": {}}
    if method == "tools/list":
        return {"jsonrpc": "2.0", "id": req_id, "result": {"tools": get_tools_for_profile(profile)}}
    if method == "tools/call":
        tname = params.get("name")
        targs = params.get("arguments")
        res = dispatch_tool(tname, targs)
        is_err = not bool(res.get("ok", False))
        return {
            "jsonrpc": "2.0",
            "id": req_id,
            "result": {
                "content": [{"type": "text", "text": json.dumps(res, ensure_ascii=False, indent=2)}],
                "isError": is_err,
            },
        }
    if req_id is not None:
        return {
            "jsonrpc": "2.0",
            "id": req_id,
            "error": {"code": -32601, "message": f"Method not found: {method}"},
        }
    return None


def main(argv=None):
    parser = argparse.ArgumentParser(description="Revit 2018 Bridge stdio MCP Server v5.1.0")
    parser.add_argument(
        "--profile",
        choices=["all", "arch", "civil"],
        default=(os.environ.get("REVIT_MCP_PROFILE") or "all").strip().lower(),
        help="Tool profile exposed in tools/list (all=48, arch=43, civil=41). Default: all.",
    )
    parsed, _ = parser.parse_known_args(argv)
    profile = parsed.profile if parsed.profile in PROFILE_EXCLUDES else "all"

    try:
        sys.stdin.reconfigure(encoding="utf-8", errors="replace")
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    except Exception:
        pass
    for raw_line in sys.stdin:
        raw_line = raw_line.strip()
        if not raw_line:
            continue
        try:
            msg = json.loads(raw_line)
        except Exception:
            continue
        resp = handle_rpc_message(msg, profile=profile)
        if resp is not None:
            send_msg(resp)


if __name__ == "__main__":
    main()

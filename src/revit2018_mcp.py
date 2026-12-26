# -*- coding: utf-8 -*-
"""Zero-dependency stdio MCP Server v4.0 wrapping Revit2018Bridge (http://127.0.0.1:48884)."""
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
SERVER_INFO = {"name": "revit2018-bridge", "version": "4.0.0"}

MCP_INSTRUCTIONS = (
    "Revit 2018 Bridge v4.0 Mandatory Engineering Rules (40 Native Tools):\n"
    "1. NEVER fake trees, columns, railings, entrance steps, doors, windows, or stairs with DirectShape or OST_GenericModel gray blocks/octagons. "
    "ALWAYS use native tools: revit_place_trees (real OST_Planting 3D trees), revit_create_columns (real OST_Columns), revit_create_railing, "
    "revit_create_steps (solid grounded steps), revit_resolve_arch_family, revit_search_library, or user-provided .rfa files via revit_load_family.\n"
    "2. CAD (.dwg/.dxf) AUTO-CONVERSION: If the user provides or links a CAD drawing, ALWAYS call revit_read_linked_cad(summary_only=true) first "
    "to inspect exact layer names and suggested_x_grids_mm/suggested_y_grids_mm, then query specific layers (e.g. layer_filter=['AXIS','WALL','COL']) "
    "to model from exact 0.1mm coordinates instead of guessing.\n"
    "3. PREFER NATIVE JSON BUILDING BLOCKS over revit_exec: revit_create_levels_grids (pass cleanup_default_levels=true on new projects), "
    "revit_create_walls, revit_create_columns, revit_create_floor (supports replace_floor_id and openings_mm), revit_create_roof, "
    "revit_place_openings (auto_orient_exterior=true auto-flips protruding bay windows like C5 outward!), revit_create_stair, revit_create_railing, "
    "revit_create_steps, revit_place_trees, revit_align_element, revit_create_section, revit_create_rooms, revit_create_schedule, revit_create_sheet.\n"
    "4. ALIGNING CUSTOM LOADABLE .RFA FAMILIES (porches 门廊, canopies 雨棚, custom stairs): Custom .rfa origins are often off-center! "
    "Call revit_inspect_rfa first to check alignment_hint/overall_solid_bbox_mm, then align with revit_place_furniture(snap={...}) or revit_align_element(snap={...}) for 0.0mm wall & ground flushness.\n"
    "5. FLOOR SLABS & BAY WINDOWS: Cut stairwell openings via revit_create_floor(openings_mm=[...]) or revit_cut_floor_opening. "
    "Always pass type_mark ('M1'/'C1'/'C5') on doors/windows and keep auto_orient_exterior=true.\n"
    "6. MANDATORY FINISH GATE — before declaring done, ALWAYS run in order:\n"
    "   (a) revit_fix_elevations()\n"
    "   (b) revit_auto_annotate_plan(view_name=...) on every main FloorPlan (e.g. 1F, 2F)\n"
    "   (c) Optional deliverables if requested: revit_create_section, revit_create_rooms, revit_create_schedule (doors/windows/rooms), revit_create_sheet\n"
    "   (d) revit_audit_model() (13 checks) — fix EVERY reported issue until passed=true\n"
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
    "arch_column_rect":   (["矩形柱", "柱 - 矩形", "建筑柱", "装饰柱"], "建筑\\柱"),
    "arch_column_round":  (["圆柱", "圆形柱", "多立克", "罗马柱"], "建筑\\柱"),
    "tree":               (["乔木", "落叶", "常绿", "RPC 树", "树"], "建筑\\植物"),
    "shrub":              (["灌木", "绿篱", "花草"], "建筑\\植物"),
}

TOOLS = [
    # --- 1. Connectivity, Discovery & Safe Multi-File Inspection ---
    {
        "name": "revit_health",
        "description": "Check Revit 2018 Bridge v3.0 connectivity, auth status, version, active document path, active view, and detected family library root.",
        "inputSchema": {"type": "object", "properties": {}}
    },
    {
        "name": "revit_summary",
        "description": "Instant read-only X-ray of the active Revit 2018 document: levels (mm), grids (mm), printable views, and element counts by category.",
        "inputSchema": {"type": "object", "properties": {}}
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
        "description": "Link a local .dwg/.dxf CAD drawing (optional dwg_path) and/or extract exact 0.1mm vector coordinates, layer statistics, bounds, and suggested X/Y grid lines from an already-linked CAD (ImportInstance) in Revit 2018 — enables precision CAD-to-BIM modeling without guessing from screenshots!",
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
                "min_length_mm": {"type": "number", "default": 100},
                "max_segments": {"type": "integer", "default": 800},
                "summary_only": {"type": "boolean", "default": False, "description": "Set true on first call to inspect all layer names, counts, and suggested grids cleanly before querying wall/axis layers."}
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
                        "enum": ["Walls", "Floors", "Doors", "Windows", "Stairs", "Railings", "Roofs", "GenericModels", "FloorOpenings", "Furniture", "PlumbingFixtures", "LightingFixtures"]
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
                    "description": "[{'name': 'B1', 'elevation_mm': -3000, 'create_plan': true}, ...]",
                    "items": {"type": "object"}
                },
                "x_grids": {
                    "type": "array",
                    "description": "Vertical grid lines: [{'name': '1', 'x_mm': 0}, ...]",
                    "items": {"type": "object"}
                },
                "y_grids": {
                    "type": "array",
                    "description": "Horizontal grid lines: [{'name': 'A', 'y_mm': 0}, ...]",
                    "items": {"type": "object"}
                },
                "grid_extension_mm": {"type": "number", "default": 3000},
                "cleanup_default_levels": {"type": "boolean", "default": False, "description": "Set true on new projects to safely delete unused leftover template levels ('标高 1', '标高 2', 'Level 1', 'Level 2')."},
                "batch_id": {"type": "string", "description": "Optional custom batch tag for rollback."}
            }
        }
    },
    {
        "name": "revit_create_walls",
        "description": "Batch-create straight or curved Walls from pure JSON coordinates in mm (supports CoreCenterline / WallCenterline / FinishFaceExterior, base/top level constraints, and automatic batch_id rollback tagging).",
        "inputSchema": {
            "type": "object",
            "properties": {
                "walls": {
                    "type": "array",
                    "description": "[{'p0': [0,0], 'p1': [5400,0], 'mid': [optional arc midpt], 'wall_type': '...', 'base_level': 'F1', 'top_level': 'F2', 'height_mm': 3600, 'base_offset_mm': 0, 'location_line': 'CoreCenterline', 'flip': false, 'structural': false}]",
                    "items": {"type": "object"}
                },
                "base_level": {"type": "string", "default": "F1"},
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
                "level": {"type": "string", "default": "F1"},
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
                "level": {"type": "string", "default": "F3"},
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
        "description": "Batch-place Doors and Windows hosted on walls from JSON — auto-matching nearest wall by (x_mm, y_mm) or wall_id. Built-in v3.2 3D protrusion exterior auto-orientation (auto_orient_exterior=true by default for windows: measures actual 3D solid protrusion and auto-flips inverted bay windows like C5 outward!). Supports type_mark ('M1'/'C1'/'C5') & batch_id.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "openings": {
                    "type": "array",
                    "description": "[{'symbol_id': 12345 (or family_name/symbol_name), 'type_mark': 'C5', 'mark': optional, 'level': '1F', 'wall_id': optional, 'offset_along_wall_mm': optional, 'x_mm': 2700, 'y_mm': 0, 'sill_height_mm': 900, 'exterior_dir': [0,-1] (optional explicit outward vector), 'auto_orient_exterior': true, 'flip_facing': false, 'flip_hand': false}]",
                    "items": {"type": "object"}
                },
                "level": {"type": "string", "default": "F1"},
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
                "base_level": {"type": "string", "default": "F1"},
                "top_level": {"type": "string", "default": "F2"},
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
        "description": "Batch-create native Revit architectural or structural Columns (OST_Columns / OST_StructuralColumns) from pure JSON coordinates in mm. Auto-loads official China 矩形柱.rfa / 圆形柱.rfa and resizes into clean parametric types — NEVER fake columns with DirectShape!",
        "inputSchema": {
            "type": "object",
            "properties": {
                "columns": {
                    "type": "array",
                    "description": "[{'x_mm': 0, 'y_mm': 0, 'base_level': '1F', 'top_level': '2F', 'base_offset_mm': 0, 'top_offset_mm': 0, 'shape': 'rect'|'round', 'width_mm': 400, 'depth_mm': 400, 'diameter_mm': optional, 'rotate_deg': 0, 'structural': false}]",
                    "items": {"type": "object"}
                },
                "base_level": {"type": "string", "default": "1F"},
                "top_level": {"type": "string", "default": "2F"},
                "shape": {"type": "string", "enum": ["rect", "round"], "default": "rect"},
                "batch_id": {"type": "string"}
            },
            "required": ["columns"]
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
                    "description": "Optional list of [{'name': '客厅', 'number': '101', 'x_mm': 3000, 'y_mm': 2400}, ...]. Omit or set auto_detect=true to auto-discover all enclosed spaces.",
                    "items": {"type": "object"}
                },
                "auto_detect": {"type": "boolean", "default": False},
                "tag_rooms": {"type": "boolean", "default": True},
                "batch_id": {"type": "string"}
            }
        }
    },
    {
        "name": "revit_create_schedule",
        "description": "Create a native national-standard Revit Schedule (门明细表 / 窗明细表 / 房间面积明细表 / 墙体工程量明细表 / 柱明细表) grouped by Type Mark with counts and grand totals, and return the tabulated rows as JSON.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "category": {"type": "string", "enum": ["doors", "windows", "rooms", "walls", "columns"], "default": "doors"},
                "name": {"type": "string", "description": "Optional custom schedule title (defaults to '门明细表', '窗明细表', '房间面积明细表', etc.)."},
                "itemize_every_instance": {"type": "boolean", "description": "False (default for doors/windows) groups identical Type Marks with Count; True (default for rooms) lists every room."}
            },
            "required": ["category"]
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
                "default_scale": {"type": "integer", "default": 100}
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
                    "description": "[{'x_mm': -4000, 'y_mm': -3000, 'z_mm': optional, 'rotate_deg': optional}, ...]",
                    "items": {"type": "object"}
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
        "description": "Cleanly delete all elements created in a specific MCP batch_id (or pass batch_id='latest' to undo the most recent MCP modeling batch).",
        "inputSchema": {
            "type": "object",
            "properties": {
                "batch_id": {"type": "string", "default": "latest", "description": "Target batch_id or 'latest'."}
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
        "description": "Resolve and natively load rich official Revit 2018 China architectural families by semantic role ('garage_shutter', 'casement_mul', 'combo_win_3x3', 'combo_win_3x2', 'combo_win_2x1', 'awning_high_win', 'bay_window', 'entrance_door', 'glass_double_door', 'sliding_glass_door', 'wood_panel_door', 'double_wood_door', 'arch_column_rect', 'arch_column_round', 'tree', 'shrub'), optionally duplicating a resized type and setting type_mark ('M1'/'C5').",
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
                "level": {"type": "string", "default": "GL"},
                "floor_type": {"type": "string", "default": "场地_车库坡道_250mm"},
                "quads_mm": {"type": "array", "items": {"type": "object"}},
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

    # --- 6. Automated QA Audit, Annotation, View Switching, Export & Save ---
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
                "view_name": {"type": "string", "default": "F1"},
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
            return json.loads(raw)
        except Exception:
            return {"ok": False, "http_status": e.code, "error": raw}
    except Exception as e:
        return {"ok": False, "error": f"Bridge unreachable at {BASE_URL} (is Revit 2018 running with Revit2018Bridge loaded?): {e}"}


def search_library(args):
    keyword = (args.get("keyword") or "").strip().lower()
    subfolder = (args.get("subfolder") or "").strip()
    only_3d = bool(args.get("only_3d", True))
    limit = int(args.get("limit", 25))
    root = os.path.join(LIBRARY_ROOT, subfolder) if subfolder else LIBRARY_ROOT
    if not os.path.isdir(root):
        return {"ok": False, "error": f"Library folder not found: {root}"}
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
        return {"ok": False, "role": role, "error": f"No matching 3D .rfa found for role '{role}' under {LIBRARY_ROOT}"}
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
    "revit_create_section": ("/create_section", 65),
    "revit_create_schedule": ("/create_schedule", 65),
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
    "revit_audit_model": ("/audit_model", 65),
    "revit_fix_elevations": ("/fix_elevations", 65),
    "revit_auto_annotate_plan": ("/auto_annotate_plan", 65),
    "revit_export_view": ("/export_view", 90),
    "revit_switch_view": ("/switch_view", 65),
    "revit_save": ("/save", 90),
}


def dispatch_tool(name, args):
    args = args or {}
    if name == "revit_health":
        res = call_bridge("/health")
        res["bridge_url"] = BASE_URL
        res["library_root"] = LIBRARY_ROOT
        res["library_exists"] = os.path.isdir(LIBRARY_ROOT)
        res["token_loaded"] = bool(_load_bridge_token())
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
        return call_bridge("/create_columns", payload, timeout=90)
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


def main():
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

        req_id = msg.get("id")
        method = msg.get("method")
        params = msg.get("params") or {}

        if method == "initialize":
            send_msg({
                "jsonrpc": "2.0",
                "id": req_id,
                "result": {
                    "protocolVersion": params.get("protocolVersion", "2024-11-05"),
                    "capabilities": {"tools": {}},
                    "serverInfo": SERVER_INFO,
                    "instructions": MCP_INSTRUCTIONS
                }
            })
        elif method == "notifications/initialized":
            continue
        elif method == "ping":
            send_msg({"jsonrpc": "2.0", "id": req_id, "result": {}})
        elif method == "tools/list":
            send_msg({"jsonrpc": "2.0", "id": req_id, "result": {"tools": TOOLS}})
        elif method == "tools/call":
            tname = params.get("name")
            targs = params.get("arguments") or {}
            res = dispatch_tool(tname, targs)
            is_err = not bool(res.get("ok", False))
            send_msg({
                "jsonrpc": "2.0",
                "id": req_id,
                "result": {
                    "content": [{"type": "text", "text": json.dumps(res, ensure_ascii=False, indent=2)}],
                    "isError": is_err
                }
            })
        elif req_id is not None:
            send_msg({
                "jsonrpc": "2.0",
                "id": req_id,
                "error": {"code": -32601, "message": f"Method not found: {method}"}
            })


if __name__ == "__main__":
    main()

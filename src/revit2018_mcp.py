# -*- coding: utf-8 -*-
"""Zero-dependency stdio MCP Server v2.2 wrapping Revit2018Bridge (http://127.0.0.1:48884)."""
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


BASE_URL = (os.environ.get("REVIT_BRIDGE_URL") or "http://127.0.0.1:48884").rstrip("/")
LIBRARY_ROOT = _detect_library_root()
SERVER_INFO = {"name": "revit2018-bridge", "version": "2.2.0"}

TOOLS = [
    {
        "name": "revit_health",
        "description": "Check Revit 2018 Bridge connectivity, version, active document path, and active view.",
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
        "name": "revit_query_elements",
        "description": (
            "Query elements by optional level name and categories, returning IDs, types, exact bounding boxes (mm), "
            "wall endpoints/orientations, floor offsets/areas, and door/window/furniture coordinates, sill heights, and facing vectors."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "level": {"type": "string", "description": "Optional level name filter (e.g. 'F2'). Omit for all levels."},
                "categories": {
                    "type": "array",
                    "items": {
                        "type": "string",
                        "enum": ["Walls", "Floors", "Doors", "Windows", "Stairs", "Railings", "Roofs", "GenericModels", "FloorOpenings", "Furniture", "PlumbingFixtures", "LightingFixtures"]
                    },
                    "description": "Categories to query. Defaults to Walls, Floors, Doors, Windows, Railings, Furniture, PlumbingFixtures."
                }
            }
        }
    },
    {
        "name": "revit_search_library",
        "description": (
            "Search the local official Revit 2018 China .rfa family library on disk without touching Revit. "
            "Flags whether a sibling .txt type catalog exists (handled safely by revit_load_family)."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "keyword": {"type": "string", "description": "Substring keyword to match in relative path or filename (e.g. '双人床', '衣柜', '浴盆', '书柜', '座便器', '窗')."},
                "subfolder": {"type": "string", "description": "Optional subfolder filter under Libraries\\China (e.g. '建筑\\家具', '建筑\\卫生器具', '建筑\\照明设备')."},
                "only_3d": {"type": "boolean", "default": True, "description": "Skip 2D-only families when true."},
                "limit": {"type": "integer", "default": 25}
            },
            "required": ["keyword"]
        }
    },
    {
        "name": "revit_inspect_rfa",
        "description": (
            "Open any .rfa family file read-only inside Revit 2018 and inspect its category, FamilyPlacementType, "
            "every internal solid/extrusion's material and exact local mm bounding box, and all writable family parameters. "
            "ALWAYS call this before placing unfamiliar third-party/teammate .rfa files (catches dummy wall stubs and local facing direction!)."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "path": {"type": "string", "description": "Absolute Windows path to the .rfa file."}
            },
            "required": ["path"]
        }
    },
    {
        "name": "revit_load_family",
        "description": (
            "Safely load an .rfa family into the active document with IFailuresPreprocessor enabled (never hangs on warnings). "
            "Automatically handles sibling .txt type catalogs by loading a specific symbol_name (or the first row) via LoadFamilySymbol. "
            "Returns loaded symbol IDs and their writable Double/Integer parameters in mm."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "path": {"type": "string", "description": "Absolute Windows path to the .rfa file."},
                "symbol_name": {"type": "string", "description": "Optional specific type name to load when a .txt type catalog exists."},
                "overwrite": {"type": "boolean", "default": False}
            },
            "required": ["path"]
        }
    },
    {
        "name": "revit_place_furniture",
        "description": (
            "One-call parametric resize, placement, orientation, and exact 3D bounding-box wall snapping for furniture, plumbing, or lighting families. "
            "Duplicates symbol_id if new_type_name is given, sets params_mm, rotates to facing/rotate_deg, snaps bounding box edges (min_x/max_x/cx, min_y/max_y/cy) "
            "flush against exact room walls with 0.0 mm gap, and returns the verified final bbox."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "symbol_id": {"type": "integer", "description": "Existing FamilySymbol ElementId."},
                "level": {"type": "string", "default": "F2"},
                "new_type_name": {"type": "string", "description": "Optional new type name to duplicate from symbol_id."},
                "params_mm": {"type": "object", "description": "Map of type parameter name -> value in mm (e.g. {'宽度': 1850, '长度': 2000})."},
                "x_mm": {"type": "number", "default": 0},
                "y_mm": {"type": "number", "default": 0},
                "elevation_mm": {"type": "number", "default": 0, "description": "Height offset above level in mm (e.g. 500 for wall-mounted urinal, 580 for table lamp)."},
                "host_wall_id": {"type": "integer", "default": -1, "description": "Wall ElementId for OneLevelBasedHosted families (e.g. bathtub, wall-mounted urinal)."},
                "facing": {"type": "array", "items": {"type": "number"}, "description": "Target [dx, dy] facing vector for non-hosted families (e.g. [1, 0] East, [0, -1] South)."},
                "rotate_deg": {"type": "number", "default": 0, "description": "Additional Z-rotation in degrees after facing alignment."},
                "snap": {
                    "type": "object",
                    "description": "Exact mm bounding-box edge snap targets: min_x, max_x, cx, min_y, max_y, cy."
                }
            },
            "required": ["symbol_id"]
        }
    },
    {
        "name": "revit_cut_floor_opening",
        "description": (
            "Cut a rectangular opening in a floor slab and verify actual area_before_m2 vs area_after_m2. "
            "TIP: If opening edges lie on the floor's outer sketch boundary, extend those wall-side edges ~50mm into the surrounding wall thickness "
            "so Revit 2018 never collapses coincident boundary lines."
        ),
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
    {
        "name": "revit_exec",
        "description": (
            "Compile and execute C# 5 Revit 2018 API code on Revit's main thread with automatic IFailuresPreprocessor (zero modal dialog hangs!). "
            "Built-in helpers in scope: uiapp, uidoc, doc (use doc.Application, NOT app), args, MM(mm), ToMM(ft), PT(x,y,z), GetLevel(name), GetView(name, viewType), "
            "DupOrGet(baseId, newName), SetMM(elem, param, mm), SolidBBoxMM(elem), RotateToFacing(fi, tx, ty), RotateDeg(el, deg), "
            "SnapBox(el, minX, maxX, cx, minY, maxY, cy), FlipWallKeepHosted(wall), SafeLoadFamily(path, sym, overwrite) -> returns Family (NOT FamilySymbol; get first symbol via fam.GetFamilySymbolIds()), Log(msg). "
            "RULES: Use C# 5 / .NET 4.6 syntax only (string.Format instead of $\"...\", explicit null checks instead of ?., no Math.Hypot; use ViewFamily.ThreeDimensional, Blend.BottomOffset/TopOffset). "
            "CRITICAL GOTCHA: After SlabShapeEditor.Enable(), ALWAYS call doc.Regenerate() BEFORE iterating SlabShapeVertices (otherwise vertex list is empty!). "
            "Set transaction='auto' for mutations (auto-regenerates, swallows warnings into warnings[], auto-rolls back fatal errors into failure_errors[])."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "code": {"type": "string", "description": "C# 5 method body inside Run(uiapp, uidoc, doc, args)."},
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
    {
        "name": "revit_export_view",
        "description": (
            "Silently export one or multiple Revit 2018 views (FloorPlan, EngineeringPlan, ThreeD, Elevation, Section) to crisp white-background PNGs. "
            "TIP: Pass view_type='FloorPlan' for architectural plans (EngineeringPlan looks downward and hides bay windows above cut plane). "
            "Pass views=[{'view_name':'F2','view_type':'FloorPlan'}, '{3D}', '南立面'] with out_dir for one-call batch verification."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "view_name": {"type": "string"},
                "view_type": {"type": "string"},
                "view_id": {"type": "integer"},
                "out_path": {"type": "string"},
                "views": {"type": "array", "description": "Optional batch list of view names or {view_name, view_type, out_path} objects."},
                "out_dir": {"type": "string", "description": "Output directory when using batch views."},
                "width_px": {"type": "integer", "default": 1600}
            }
        }
    },
    {
        "name": "revit_switch_view",
        "description": "Switch the active view in Revit 2018 by view_name (and optional view_type such as 'FloorPlan' vs 'EngineeringPlan').",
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
            "properties": {
                "path": {"type": "string"}
            }
        }
    },
    {
        "name": "revit_audit_model",
        "description": (
            "One-call automated architectural QA sanity auditor for the active Revit 2018 model. "
            "Catches high-severity geometric defects before export: (1) floating furniture/fixtures with no supporting floor slab beneath; "
            "(2) indoor-only fixtures (beds, bathtubs, toilets, sofas) left outdoors/unroofed with no upper slab or roof cover; "
            "(3) columns or decorative columns piercing through upper-level balcony/floor slabs; "
            "(4) flat ramps/driveways (FloorType containing '坡道'/'Ramp') whose actual 3D Z-drop is < 50mm; "
            "(5) Elevation views whose Origin sits inside the building bounding box (slicing the building) or has Far Clipping active; "
            "(6) double-height windows/doors taller than their host wall."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "ramp_keyword": {"type": "string", "default": "坡道", "description": "Substring identifying ramp floor types to check for non-zero slope."}
            }
        }
    },
    {
        "name": "revit_fix_elevations",
        "description": (
            "Automatically verify and fix all 4 exterior Elevation views (南/北/东/西) so none sit inside the building or clip deep roofs/towers. "
            "Computes full building+site bounding box, recreates any elevation whose Origin is inside the building bounds at margin_mm outside, "
            "disables Far Clipping (VIEWER_BOUND_FAR_CLIPPING=0), sets DetailLevel=Fine & ShadingWithEdges, and optionally hides OST_Planting in orthographic elevations."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "margin_mm": {"type": "number", "default": 3000, "description": "Clearance outside building/site bounding box in mm."},
                "hide_planting": {"type": "boolean", "default": True, "description": "Hide OST_Planting in orthographic Elevation & Section views."}
            }
        }
    },
    {
        "name": "revit_create_sloped_ramp",
        "description": (
            "Create a verified multi-segment sloped concrete ramp/driveway (straight or 90-degree curved) connecting start_z_mm to end_z_mm relative to a reference level. "
            "Automatically handles Revit 2018's SlabShapeEditor.Enable() + doc.Regenerate() requirement and verifies actual 3D BoundingBox top-Z drop before returning."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "level": {"type": "string", "default": "GL", "description": "Reference level name (e.g. 'GL')."},
                "floor_type": {"type": "string", "default": "场地_车库坡道_250mm", "description": "Existing FloorType name."},
                "quads_mm": {
                    "type": "array",
                    "description": "Ordered list of quad objects: [{'pts': [[x0,y0],[x1,y1],[x2,y2],[x3,y3]], 'z_offsets': [z0,z1,z2,z3]}] in mm relative to level.",
                    "items": {"type": "object"}
                },
                "replace_existing_type": {"type": "boolean", "default": False, "description": "If true, delete existing floors matching floor_type first."}
            },
            "required": ["quads_mm"]
        }
    },
    {
        "name": "revit_resolve_arch_family",
        "description": (
            "Resolve and optionally load rich official Revit 2018 China architectural door/window/site families by semantic role "
            "(avoiding bare template flush doors & blank fixed windows!). Supported roles: "
            "'garage_shutter', 'casement_mul', 'combo_win_3x3', 'combo_win_3x2', 'combo_win_2x1', 'awning_high_win', "
            "'glass_double_door', 'sliding_glass_door', 'wood_panel_door', 'double_wood_door'. "
            "When load=true, safely loads the .rfa into the active doc and optionally duplicates a resized type (width_mm, height_mm)."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "role": {"type": "string", "description": "Semantic architectural family role (or custom Chinese keyword)."},
                "load": {"type": "boolean", "default": False, "description": "If true, load the resolved .rfa into the active Revit document."},
                "new_type_name": {"type": "string", "description": "Optional type name to duplicate after loading (e.g. 'C5_1500x2400')."},
                "width_mm": {"type": "number", "description": "Optional target width in mm for duplicated type."},
                "height_mm": {"type": "number", "description": "Optional target height in mm for duplicated type."}
            },
            "required": ["role"]
        }
    },
    {
        "name": "revit_create_asymmetric_wall_type",
        "description": (
            "Create a true compound WallType with structural core + exterior insulation/finish layer (e.g., 200mm core + 100mm exterior finish). "
            "When placed with LocationLine = CoreCenterline, the structural core stays centered on the grid while exterior finish sits exclusively outside "
            "(matching BIM Exam Table 1: '200厚居轴线中，外保温及装饰做法厚100' with 0mm outer dimension error)."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "name": {"type": "string", "description": "New WallType name (e.g. '地上外墙_200核心+100外保温')."},
                "core_thickness_mm": {"type": "number", "default": 200},
                "exterior_finish_mm": {"type": "number", "default": 100},
                "core_material": {"type": "string", "default": "加气混凝土砌块"},
                "exterior_material": {"type": "string", "default": "米黄色涂料"},
                "exterior_rgb": {"type": "array", "items": {"type": "integer"}, "description": "Optional [R, G, B] shading color for exterior finish."}
            },
            "required": ["name"]
        }
    },
    {
        "name": "revit_auto_annotate_plan",
        "description": (
            "Automatically add multi-tier exterior Grid Dimensions (bay-by-bay + overall span on South/North/West/East) "
            "and optionally tag all Doors & Windows on a FloorPlan view in one call."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "view_name": {"type": "string", "default": "F1", "description": "Target FloorPlan view name."},
                "add_grid_dimensions": {"type": "boolean", "default": True},
                "tag_doors": {"type": "boolean", "default": True},
                "tag_windows": {"type": "boolean", "default": True},
                "dim_offset_mm": {"type": "number", "default": 1800, "description": "Offset outside grid endpoints for first dimension line."}
            }
        }
    },
    {
        "name": "revit_create_topography_and_pad",
        "description": (
            "Create a native Revit TopographySurface (with grass/earth material) and optionally excavate a native BuildingPad "
            "(e.g., for B1 basement + sunken garage footprint) in one transaction."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "bounds_mm": {"type": "array", "items": {"type": "number"}, "description": "[minX, minY, maxX, maxY] in mm."},
                "elevation_mm": {"type": "number", "default": -1200, "description": "Ground elevation in mm (e.g. -1200 for GL)."},
                "material_name": {"type": "string", "default": "场地草坪"},
                "rgb": {"type": "array", "items": {"type": "integer"}, "description": "Optional [R, G, B] color."},
                "pad_level": {"type": "string", "description": "Optional Level name for BuildingPad excavation (e.g. 'B1')."},
                "pad_polygon_mm": {"type": "array", "description": "Optional list of [x, y] mm vertices for BuildingPad boundary."}
            },
            "required": ["bounds_mm"]
        }
    },
    {
        "name": "revit_inspect_rvt_readonly",
        "description": (
            "Crash-safe background read-only X-ray of any local .rvt file using doc.Application.OpenDocumentFile(path) + Close(false). "
            "Never opens UI tabs, never modifies the file, and never triggers multi-tab memory crashes."
        ),
        "inputSchema": {
            "type": "object",
            "properties": {
                "path": {"type": "string", "description": "Absolute Windows path to the .rvt file to inspect."}
            },
            "required": ["path"]
        }
    }
]


def call_bridge(route, payload=None, timeout=65):
    url = BASE_URL + route
    headers = {"Accept": "application/json"}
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


def dispatch_tool(name, args):
    args = args or {}
    if name == "revit_health":
        res = call_bridge("/health")
        res["bridge_url"] = BASE_URL
        res["library_root"] = LIBRARY_ROOT
        res["library_exists"] = os.path.isdir(LIBRARY_ROOT)
        return res
    if name == "revit_summary":
        return call_bridge("/summary")
    if name == "revit_open_document":
        return call_bridge("/open_doc", args, timeout=120)
    if name == "revit_query_elements":
        return call_bridge("/query_elements", args)
    if name == "revit_search_library":
        return search_library(args)
    if name == "revit_inspect_rfa":
        return call_bridge("/inspect_rfa", args)
    if name == "revit_load_family":
        return call_bridge("/load_family", args, timeout=90)
    if name == "revit_place_furniture":
        return call_bridge("/place_furniture", args)
    if name == "revit_cut_floor_opening":
        return call_bridge("/cut_floor_opening", args)
    if name == "revit_exec":
        t_s = max(65, int(args.get("timeout_ms", 60000)) // 1000 + 10)
        return call_bridge("/exec", args, timeout=t_s)
    if name == "revit_export_view":
        return call_bridge("/export_view", args, timeout=90)
    if name == "revit_switch_view":
        return call_bridge("/switch_view", args)
    if name == "revit_save":
        return call_bridge("/save", args, timeout=90)
    if name == "revit_audit_model":
        return audit_model(args)
    if name == "revit_fix_elevations":
        return fix_elevations(args)
    if name == "revit_create_sloped_ramp":
        return create_sloped_ramp(args)
    if name == "revit_resolve_arch_family":
        return resolve_arch_family(args)
    if name == "revit_create_asymmetric_wall_type":
        return create_asymmetric_wall_type(args)
    if name == "revit_auto_annotate_plan":
        return auto_annotate_plan(args)
    if name == "revit_create_topography_and_pad":
        return create_topography_and_pad(args)
    if name == "revit_inspect_rvt_readonly":
        return inspect_rvt_readonly(args)
    return {"ok": False, "error": f"Unknown tool: {name}"}


def audit_model(args):
    ramp_kw = (args.get("ramp_keyword") or "坡道").replace("\\", "\\\\").replace('"', '\\"')
    code = f'''
Func<double, double> toMm = ft => ft * 304.8;
string rampKw = "{ramp_kw}";

var floors = new FilteredElementCollector(doc).OfClass(typeof(Floor)).Cast<Floor>().ToList();
var roofs  = new FilteredElementCollector(doc).OfClass(typeof(RoofBase)).Cast<RoofBase>().ToList();
var walls  = new FilteredElementCollector(doc).OfClass(typeof(Wall)).Cast<Wall>().ToList();

// Compute building XY bounding box from non-site Walls
double bMinX = 1e9, bMaxX = -1e9, bMinY = 1e9, bMaxY = -1e9;
foreach (var w in walls) {{
    if (w.WallType.Name.Contains("挡土")) continue;
    BoundingBoxXYZ bb = w.get_BoundingBox(null);
    if (bb == null) continue;
    bMinX = Math.Min(bMinX, toMm(bb.Min.X)); bMaxX = Math.Max(bMaxX, toMm(bb.Max.X));
    bMinY = Math.Min(bMinY, toMm(bb.Min.Y)); bMaxY = Math.Max(bMaxY, toMm(bb.Max.Y));
}}

// Cache floor & roof bounding boxes
var floorBbs = new List<Tuple<Floor, BoundingBoxXYZ>>();
foreach (var f in floors) {{
    BoundingBoxXYZ bb = f.get_BoundingBox(null);
    if (bb != null) floorBbs.Add(Tuple.Create(f, bb));
}}
var roofBbs = new List<BoundingBoxXYZ>();
foreach (var r in roofs) {{
    BoundingBoxXYZ bb = r.get_BoundingBox(null);
    if (bb != null) roofBbs.Add(bb);
}}

var floatingFurn = new List<string>();
var unroofedIndoor = new List<string>();
var colSlabClash = new List<string>();
var flatRamps = new List<string>();
var badElevs = new List<string>();
var winWallIssues = new List<string>();

// 1 & 2. Furniture & Plumbing: check supporting floor directly below & roof/upper-floor cover above
var furns = new FilteredElementCollector(doc)
    .WherePasses(new ElementMulticategoryFilter(new BuiltInCategory[] {{ BuiltInCategory.OST_Furniture, BuiltInCategory.OST_PlumbingFixtures }}))
    .WhereElementIsNotElementType().Cast<FamilyInstance>().ToList();

foreach (var fi in furns) {{
    BoundingBoxXYZ bb = fi.get_BoundingBox(null);
    if (bb == null) continue;
    double cx = 0.5 * toMm(bb.Min.X + bb.Max.X);
    double cy = 0.5 * toMm(bb.Min.Y + bb.Max.Y);
    double zBot = toMm(bb.Min.Z);
    double zTop = toMm(bb.Max.Z);

    bool hasSupport = false;
    bool hasCover = false;
    foreach (var fb in floorBbs) {{
        double fx0 = toMm(fb.Item2.Min.X), fx1 = toMm(fb.Item2.Max.X);
        double fy0 = toMm(fb.Item2.Min.Y), fy1 = toMm(fb.Item2.Max.Y);
        double fzTop = toMm(fb.Item2.Max.Z), fzBot = toMm(fb.Item2.Min.Z);
        if (cx >= fx0 - 150 && cx <= fx1 + 150 && cy >= fy0 - 150 && cy <= fy1 + 150) {{
            if (Math.Abs(fzTop - zBot) <= 350) hasSupport = true;
            if (fzBot >= zTop + 400 && !fb.Item1.FloorType.Name.StartsWith("场地_")) hasCover = true;
        }}
    }}
    foreach (var rb in roofBbs) {{
        if (cx >= toMm(rb.Min.X) && cx <= toMm(rb.Max.X) && cy >= toMm(rb.Min.Y) && cy <= toMm(rb.Max.Y) && toMm(rb.Max.Z) >= zTop + 400) {{
            hasCover = true;
        }}
    }}
    string fname = fi.Symbol.FamilyName;
    if (!hasSupport) {{
        floatingFurn.Add(string.Format("Id={{0}} {{1}} at ({{2:F0}},{{3:F0}},Z={{4:F0}}) has NO supporting floor", fi.Id.IntegerValue, fname, cx, cy, zBot));
    }}
    bool isIndoorOnly = fname.Contains("床") || fname.Contains("浴缸") || fname.Contains("坐便") || fname.Contains("马桶") || fname.Contains("沙发");
    if (isIndoorOnly && !hasCover) {{
        unroofedIndoor.Add(string.Format("Id={{0}} {{1}} at ({{2:F0}},{{3:F0}},Z={{4:F0}}) has NO roof/slab cover above", fi.Id.IntegerValue, fname, cx, cy, zBot));
    }}
}}

// 3. Columns / Decorative Columns piercing upper floor/balcony slabs
var colElems = new FilteredElementCollector(doc)
    .WherePasses(new ElementMulticategoryFilter(new BuiltInCategory[] {{ BuiltInCategory.OST_Columns, BuiltInCategory.OST_StructuralColumns, BuiltInCategory.OST_GenericModel }}))
    .WhereElementIsNotElementType().Cast<FamilyInstance>()
    .Where(f => f.Category.Id.IntegerValue != (int)BuiltInCategory.OST_GenericModel || f.Symbol.FamilyName.Contains("柱")).ToList();

foreach (var col in colElems) {{
    BoundingBoxXYZ cbb = col.get_BoundingBox(null);
    if (cbb == null) continue;
    double cx = 0.5 * toMm(cbb.Min.X + cbb.Max.X);
    double cy = 0.5 * toMm(cbb.Min.Y + cbb.Max.Y);
    double cz0 = toMm(cbb.Min.Z), cz1 = toMm(cbb.Max.Z);
    foreach (var fb in floorBbs) {{
        string ftn = fb.Item1.FloorType.Name;
        if (ftn.StartsWith("场地_") || ftn.Contains("线脚")) continue;
        double fx0 = toMm(fb.Item2.Min.X), fx1 = toMm(fb.Item2.Max.X);
        double fy0 = toMm(fb.Item2.Min.Y), fy1 = toMm(fb.Item2.Max.Y);
        double fz0 = toMm(fb.Item2.Min.Z), fz1 = toMm(fb.Item2.Max.Z);
        // Only flag if column center is strictly INSIDE a balcony/slab above F1 (fz1 > 1000) AND column punches >200mm past slab top!
        if (fz1 > 1000 && cx > fx0 + 150 && cx < fx1 - 150 && cy > fy0 + 150 && cy < fy1 - 150 && cz0 < fz0 - 100 && cz1 > fz1 + 200) {{
            colSlabClash.Add(string.Format("Col Id={{0}} ({{1}}) at ({{2:F0}},{{3:F0}}) Z=[{{4:F0}}..{{5:F0}}] pierces Floor Id={{6}} Z=[{{7:F0}}..{{8:F0}}]",
                col.Id.IntegerValue, col.Symbol.FamilyName, cx, cy, cz0, cz1, fb.Item1.Id.IntegerValue, fz0, fz1));
        }}
    }}
}}

// 4. Flat ramp check
double rampMinTop = 1e9, rampMaxTop = -1e9;
int rampCnt = 0;
foreach (var fb in floorBbs) {{
    string ftn = fb.Item1.FloorType.Name;
    if (ftn.IndexOf(rampKw, StringComparison.OrdinalIgnoreCase) >= 0 || ftn.IndexOf("Ramp", StringComparison.OrdinalIgnoreCase) >= 0) {{
        rampCnt++;
        double zTop = toMm(fb.Item2.Max.Z);
        rampMinTop = Math.Min(rampMinTop, zTop);
        rampMaxTop = Math.Max(rampMaxTop, zTop);
    }}
}}
if (rampCnt > 0 && (rampMaxTop - rampMinTop) < 50.0) {{
    flatRamps.Add(string.Format("Found {{0}} ramp floor segments matching '{{1}}' but total Z drop is only {{2:F0}}mm (topZ={{3:F0}}..{{4:F0}}mm) - likely missing doc.Regenerate() after SlabShapeEditor.Enable()!",
        rampCnt, rampKw, rampMaxTop - rampMinTop, rampMinTop, rampMaxTop));
}}

// 5. Elevation views inside building bounds or Far Clipping active
foreach (View v in new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>()) {{
    if (v.IsTemplate || v.ViewType != ViewType.Elevation) continue;
    ViewSection vs = v as ViewSection;
    if (vs == null) continue;
    double ox = toMm(vs.Origin.X), oy = toMm(vs.Origin.Y);
    bool insideX = (Math.Abs(vs.ViewDirection.X) > 0.5) && (ox > bMinX - 100 && ox < bMaxX + 100);
    bool insideY = (Math.Abs(vs.ViewDirection.Y) > 0.5) && (oy > bMinY - 100 && oy < bMaxY + 100);
    if (insideX || insideY) {{
        badElevs.Add(string.Format("Elevation '{{0}}' (Id={{1}}) Origin=({{2:F0}},{{3:F0}}) lies INSIDE building bounds X=[{{4:F0}}..{{5:F0}}], Y=[{{6:F0}}..{{7:F0}}]",
            vs.Name, vs.Id.IntegerValue, ox, oy, bMinX, bMaxX, bMinY, bMaxY));
    }}
    Parameter fc = vs.get_Parameter(BuiltInParameter.VIEWER_BOUND_FAR_CLIPPING);
    if (fc != null && fc.AsInteger() != 0) {{
        badElevs.Add(string.Format("Elevation '{{0}}' (Id={{1}}) has Far Clipping enabled (may clip deep towers/roofs)", vs.Name, vs.Id.IntegerValue));
    }}
}}

// 6. Windows/Doors taller than host wall
var openings = new FilteredElementCollector(doc)
    .WherePasses(new ElementMulticategoryFilter(new BuiltInCategory[] {{ BuiltInCategory.OST_Windows, BuiltInCategory.OST_Doors }}))
    .WhereElementIsNotElementType().Cast<FamilyInstance>().ToList();
foreach (var op in openings) {{
    Wall hw = op.Host as Wall;
    if (hw == null) continue;
    BoundingBoxXYZ obb = op.get_BoundingBox(null);
    BoundingBoxXYZ wbb = hw.get_BoundingBox(null);
    if (obb == null || wbb == null) continue;
    if (toMm(obb.Max.Z) > toMm(wbb.Max.Z) + 150) {{
        winWallIssues.Add(string.Format("{{0}} Id={{1}} topZ={{2:F0}}mm exceeds host Wall Id={{3}} topZ={{4:F0}}mm",
            op.Symbol.FamilyName, op.Id.IntegerValue, toMm(obb.Max.Z), hw.Id.IntegerValue, toMm(wbb.Max.Z)));
    }}
}}

int totalIssues = floatingFurn.Count + unroofedIndoor.Count + colSlabClash.Count + flatRamps.Count + badElevs.Count + winWallIssues.Count;
return new Dictionary<string, object> {{
    {{ "passed", totalIssues == 0 }},
    {{ "total_issues", totalIssues }},
    {{ "ramp_summary", rampCnt > 0 ? string.Format("{{0}} segments, topZ={{1:F0}}mm..{{2:F0}}mm (drop={{3:F0}}mm)", rampCnt, rampMinTop, rampMaxTop, rampMaxTop - rampMinTop) : "none" }},
    {{ "floating_furniture", floatingFurn }},
    {{ "unroofed_indoor_fixtures", unroofedIndoor }},
    {{ "column_slab_penetrations", colSlabClash }},
    {{ "flat_ramps", flatRamps }},
    {{ "elevation_issues", badElevs }},
    {{ "window_wall_issues", winWallIssues }}
}};
'''
    return call_bridge("/exec", {"code": code, "transaction": "none"}, timeout=60)


def fix_elevations(args):
    margin_mm = float(args.get("margin_mm", 3000.0))
    hide_planting = "true" if args.get("hide_planting", True) else "false"
    code = f'''
Func<double, double> mm = v => v / 304.8;
Func<double, double> toMm = ft => ft * 304.8;
double margin = {margin_mm};
bool hidePlant = {hide_planting};

// Compute overall model bounding box (Walls + Floors)
double minX = 1e9, maxX = -1e9, minY = 1e9, maxY = -1e9;
foreach (Element e in new FilteredElementCollector(doc).WherePasses(new ElementMulticategoryFilter(new BuiltInCategory[] {{ BuiltInCategory.OST_Walls, BuiltInCategory.OST_Floors }})).WhereElementIsNotElementType()) {{
    BoundingBoxXYZ bb = e.get_BoundingBox(null);
    if (bb == null) continue;
    minX = Math.Min(minX, toMm(bb.Min.X)); maxX = Math.Max(maxX, toMm(bb.Max.X));
    minY = Math.Min(minY, toMm(bb.Min.Y)); maxY = Math.Max(maxY, toMm(bb.Max.Y));
}}
double midX = 0.5 * (minX + maxX), midY = 0.5 * (minY + maxY);
ViewFamilyType elevVft = new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType)).Cast<ViewFamilyType>().FirstOrDefault(v => v.ViewFamily == ViewFamily.Elevation);
ViewPlan refPlan = new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>().FirstOrDefault(v => !v.IsTemplate && (v.Name == "场地" || v.ViewType == ViewType.FloorPlan));
ElementId plantCat = new ElementId(BuiltInCategory.OST_Planting);

var fixedList = new List<string>();
var specs = new Tuple<string, double, double, double>[] {{
    Tuple.Create("北", midX, maxY + margin, Math.PI / 2.0),
    Tuple.Create("南", midX, minY - margin, -Math.PI / 2.0),
    Tuple.Create("东", maxX + margin, midY, 0.0),
    Tuple.Create("西", minX - margin, midY, Math.PI)
}};

foreach (var sp in specs) {{
    ViewSection cur = new FilteredElementCollector(doc).OfClass(typeof(ViewSection)).Cast<ViewSection>()
        .FirstOrDefault(v => !v.IsTemplate && v.ViewType == ViewType.Elevation && v.Name == sp.Item1);
    bool needRecreate = false;
    if (cur != null) {{
        double ox = toMm(cur.Origin.X), oy = toMm(cur.Origin.Y);
        if ((sp.Item1 == "北" && oy < maxY) || (sp.Item1 == "南" && oy > minY) || (sp.Item1 == "东" && ox < maxX) || (sp.Item1 == "西" && ox > minX)) {{
            needRecreate = true;
        }}
    }}
    if (needRecreate && elevVft != null && refPlan != null) {{
        ElementId oldId = cur.Id;
        cur.Name = sp.Item1 + "_old_tmp";
        ElevationMarker em = ElevationMarker.CreateElevationMarker(doc, elevVft.Id, new XYZ(mm(sp.Item2), mm(sp.Item3), 0), 100);
        ViewSection nv = em.CreateElevation(doc, refPlan.Id, 0);
        double curAng = Math.Atan2(nv.ViewDirection.Y, nv.ViewDirection.X);
        double rot = sp.Item4 - curAng;
        if (Math.Abs(rot) > 0.01) ElementTransformUtils.RotateElement(doc, em.Id, Line.CreateBound(new XYZ(mm(sp.Item2), mm(sp.Item3), 0), new XYZ(mm(sp.Item2), mm(sp.Item3), 10)), rot);
        nv.Name = sp.Item1;
        cur = nv;
        try {{ doc.Delete(oldId); }} catch {{}}
        fixedList.Add(sp.Item1 + "(recreated)");
    }}
    if (cur != null) {{
        cur.DetailLevel = ViewDetailLevel.Fine;
        cur.DisplayStyle = DisplayStyle.ShadingWithEdges;
        Parameter fc = cur.get_Parameter(BuiltInParameter.VIEWER_BOUND_FAR_CLIPPING);
        if (fc != null && !fc.IsReadOnly) fc.Set(0);
        try {{ cur.CropBoxActive = false; cur.CropBoxVisible = false; }} catch {{}}
        if (hidePlant) try {{ cur.SetCategoryHidden(plantCat, true); }} catch {{}}
    }}
}}
return new Dictionary<string, object> {{ {{ "bounds_mm", new double[] {{ minX, minY, maxX, maxY }} }}, {{ "recreated", fixedList }} }};
'''
    return call_bridge("/exec", {"code": code, "transaction": "auto", "transaction_name": "Fix Exterior Elevations"}, timeout=60)


def create_sloped_ramp(args):
    level_name = (args.get("level") or "GL").replace('"', '\\"')
    floor_type = (args.get("floor_type") or "场地_车库坡道_250mm").replace('"', '\\"')
    replace_existing = "true" if args.get("replace_existing_type", False) else "false"
    quads = args.get("quads_mm") or []
    quad_lines = []
    for q in quads:
        pts = q.get("pts") or []
        zs = q.get("z_offsets") or [0, 0, 0, 0]
        if len(pts) != 4 or len(zs) != 4:
            return {"ok": False, "error": "Each quad must have 4 pts and 4 z_offsets."}
        pts_cs = ",".join(f"new double[]{{{float(p[0])},{float(p[1])}}}" for p in pts)
        zs_cs = ",".join(f"{float(z)}" for z in zs)
        quad_lines.append(f"Tuple.Create(new List<double[]>{{{pts_cs}}}, new double[]{{{zs_cs}}})")
    quads_cs = ",\n".join(quad_lines)
    code = f'''
Func<double, double> mm = v => v / 304.8;
Func<double, double> toMm = ft => ft * 304.8;
Func<double, double, double> hypot = (dx, dy) => Math.Sqrt(dx * dx + dy * dy);

Level lv = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().FirstOrDefault(l => l.Name == "{level_name}");
if (lv == null) throw new Exception("Level not found: {level_name}");
FloorType ft = new FilteredElementCollector(doc).OfClass(typeof(FloorType)).Cast<FloorType>().FirstOrDefault(f => f.Name == "{floor_type}");
if (ft == null) throw new Exception("FloorType not found: {floor_type}");

if ({replace_existing}) {{
    var olds = new FilteredElementCollector(doc).OfClass(typeof(Floor)).Cast<Floor>().Where(f => f.FloorType.Name == "{floor_type}").Select(f => f.Id).ToList();
    foreach (var id in olds) doc.Delete(id);
    doc.Regenerate();
}}

var quads = new List<Tuple<List<double[]>, double[]>> {{
{quads_cs}
}};

var ids = new List<int>();
double minTop = 1e9, maxTop = -1e9;
foreach (var q in quads) {{
    CurveArray ca = new CurveArray();
    for (int i = 0; i < 4; i++) {{
        double[] a = q.Item1[i], b = q.Item1[(i + 1) % 4];
        ca.Append(Line.CreateBound(new XYZ(mm(a[0]), mm(a[1]), 0), new XYZ(mm(b[0]), mm(b[1]), 0)));
    }}
    Floor fl = doc.Create.NewFloor(ca, ft, lv, false);
    Parameter op = fl.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM);
    if (op != null && !op.IsReadOnly) op.Set(0.0);
    doc.Regenerate();
    SlabShapeEditor sse = fl.SlabShapeEditor;
    sse.Enable();
    doc.Regenerate(); // CRITICAL: populate vertices after Enable()
    foreach (SlabShapeVertex v in sse.SlabShapeVertices) {{
        double vx = toMm(v.Position.X), vy = toMm(v.Position.Y);
        int bi = 0; double bd = 1e12;
        for (int k = 0; k < 4; k++) {{
            double d = hypot(vx - q.Item1[k][0], vy - q.Item1[k][1]);
            if (d < bd) {{ bd = d; bi = k; }}
        }}
        sse.ModifySubElement(v, mm(q.Item2[bi]));
    }}
    doc.Regenerate();
    BoundingBoxXYZ bb = fl.get_BoundingBox(null);
    if (bb != null) {{
        minTop = Math.Min(minTop, toMm(bb.Max.Z));
        maxTop = Math.Max(maxTop, toMm(bb.Max.Z));
    }}
    ids.Add(fl.Id.IntegerValue);
}}
return new Dictionary<string, object> {{
    {{ "created_count", ids.Count }},
    {{ "floor_ids", ids }},
    {{ "min_seg_top_z_mm", Math.Round(minTop, 1) }},
    {{ "max_seg_top_z_mm", Math.Round(maxTop, 1) }},
    {{ "verified_z_drop_mm", Math.Round(maxTop - minTop, 1) }}
}};
'''
    return call_bridge("/exec", {"code": code, "transaction": "auto", "transaction_name": "Create Sloped Ramp"}, timeout=90)


ARCH_ROLE_PRESETS = {
    "garage_shutter":    (["卷帘门", "车库门"], "建筑\\门"),
    "casement_mul":      (["单扇平开窗2 - 带贴面", "单扇平开窗", "平开窗"], "建筑\\窗"),
    "combo_win_3x3":     (["组合窗 - 三层三列", "三层三列"], "建筑\\窗"),
    "combo_win_3x2":     (["组合窗 - 三层双列", "三层双列"], "建筑\\窗"),
    "combo_win_2x1":     (["组合窗 - 双层单列", "双层单列", "双层双列"], "建筑\\窗"),
    "awning_high_win":   (["上悬窗 - 带贴面", "上悬窗"], "建筑\\窗"),
    "glass_double_door": (["双面嵌板镶玻璃门 3 - 带亮窗", "双面嵌板镶玻璃门", "嵌板玻璃门"], "建筑\\门"),
    "sliding_glass_door":(["双扇推拉门6 - 带亮窗", "双扇推拉门", "推拉门"], "建筑\\门"),
    "wood_panel_door":   (["单嵌板木门 1", "单嵌板木门", "木门"], "建筑\\门"),
    "double_wood_door":  (["双面嵌板木门 2", "双面嵌板木门", "双扇木门"], "建筑\\门"),
}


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

    rfa_path = best["path"].replace("\\", "\\\\")
    new_type = (args.get("new_type_name") or "").replace('"', '\\"')
    w_mm = args.get("width_mm")
    h_mm = args.get("height_mm")
    set_w = f'SetMM(sym, "宽度", {float(w_mm)});' if w_mm is not None else ""
    set_h = f'SetMM(sym, "高度", {float(h_mm)});' if h_mm is not None else ""
    dup_cs = f'''
if (!string.IsNullOrEmpty("{new_type}")) {{
    FamilySymbol ex = new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>()
        .FirstOrDefault(s => s.FamilyName == fam.Name && s.Name == "{new_type}");
    sym = ex ?? (sym.Duplicate("{new_type}") as FamilySymbol);
}}
''' if new_type else ""
    code = f'''
Family fam = SafeLoadFamily("{rfa_path}", null, false);
if (fam == null) throw new Exception("Failed to load family: {rfa_path}");
FamilySymbol sym = null;
foreach (ElementId sid in fam.GetFamilySymbolIds()) {{
    sym = doc.GetElement(sid) as FamilySymbol;
    if (sym != null) break;
}}
if (sym == null) throw new Exception("No symbol found in family: " + fam.Name);
{dup_cs}
{set_w}
{set_h}
if (!sym.IsActive) sym.Activate();
return new Dictionary<string, object> {{
    {{ "family_name", fam.Name }},
    {{ "symbol_name", sym.Name }},
    {{ "symbol_id", sym.Id.IntegerValue }},
    {{ "rfa_path", "{rfa_path}" }}
}};
'''
    loaded = call_bridge("/exec", {"code": code, "transaction": "auto", "transaction_name": "Load Arch Family"}, timeout=90)
    if loaded.get("ok"):
        loaded["resolved"] = best
    return loaded


def create_asymmetric_wall_type(args):
    name = (args.get("name") or "地上外墙_200核心+100外保温").replace('"', '\\"')
    core_mm = float(args.get("core_thickness_mm", 200.0))
    ext_mm = float(args.get("exterior_finish_mm", 100.0))
    core_mat = (args.get("core_material") or "加气混凝土砌块").replace('"', '\\"')
    ext_mat = (args.get("exterior_material") or "米黄色涂料").replace('"', '\\"')
    rgb = args.get("exterior_rgb") or [235, 220, 185]
    code = f'''
Func<double, double> mm = v => v / 304.8;
Func<string, byte, byte, byte, Material> getMat = (mn, r, g, b) => {{
    Material m = new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>().FirstOrDefault(x => x.Name == mn);
    if (m == null) m = doc.GetElement(Material.Create(doc, mn)) as Material;
    m.Color = new Color(r, g, b);
    m.UseRenderAppearanceForShading = false;
    return m;
}};
Material mCore = getMat("{core_mat}", 190, 190, 186);
Material mExt  = getMat("{ext_mat}", {int(rgb[0])}, {int(rgb[1])}, {int(rgb[2])});

WallType wt = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>()
    .FirstOrDefault(w => w.Name == "{name}");
if (wt == null) {{
    WallType baseWt = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>()
        .First(w => w.Kind == WallKind.Basic && w.GetCompoundStructure() != null);
    wt = baseWt.Duplicate("{name}") as WallType;
}}
var layers = new List<CompoundStructureLayer> {{
    new CompoundStructureLayer(mm({ext_mm}), MaterialFunctionAssignment.Finish1, mExt.Id),
    new CompoundStructureLayer(mm({core_mm}), MaterialFunctionAssignment.Structure, mCore.Id)
}};
CompoundStructure cs = CompoundStructure.CreateSimpleCompoundStructure(layers);
// Exterior Finish1 = index 0 (outside core); Structural Core = index 1 (inside core boundary!)
cs.SetNumberOfShellLayers(ShellLayerType.Exterior, 1);
cs.SetNumberOfShellLayers(ShellLayerType.Interior, 0);
wt.SetCompoundStructure(cs);
return new Dictionary<string, object> {{
    {{ "wall_type_id", wt.Id.IntegerValue }},
    {{ "name", wt.Name }},
    {{ "total_width_mm", Math.Round(wt.Width * 304.8, 1) }},
    {{ "core_mm", {core_mm} }},
    {{ "exterior_finish_mm", {ext_mm} }},
    {{ "tip", "Place with WALL_KEY_REF_PARAM = WallLocationLine.CoreCenterline so core centers on grid and exterior finish extends outward." }}
}};
'''
    return call_bridge("/exec", {"code": code, "transaction": "auto", "transaction_name": "Create Asymmetric WallType"}, timeout=60)


def auto_annotate_plan(args):
    view_name = (args.get("view_name") or "F1").replace('"', '\\"')
    do_dims = "true" if args.get("add_grid_dimensions", True) else "false"
    do_doors = "true" if args.get("tag_doors", True) else "false"
    do_wins = "true" if args.get("tag_windows", True) else "false"
    off_mm = float(args.get("dim_offset_mm", 1800.0))
    code = f'''
Func<double, double> mm = v => v / 304.8;
ViewPlan vp = new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
    .FirstOrDefault(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan && v.Name == "{view_name}");
if (vp == null) throw new Exception("FloorPlan view not found: {view_name}");

int dimsCreated = 0, tagsCreated = 0;

if ({do_dims}) {{
    var grids = new FilteredElementCollector(doc).OfClass(typeof(Grid)).Cast<Grid>().ToList();
    var vGrids = new List<Grid>(); // vertical (X-constant)
    var hGrids = new List<Grid>(); // horizontal (Y-constant)
    double minX = 1e9, maxX = -1e9, minY = 1e9, maxY = -1e9;
    foreach (var g in grids) {{
        Line ln = g.Curve as Line;
        if (ln == null) continue;
        XYZ d = ln.Direction;
        XYZ p0 = ln.GetEndPoint(0), p1 = ln.GetEndPoint(1);
        minX = Math.Min(minX, Math.Min(p0.X, p1.X)); maxX = Math.Max(maxX, Math.Max(p0.X, p1.X));
        minY = Math.Min(minY, Math.Min(p0.Y, p1.Y)); maxY = Math.Max(maxY, Math.Max(p0.Y, p1.Y));
        if (Math.Abs(d.Y) > Math.Abs(d.X)) vGrids.Add(g);
        else hGrids.Add(g);
    }}
    vGrids = vGrids.OrderBy(g => g.Curve.GetEndPoint(0).X).ToList();
    hGrids = hGrids.OrderBy(g => g.Curve.GetEndPoint(0).Y).ToList();

    Action<List<Grid>, Line> addDimLine = (gList, dimLn) => {{
        if (gList.Count < 2) return;
        ReferenceArray ra = new ReferenceArray();
        foreach (var g in gList) ra.Append(new Reference(g));
        try {{ doc.Create.NewDimension(vp, dimLn, ra); dimsCreated++; }} catch {{}}
    }};

    double o1 = mm({off_mm});
    double o2 = mm({off_mm} + 900.0);
    if (vGrids.Count >= 2) {{
        // South bay-by-bay + total
        addDimLine(vGrids, Line.CreateBound(new XYZ(minX, minY + o1, 0), new XYZ(maxX, minY + o1, 0)));
        addDimLine(new List<Grid> {{ vGrids.First(), vGrids.Last() }}, Line.CreateBound(new XYZ(minX, minY + o2 * 0.4, 0), new XYZ(maxX, minY + o2 * 0.4, 0)));
        // North bay-by-bay
        addDimLine(vGrids, Line.CreateBound(new XYZ(minX, maxY - o1, 0), new XYZ(maxX, maxY - o1, 0)));
    }}
    if (hGrids.Count >= 2) {{
        // West bay-by-bay + total
        addDimLine(hGrids, Line.CreateBound(new XYZ(minX + o1, minY, 0), new XYZ(minX + o1, maxY, 0)));
        addDimLine(new List<Grid> {{ hGrids.First(), hGrids.Last() }}, Line.CreateBound(new XYZ(minX + o2 * 0.4, minY, 0), new XYZ(minX + o2 * 0.4, maxY, 0)));
        // East bay-by-bay
        addDimLine(hGrids, Line.CreateBound(new XYZ(maxX - o1, minY, 0), new XYZ(maxX - o1, maxY, 0)));
    }}
}}

Action<BuiltInCategory> tagCat = (bic) => {{
    var elems = new FilteredElementCollector(doc, vp.Id).OfCategory(bic).WhereElementIsNotElementType().ToList();
    foreach (var el in elems) {{
        LocationPoint lp = el.Location as LocationPoint;
        if (lp == null) continue;
        try {{
            IndependentTag.Create(doc, vp.Id, new Reference(el), false, TagMode.TM_ADDBY_CATEGORY, TagOrientation.Horizontal, lp.Point);
            tagsCreated++;
        }} catch {{}}
    }}
}};
if ({do_doors}) tagCat(BuiltInCategory.OST_Doors);
if ({do_wins}) tagCat(BuiltInCategory.OST_Windows);

return new Dictionary<string, object> {{ {{ "view", vp.Name }}, {{ "dimensions_created", dimsCreated }}, {{ "tags_created", tagsCreated }} }};
'''
    return call_bridge("/exec", {"code": code, "transaction": "auto", "transaction_name": "Auto Annotate FloorPlan"}, timeout=60)


def create_topography_and_pad(args):
    b = args.get("bounds_mm") or [-15000, -15000, 30000, 25000]
    if len(b) != 4:
        return {"ok": False, "error": "bounds_mm must be [minX, minY, maxX, maxY]"}
    elev_mm = float(args.get("elevation_mm", -1200.0))
    mat_name = (args.get("material_name") or "场地草坪").replace('"', '\\"')
    rgb = args.get("rgb") or [112, 158, 86]
    pad_lv = (args.get("pad_level") or "").replace('"', '\\"')
    pad_poly = args.get("pad_polygon_mm") or []
    pad_pts_cs = ",".join(f"new XYZ(mm({float(p[0])}), mm({float(p[1])}), 0)" for p in pad_poly)
    code = f'''
Func<double, double> mm = v => v / 304.8;
Material mat = new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>().FirstOrDefault(m => m.Name == "{mat_name}");
if (mat == null) mat = doc.GetElement(Material.Create(doc, "{mat_name}")) as Material;
mat.Color = new Color({int(rgb[0])}, {int(rgb[1])}, {int(rgb[2])});
mat.UseRenderAppearanceForShading = false;

double z = mm({elev_mm});
var pts = new List<XYZ> {{
    new XYZ(mm({float(b[0])}), mm({float(b[1])}), z),
    new XYZ(mm({float(b[2])}), mm({float(b[1])}), z),
    new XYZ(mm({float(b[2])}), mm({float(b[3])}), z),
    new XYZ(mm({float(b[0])}), mm({float(b[3])}), z)
}};
var topo = Autodesk.Revit.DB.Architecture.TopographySurface.Create(doc, pts);
topo.MaterialId = mat.Id;

int padId = -1;
var padPts = new List<XYZ> {{ {pad_pts_cs} }};
if (!string.IsNullOrEmpty("{pad_lv}") && padPts.Count >= 3) {{
    Level lvPad = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().FirstOrDefault(l => l.Name == "{pad_lv}");
    BuildingPadType padType = new FilteredElementCollector(doc).OfClass(typeof(BuildingPadType)).Cast<BuildingPadType>().FirstOrDefault();
    if (lvPad != null && padType != null) {{
        CurveLoop cl = new CurveLoop();
        for (int i = 0; i < padPts.Count; i++) {{
            cl.Append(Line.CreateBound(padPts[i], padPts[(i + 1) % padPts.Count]));
        }}
        var pad = Autodesk.Revit.DB.Architecture.BuildingPad.Create(doc, padType.Id, lvPad.Id, new List<CurveLoop> {{ cl }});
        padId = pad.Id.IntegerValue;
    }}
}}
return new Dictionary<string, object> {{
    {{ "topography_id", topo.Id.IntegerValue }},
    {{ "building_pad_id", padId }},
    {{ "elevation_mm", {elev_mm} }}
}};
'''
    return call_bridge("/exec", {"code": code, "transaction": "auto", "transaction_name": "Create Topography and BuildingPad"}, timeout=60)


def inspect_rvt_readonly(args):
    path = (args.get("path") or "").replace("\\", "\\\\").replace('"', '\\"')
    if not path:
        return {"ok": False, "error": "path is required"}
    code = f'''
Func<double, double> toMm = ft => ft * 304.8;
string p = "{path}";
if (!System.IO.File.Exists(p)) throw new Exception("File not found: " + p);
Document bg = doc.Application.OpenDocumentFile(p);
try {{
    var levels = new FilteredElementCollector(bg).OfClass(typeof(Level)).Cast<Level>()
        .OrderBy(l => l.Elevation).Select(l => l.Name + "=" + Math.Round(toMm(l.Elevation))).ToList();
    BuiltInCategory[] cats = new BuiltInCategory[] {{
        BuiltInCategory.OST_Walls, BuiltInCategory.OST_Floors, BuiltInCategory.OST_Roofs,
        BuiltInCategory.OST_Doors, BuiltInCategory.OST_Windows, BuiltInCategory.OST_Stairs,
        BuiltInCategory.OST_StairsRailing, BuiltInCategory.OST_Ramps, BuiltInCategory.OST_GenericModel,
        BuiltInCategory.OST_Furniture, BuiltInCategory.OST_PlumbingFixtures, BuiltInCategory.OST_Planting,
        BuiltInCategory.OST_Topography, BuiltInCategory.OST_BuildingPad, BuiltInCategory.OST_Dimensions, BuiltInCategory.OST_Sheets
    }};
    var counts = new Dictionary<string, int>();
    foreach (var c in cats) {{
        int n = new FilteredElementCollector(bg).OfCategory(c).WhereElementIsNotElementType().GetElementCount();
        if (n > 0) counts[c.ToString().Replace("OST_", "")] = n;
    }}
    var fams = new FilteredElementCollector(bg).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>()
        .Where(fi => fi.Category != null && fi.Category.CategoryType == CategoryType.Model)
        .GroupBy(fi => fi.Category.Name + "::" + fi.Symbol.FamilyName)
        .Select(g => g.Key + " x" + g.Count()).OrderBy(x => x).Take(50).ToList();
    return new Dictionary<string, object> {{
        {{ "title", bg.Title }},
        {{ "levels", levels }},
        {{ "counts", counts }},
        {{ "families", fams }}
    }};
}} finally {{
    bg.Close(false);
}}
'''
    return call_bridge("/exec", {"code": code, "transaction": "none"}, timeout=120)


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
                    "serverInfo": SERVER_INFO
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

# -*- coding: utf-8 -*-
"""Zero-dependency stdio MCP Server v5.2.3 wrapping Revit2018Bridge (http://127.0.0.1:48884)."""
import argparse
import base64
import difflib
import json
import math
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
    local_app = (os.environ.get("LOCALAPPDATA") or "").strip()
    if not local_app and os.name == "nt":
        home = os.path.expanduser("~")
        if home and home != "~":
            local_app = os.path.join(home, "AppData", "Local")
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
SERVER_INFO = {"name": "revit2018-bridge", "version": "5.2.3"}

MCP_INSTRUCTIONS = (
    "Revit 2018 Bridge v5.2 Engineering Rules (52 Native Tools, Compact JSON, Auto Failure Shield):\n"
    "1. START & WORKFLOW: Call revit_health() first (if has_document=false, call revit_new_document()). "
    "For full buildings, BIM exams, CAD-to-BIM, RC frames, or custom families, call revit_get_workflow(scene=...) first for the stage checklist instead of guessing.\n"
    "2. NO FAKE GENERIC MODELS: NEVER fake Doors, Windows, Stairs, Columns, Beams, Foundations, Rebar, Railings, Steps, or Trees with OST_GenericModel or DirectShape! "
    "Use native tools: standard doors/windows -> revit_resolve_arch_family(load=true); custom 3-sided/rect bay or arched windows -> revit_create_custom_window_rfa (true OST_Windows!); "
    "2-flight stairs -> revit_create_stair(mode='u_shaped'|'l_shaped'); granular edits -> revit_set_parameters / revit_delete_elements.\n"
    "3. UNITS & C# 5 SAFETY: All JSON tools use mm. Only use revit_exec as last resort: Revit internal unit is FEET (always call MM(mm)), C# 5 only (no $\"...\", no ?., use Plane.CreateByNormalAndOrigin, CreateFamilyDoc, StartSafeTx).\n"
    "4. ANTI-LAZY FINISH GATE: Do NOT stop halfway or leave empty schedules/sheets. Before reporting done, run in order: "
    "revit_fix_elevations() -> revit_auto_annotate_plan() -> revit_clash_check() + revit_audit_model() until passed=true -> revit_export_view() and verify images."
)

WORKFLOW_PROMPTS = {
    "bim_exam": {
        "description": "全国 BIM 等级考试 / 别墅建筑全流程（4 阶段打卡 + 门窗/楼梯/飘窗红线 + 终检清单）",
        "text": (
            "【BIM 建筑/别墅全流程标准作业卡 (v5.2)】\n"
            "Stage 1 基准与体量：\n"
            "- 调用 revit_health()；若 has_document=false 调 revit_new_document()。\n"
            "- revit_create_levels_grids(cleanup_default_levels=true) 一次建齐全部标高与 X/Y 轴网。\n"
            "- revit_create_walls 建外墙与内隔墙（外墙需保温偏心时用 revit_create_asymmetric_wall_type + CoreCenterline）。\n"
            "- revit_create_floor 建各层楼板（指定 thickness_mm 自动改复合层厚，勿手写默认厚度参数；含楼梯间时传 openings_mm 或后用 revit_cut_floor_opening）。\n"
            "Stage 2 门窗、楼梯、屋顶与自定义族（3-5 分钟红线）：\n"
            "- 标准门窗：严禁使用公制常规模型冒充！一律用 revit_resolve_arch_family(role=..., load=true, width_mm=..., height_mm=..., type_mark='M1'/'C1')。\n"
            "- 异形飘窗/三面飘窗/拱窗（如 C5）：直接调 revit_create_custom_window_rfa(style='bay_3sided'|'bay_rect'|'arched', type_mark='C5')，一键生成真 OST_Windows 族并自动切墙进门窗表！\n"
            "- 放置门窗用 revit_place_openings（保持 auto_orient_exterior=true 自动外翻飘窗）。\n"
            "- 双跑/转折楼梯：直接用 revit_create_stair(mode='u_shaped'|'l_shaped') 生成真原生 Stairs，再配 revit_create_railing(stair_id=...)。\n"
            "- 外部门廊/雨棚等 .rfa：先 revit_inspect_rfa 看原点偏移，再用 revit_place_furniture/revit_align_element(snap={...}) 0mm 贴墙贴地。\n"
            "- 屋顶用 revit_create_roof（level 传纯名称如 '檐口'），室外踏步用 revit_create_steps，绿化用 revit_place_trees。\n"
            "Stage 3 房间、剖面、明细表与布图：\n"
            "- revit_create_rooms(level=..., auto_detect=true)（若失败查看返回的 available_closed_circuits_mm 核查墙体闭合）。\n"
            "- revit_create_section 切出 1-1 剖面图；revit_create_schedule(delete_if_empty=true) 建门/窗/房间明细表并核对 is_empty=false。\n"
            "- revit_create_sheet(replace_existing=true, steal_viewports=true, titleblock_params={...}) 套图框、填图签、避免编号变 -2。\n"
            "Stage 4 强制终检（不可偷懒跳过）：\n"
            "- revit_fix_elevations() -> revit_auto_annotate_plan(view_name=...) -> revit_clash_check() + revit_audit_model() 全部修到 passed=true -> revit_export_view(return_image=true) 视觉复核 -> revit_save()。"
        ),
    },
    "cad_to_bim": {
        "description": "CAD (.dwg/.dxf) 智能双墙合并与矩形柱识别翻模流程",
        "text": (
            "【CAD 智能翻模标准作业卡 (v5.2)】\n"
            "1. 调用 revit_read_linked_cad(dwg_path=..., level='1F', summary_only=true, auto_recognize=true)，一次提取 suggested_x_grids_mm/suggested_y_grids_mm、detected_walls（已合并双墙线为中心线+墙厚）与 detected_columns（闭合矩形柱中心+截面）。\n"
            "2. 如图层名非标准，按返回的 layers_summary 再带 layer_filter 精准过滤一次。\n"
            "3. 依次调用 revit_create_levels_grids -> revit_create_columns(structural=true) -> revit_create_walls -> revit_create_floor 完成主体翻模。\n"
            "4. 载入真实门窗族（revit_resolve_arch_family）并用 revit_place_openings 布置。\n"
            "5. 运行 revit_clash_check() + revit_audit_model() + revit_auto_annotate_plan() 验收并导出视图。"
        ),
    },
    "rc_frame": {
        "description": "土木多层框架结构 + 16G101 平法真三维配筋 + Excel 工程量表流程",
        "text": (
            "【土木框架结构 + 16G101 配筋标准作业卡 (v5.2)】\n"
            "1. revit_create_levels_grids(cleanup_default_levels=true) 一次建齐基础顶、1F~NF 及屋面标高与柱网。\n"
            "2. 首层+标准层(2F)：revit_create_columns(structural=true) -> revit_create_foundations(auto_under_columns=true) -> revit_create_beams -> revit_create_floor(structural=true, openings_mm=[...]) -> 墙体/门窗/revit_create_stair(mode='u_shaped')。\n"
            "3. 先对 2F 跑 revit_clash_check() 确认零碰撞，再用 revit_copy_level_elements(source_level='2F', target_levels=['3F',...]) 整层复制。\n"
            "4. 16G101 平法真三维配筋：按类别调 revit_create_rebar(target_category='columns'|'beams'|'foundations'|'floors', pingfa=..., show_solid_in_3d=true)（可先 dry_run=true 预览解析）。\n"
            "5. 随时用 revit_spatial_summary() 核查全楼拓扑；最后跑 revit_clash_check() + revit_audit_model() + revit_export_bom_csv() 导出含精确三维钢筋重量的 Excel CSV。"
        ),
    },
    "custom_family": {
        "description": "自定义可载入族 3-5 分钟速建规范（防英尺单位错与模态卡死）",
        "text": (
            "【自定义可载入族 3-5 分钟速建红线 (v5.2)】\n"
            "1. 能用原生工具绝不手写 revit_exec：\n"
            "   - 任何自定义窗/飘窗/拱窗 -> 直接调 revit_create_custom_window_rfa（自动用公制窗.rft，真 OST_Windows，进门窗明细表，10 秒搞定）。\n"
            "   - 常规门窗/柱/梁/基础/树 -> 直接调 revit_resolve_arch_family(load=true)。\n"
            "2. 仅非标装饰件（门头/雨棚/雕塑等）才用 revit_exec：\n"
            "   - 必须调用 CreateFamilyDoc('generic'|'window'|'door') 打开样板，禁止把门窗做成公制常规模型。\n"
            "   - 所有坐标与拉伸深度必须包 MM(mm)（Revit 内部单位是英尺，裸传毫米会放大 304.8 倍！）。\n"
            "   - 事务必须用 BridgeFailurePreprocessor / StartSafeTx（v5.2 已内置全局 FailuresProcessing 防弹窗护盾，但草图约束过约束仍应避免，直接用参数驱动拉伸端点而非堆砌复杂草图约束）。\n"
            "   - C# 5 语法限制：禁止 $\"...\"（用 string.Format）、禁止 ?.、禁止表达式体 =>；用 Plane.CreateByNormalAndOrigin(normal, origin)、Element.get_BoundingBox(null)。\n"
            "   - 一次事务完成全部几何创建、SaveAs 并 Close(false)，避免反复试错空转；载入后用 revit_inspect_rfa 验证包围盒尺寸（毫米）无误再放置。"
        ),
    },
}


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
    # --- 1. Connectivity, Workflow, Discovery & Safe Multi-File Inspection ---
    {
        "name": "revit_health",
        "description": "Check Revit 2018 Bridge connectivity, auth, DLL/MCP version match, active document/view, and library root.",
        "inputSchema": {"type": "object", "properties": {}}
    },
    {
        "name": "revit_get_workflow",
        "description": "Fetch compact stage-by-stage modeling checklist & redlines for complex tasks ('bim_exam', 'cad_to_bim', 'rc_frame', 'custom_family').",
        "inputSchema": {
            "type": "object",
            "properties": {
                "scene": {"type": "string", "enum": ["bim_exam", "cad_to_bim", "rc_frame", "custom_family"]}
            },
            "required": ["scene"]
        }
    },
    {
        "name": "revit_summary",
        "description": "Read-only summary of active document: levels (mm), grids (mm), views, and category counts.",
        "inputSchema": {"type": "object", "properties": {}}
    },
    {
        "name": "revit_spatial_summary",
        "description": "Compact multi-story topological digest (<1k tokens): story heights, grid spans, per-floor counts, and missing-member flags.",
        "inputSchema": {"type": "object", "properties": {}}
    },
    {
        "name": "revit_new_document",
        "description": "Create, save, and activate a new .rvt project from a Revit 2018 .rte template (works from Start Page).",
        "inputSchema": {
            "type": "object",
            "properties": {
                "path": {"type": "string", "description": "Target .rvt path (defaults to Desktop)."},
                "template_path": {"type": "string", "description": "Optional .rte path (auto-detects DefaultCHSCHS.rte)."},
                "overwrite": {"type": "boolean", "default": True}
            }
        }
    },
    {
        "name": "revit_open_document",
        "description": "Open and activate a local .rvt project file inside running Revit 2018.",
        "inputSchema": {
            "type": "object",
            "properties": {"path": {"type": "string"}},
            "required": ["path"]
        }
    },
    {
        "name": "revit_inspect_rvt_readonly",
        "description": "Background read-only X-ray of any local .rvt without opening UI tabs or modifying it.",
        "inputSchema": {
            "type": "object",
            "properties": {"path": {"type": "string"}},
            "required": ["path"]
        }
    },
    {
        "name": "revit_read_linked_cad",
        "description": "Link .dwg/.dxf and auto-extract grids, merged double-line wall centerlines (detected_walls), and rectangular column boxes (detected_columns).",
        "inputSchema": {
            "type": "object",
            "properties": {
                "dwg_path": {"type": "string"},
                "cad_id": {"type": "integer"},
                "level": {"type": "string"},
                "import_unit": {"type": "string", "enum": ["auto", "mm", "cm", "m", "in", "ft"], "default": "auto"},
                "layer_filter": {"type": "array", "items": {"type": "string"}},
                "auto_recognize": {"type": "boolean", "default": True},
                "detect_walls": {"type": "boolean", "default": True},
                "detect_columns": {"type": "boolean", "default": True},
                "min_wall_thickness_mm": {"type": "number", "default": 90},
                "max_wall_thickness_mm": {"type": "number", "default": 400},
                "min_wall_length_mm": {"type": "number", "default": 300},
                "min_col_size_mm": {"type": "number", "default": 180},
                "max_col_size_mm": {"type": "number", "default": 1500},
                "min_length_mm": {"type": "number", "default": 100},
                "max_segments": {"type": "integer", "default": 800},
                "summary_only": {"type": "boolean", "default": False}
            }
        }
    },
    {
        "name": "revit_query_elements",
        "description": "Query elements by optional level & categories, returning IDs, types, bboxes (mm), endpoints, areas, and orientations.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "level": {"type": "string"},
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

    # --- 2. Pure-JSON Modeling Building Blocks (all lengths in mm) ---
    {
        "name": "revit_create_levels_grids",
        "description": "Batch-create/update Levels (with FloorPlans) and X/Y Grids in mm. Pass cleanup_default_levels=true on new projects.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "levels": {
                    "type": "array",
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
                    "items": {
                        "type": "object",
                        "properties": {"name": {"type": "string"}, "x_mm": {"type": "number"}},
                        "required": ["name", "x_mm"]
                    }
                },
                "y_grids": {
                    "type": "array",
                    "items": {
                        "type": "object",
                        "properties": {"name": {"type": "string"}, "y_mm": {"type": "number"}},
                        "required": ["name", "y_mm"]
                    }
                },
                "grid_extension_mm": {"type": "number", "default": 3000},
                "cleanup_default_levels": {"type": "boolean", "default": False},
                "delete_empty_default_views": {"type": "boolean", "default": False, "description": "Opt-in: allow cleanup_default_levels to also cascade-delete empty unannotated default plan views (标高 1 / Level 1)."},
                "update_existing_levels": {"type": "boolean", "default": False},
                "update_existing_grids": {"type": "boolean", "default": False},
                "stretch_existing_grids": {"type": "boolean", "default": False},
                "stretch_level_datums": {"type": "boolean", "default": False},
                "create_plans_for_existing": {"type": "boolean", "default": False},
                "allow_partial": {"type": "boolean", "default": False},
                "batch_id": {"type": "string"}
            }
        }
    },
    {
        "name": "revit_create_walls",
        "description": "Batch-create straight/curved Basic Walls or Curtain Walls ('店面'/'幕墙') in mm.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "walls": {
                    "type": "array",
                    "items": {
                        "type": "object",
                        "properties": {
                            "p0": {"type": "array", "items": {"type": "number"}},
                            "p1": {"type": "array", "items": {"type": "number"}},
                            "mid": {"type": "array", "items": {"type": "number"}},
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
                "allow_partial": {"type": "boolean", "default": False},
                "batch_id": {"type": "string"}
            },
            "required": ["walls"]
        }
    },
    {
        "name": "revit_create_floor",
        "description": "Create or replace (replace_floor_id) a native Floor at exact level+offset_mm, with optional CompoundStructure thickness_mm and inline stairwell openings_mm. Returns verified z_range_mm.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "points_mm": {"type": "array", "items": {"type": "array", "items": {"type": "number"}}},
                "replace_floor_id": {"type": "integer"},
                "openings_mm": {
                    "type": "array",
                    "items": {
                        "oneOf": [
                            {
                                "type": "object",
                                "properties": {
                                    "min_x_mm": {"type": "number"},
                                    "max_x_mm": {"type": "number"},
                                    "min_y_mm": {"type": "number"},
                                    "max_y_mm": {"type": "number"}
                                },
                                "required": ["min_x_mm", "max_x_mm", "min_y_mm", "max_y_mm"]
                            },
                            {"type": "array", "items": {"type": "array", "items": {"type": "number"}}}
                        ]
                    }
                },
                "level": {"type": "string", "default": "1F"},
                "floor_type": {"type": "string"},
                "thickness_mm": {"type": "number", "description": "Optional real slab thickness in mm (creates/updates FloorType CompoundStructure layer)."},
                "offset_mm": {"type": "number"},
                "structural": {"type": "boolean", "default": False},
                "batch_id": {"type": "string"}
            },
            "required": ["points_mm"]
        }
    },
    {
        "name": "revit_create_roof",
        "description": "Create a sloped or flat FootPrintRoof from 2D eave polygon points_mm in mm with default_slope or edge_slopes.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "points_mm": {"type": "array", "items": {"type": "array"}},
                "level": {"type": "string", "default": "RF"},
                "roof_type": {"type": "string"},
                "offset_mm": {"type": "number", "default": 0},
                "default_slope": {"type": "number", "default": 0.40},
                "edge_slopes": {"type": "array", "items": {"type": "number"}},
                "batch_id": {"type": "string"}
            },
            "required": ["points_mm"]
        }
    },
    {
        "name": "revit_place_openings",
        "description": "Batch-place wall-hosted Doors/Windows by (x_mm,y_mm) or wall_id, with automatic exterior bay-window outward orientation and type_mark.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "openings": {
                    "type": "array",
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
                "auto_orient_exterior": {"type": "boolean", "default": True},
                "batch_id": {"type": "string"}
            },
            "required": ["openings"]
        }
    },
    {
        "name": "revit_create_stair",
        "description": "Create native Revit Stairs: 'straight', 'spiral', 'u_shaped' (180-deg 2-flight + landing), or 'l_shaped' (90-deg 2-flight + landing). Returns bbox_mm.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "mode": {"type": "string", "enum": ["straight", "spiral", "u_shaped", "l_shaped"]},
                "base_level": {"type": "string"},
                "top_level": {"type": "string"},
                "width_mm": {"type": "number", "default": 1200},
                "risers": {"type": "integer", "default": 20},
                "p0": {"type": "array", "items": {"type": "number"}, "description": "Start [x,y] mm (straight, u_shaped, l_shaped)."},
                "p1": {"type": "array", "items": {"type": "number"}, "description": "End [x,y] mm (straight)."},
                "direction": {"type": "array", "items": {"type": "number"}, "description": "First-flight unit direction [dx,dy] for u_shaped/l_shaped (default [0,1])."},
                "turn": {"type": "string", "enum": ["left", "right"], "default": "left", "description": "Landing turn side for u_shaped/l_shaped."},
                "tread_mm": {"type": "number", "default": 280},
                "flight_gap_mm": {"type": "number", "default": 200, "description": "Clear well gap between parallel flights for u_shaped."},
                "landing_depth_mm": {"type": "number", "description": "Intermediate landing depth in mm (defaults to max(width_mm, 1200))."},
                "center_mm": {"type": "array", "items": {"type": "number"}, "description": "Center [x,y] mm (spiral)."},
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
        "description": "Create solid grounded outdoor entrance steps from top_z_mm to bottom_z_mm (zero air gaps).",
        "inputSchema": {
            "type": "object",
            "properties": {
                "origin_mm": {"type": "array", "items": {"type": "number"}},
                "direction": {"type": "array", "items": {"type": "number"}},
                "width_mm": {"type": "number", "default": 1800},
                "top_z_mm": {"type": "number", "default": 0},
                "bottom_z_mm": {"type": "number", "default": -450},
                "step_count": {"type": "integer", "default": 3},
                "tread_mm": {"type": "number", "default": 300},
                "top_landing_mm": {"type": "number"},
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
        "description": "Batch-create native architectural or structural Columns (structural=true for OST_StructuralColumns required by rebar).",
        "inputSchema": {
            "type": "object",
            "properties": {
                "columns": {
                    "type": "array",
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
                "structural": {"type": "boolean", "default": False},
                "batch_id": {"type": "string"}
            },
            "required": ["columns"]
        }
    },
    {
        "name": "revit_create_beams",
        "description": "Batch-create structural concrete rectangular or steel H-beams (OST_StructuralFraming) from p0/p1 in mm.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "beams": {
                    "type": "array",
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
                "level": {"type": "string", "default": "2F"},
                "width_mm": {"type": "number", "default": 250},
                "height_mm": {"type": "number", "default": 500},
                "z_offset_mm": {"type": "number", "default": 0},
                "material": {"type": "string", "enum": ["concrete", "steel"], "default": "concrete"},
                "disallow_join": {"type": "boolean", "default": False},
                "batch_id": {"type": "string"}
            },
            "required": ["beams"]
        }
    },
    {
        "name": "revit_create_foundations",
        "description": "Batch-create isolated structural Foundations/Pile Caps automatically under lowest columns (auto_under_columns=true) or at explicit coordinates.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "auto_under_columns": {"type": "boolean", "default": True},
                "foundations": {
                    "type": "array",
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
                "level": {"type": "string"},
                "kind": {"type": "string", "enum": ["rect", "sloped", "stepped", "pile_cap"], "default": "rect"},
                "length_mm": {"type": "number", "default": 1800},
                "width_mm": {"type": "number", "default": 1800},
                "thickness_mm": {"type": "number", "default": 500},
                "z_offset_mm": {"type": "number", "default": 0},
                "type_mark": {"type": "string", "default": "JC1"},
                "batch_id": {"type": "string"}
            }
        }
    },
    {
        "name": "revit_copy_level_elements",
        "description": "Replicate a finished standard floor (source_level) onto multiple target_levels with automatic base/top level rebinding. Supports dry_run=true.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "source_level": {"type": "string"},
                "target_levels": {"type": "array", "items": {"type": "string"}},
                "categories": {"type": "array", "items": {"type": "string"}},
                "adjust_top_constraints": {"type": "boolean", "default": True},
                "include_ceiling_beams": {"type": "boolean", "default": False},
                "dry_run": {"type": "boolean", "default": False},
                "batch_id": {"type": "string"}
            },
            "required": ["source_level", "target_levels"]
        }
    },
    {
        "name": "revit_create_rebar",
        "description": "Generate true 3D OST_Rebar inside concrete Beams, Structural Columns, Foundations, or Structural Floors from Chinese 16G101/22G101 Pingfa strings and/or JSON specs. Supports dry_run=true.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "host_id": {"type": "integer"},
                "host_ids": {"type": "array", "items": {"type": "integer"}},
                "target_category": {"type": "string", "enum": ["beams", "columns", "foundations", "floors"]},
                "level": {"type": "string"},
                "type_mark": {"type": "string"},
                "pingfa": {"type": "string"},
                "cover_mm": {"type": "number"},
                "top_count": {"type": "integer"},
                "top_dia_mm": {"type": "number"},
                "bottom_count": {"type": "integer"},
                "bottom_dia_mm": {"type": "number"},
                "waist_count": {"type": "integer"},
                "waist_dia_mm": {"type": "number"},
                "total_count": {"type": "integer"},
                "main_dia_mm": {"type": "number"},
                "stirrup_dia_mm": {"type": "number"},
                "stirrup_dense_spacing_mm": {"type": "number"},
                "stirrup_normal_spacing_mm": {"type": "number"},
                "dense_zone_ratio": {"type": "number"},
                "stirrup_hooks": {"type": "boolean", "default": True},
                "x_dia_mm": {"type": "number"},
                "x_spacing_mm": {"type": "number"},
                "y_dia_mm": {"type": "number"},
                "y_spacing_mm": {"type": "number"},
                "top_mesh": {"type": "boolean"},
                "top_mesh_dia_mm": {"type": "number"},
                "top_mesh_spacing_mm": {"type": "number"},
                "anchorage_inset_mm": {"type": "number", "default": 40},
                "show_solid_in_3d": {"type": "boolean", "default": True},
                "replace_existing": {"type": "boolean", "default": False},
                "dry_run": {"type": "boolean", "default": False},
                "batch_id": {"type": "string"}
            }
        }
    },
    {
        "name": "revit_create_railing",
        "description": "Create a native Railing along 2D polyline points_mm OR hosted on an existing stair_id.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "points_mm": {"type": "array", "items": {"type": "array"}},
                "closed": {"type": "boolean", "default": False},
                "level": {"type": "string", "default": "2F"},
                "offset_mm": {"type": "number", "default": 0},
                "railing_type": {"type": "string"},
                "stair_id": {"type": "integer"},
                "position": {"type": "string", "enum": ["treads", "stringer"], "default": "treads"},
                "batch_id": {"type": "string"}
            }
        }
    },
    {
        "name": "revit_create_section",
        "description": "Create a native architectural Section view from p0/p1 cut-line endpoints in mm.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "name": {"type": "string", "default": "1-1剖面图"},
                "p0": {"type": "array", "items": {"type": "number"}},
                "p1": {"type": "array", "items": {"type": "number"}},
                "look_dir": {"type": "array", "items": {"type": "number"}},
                "depth_mm": {"type": "number", "default": 8000},
                "min_z_mm": {"type": "number"},
                "max_z_mm": {"type": "number"},
                "scale": {"type": "integer", "default": 100},
                "hide_planting": {"type": "boolean", "default": True}
            },
            "required": ["p0", "p1"]
        }
    },
    {
        "name": "revit_create_rooms",
        "description": "Create native Rooms (isolated SubTransaction per room so one bad boundary never rolls back valid rooms) + Area Tags. On failure returns available_closed_circuits_mm.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "level": {"type": "string", "default": "1F"},
                "view_name": {"type": "string"},
                "rooms": {
                    "type": "array",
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
        "description": "Create a native Revit Schedule (doors/windows/rooms/walls/columns/beams/foundations), returning element_count, is_empty, and optional delete_if_empty cleanup.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "category": {"type": "string", "enum": ["doors", "windows", "rooms", "walls", "columns", "beams", "foundations"]},
                "name": {"type": "string"},
                "itemize_every_instance": {"type": "boolean"},
                "delete_if_empty": {"type": "boolean", "default": False, "description": "Auto-delete schedule if element_count == 0 to avoid empty header-only tables."}
            },
            "required": ["category"]
        }
    },
    {
        "name": "revit_export_bom_csv",
        "description": "Export Excel-ready UTF-8-BOM CSV with per-floor concrete volume, formwork area, masonry, empirical rebar, and exact modeled 3D OST_Rebar weight by diameter.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "out_path": {"type": "string"},
                "rebar_ratio_foundation": {"type": "number", "default": 70},
                "rebar_ratio_column": {"type": "number", "default": 115},
                "rebar_ratio_beam": {"type": "number", "default": 105},
                "rebar_ratio_slab": {"type": "number", "default": 75},
                "rebar_ratio_concrete_wall": {"type": "number", "default": 90}
            }
        }
    },
    {
        "name": "revit_create_sheet",
        "description": "Create a native Sheet with A0-A3 TitleBlock and auto-arranged views/schedules. Supports replace_existing (avoids -2 suffix), steal_viewports, and titleblock_params.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "sheet_number": {"type": "string", "default": "A-101"},
                "sheet_name": {"type": "string", "default": "建筑平立剖面及门窗表"},
                "paper_size": {"type": "string", "enum": ["A0", "A1", "A2", "A3"], "default": "A1"},
                "views": {
                    "type": "array",
                    "items": {
                        "oneOf": [
                            {"type": "string"},
                            {
                                "type": "object",
                                "properties": {
                                    "view_name": {"type": "string"},
                                    "view_type": {"type": "string"},
                                    "view_id": {"type": "integer"},
                                    "scale": {"type": "integer"}
                                }
                            }
                        ]
                    }
                },
                "schedules": {"type": "array", "items": {"type": "string"}},
                "default_scale": {"type": "integer", "default": 100},
                "auto_crop_plans": {"type": "boolean", "default": True},
                "auto_fit_scale": {"type": "boolean", "default": True},
                "replace_existing": {"type": "boolean", "default": False, "description": "Delete existing sheet with same sheet_number first so viewports are freed and no '-2' suffix is appended."},
                "allow_rename_on_conflict": {"type": "boolean", "default": False, "description": "Allow auto-suffixing '-2' if sheet_number already exists and replace_existing=false (default false: fail instead of silent rename)."},
                "steal_viewports": {"type": "boolean", "default": False, "description": "Move views already placed on another sheet onto this sheet."},
                "allow_project_info": {"type": "boolean", "default": False, "description": "Allow titleblock_params to update document-wide ProjectInformation fields (default false)."},
                "allow_partial": {"type": "boolean", "default": False, "description": "Keep created sheet even if some requested views/schedules/titleblock_params were skipped (default false: roll back atomically)."},
                "allow_no_titleblock": {"type": "boolean", "default": False, "description": "Allow creating a borderless sheet when no TitleBlock family is loaded (default false)."},
                "titleblock_params": {"type": "object", "description": "Optional dict of TitleBlock/Sheet fields to fill (pass allow_project_info=true for ProjectInformation fields)."}
            }
        }
    },
    {
        "name": "revit_place_trees",
        "description": "Batch-place real OST_Planting 3D trees auto-grounded to TopographySurface.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "trees": {
                    "type": "array",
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
                "z_mm": {"type": "number"},
                "rfa_path": {"type": "string"},
                "batch_id": {"type": "string"}
            },
            "required": ["trees"]
        }
    },

    # --- 3. Granular CRUD, Batch Rollback & Snapshot Checkpoint ---
    {
        "name": "revit_delete_elements",
        "description": "Delete one or multiple elements by ElementId(s) cleanly (supports dry_run=true preview).",
        "inputSchema": {
            "type": "object",
            "properties": {
                "element_id": {"type": "integer"},
                "element_ids": {"type": "array", "items": {"type": "integer"}},
                "dry_run": {"type": "boolean", "default": False},
                "allow_critical": {"type": "boolean", "default": False, "description": "Allow deleting Level/Grid/View/ElementType/Family/ProjectInfo/Phase/Material (blocked by default)."},
                "force": {"type": "boolean", "default": False, "description": "Allow deleting >100 total (including cascaded) elements in one call."},
                "ignore_missing": {"type": "boolean", "default": False, "description": "Proceed even if some element_ids do not exist (default false: fail without deleting)."}
            }
        }
    },
    {
        "name": "revit_set_parameters",
        "description": "Update instance/type parameters (strings/numbers/booleans, mm lengths, or FloorType CompoundStructure thickness_mm) on any element.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "element_id": {"type": "integer"},
                "params": {"type": "object", "description": "Instance parameters (raw string/int/double/bool)."},
                "params_mm": {"type": "object", "description": "Instance length parameters in mm (auto-converted to feet)."},
                "type_params": {"type": "object", "description": "ElementType parameters (raw)."},
                "type_params_mm": {"type": "object", "description": "ElementType length parameters in mm."},
                "thickness_mm": {"type": "number", "description": "For Floors/FloorTypes: modifies real CompoundStructure layer thickness in mm (duplicates shared FloorType unless apply_to_shared_type=true)."},
                "apply_to_shared_type": {"type": "boolean", "default": False}
            },
            "required": ["element_id"]
        }
    },
    {
        "name": "revit_list_batches",
        "description": "List all MCP:<batch_id> batches in the document with category counts.",
        "inputSchema": {"type": "object", "properties": {}}
    },
    {
        "name": "revit_rollback_batch",
        "description": "Delete all elements in a specific MCP batch_id (or 'latest'). Supports dry_run=true.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "batch_id": {"type": "string", "default": "latest"},
                "dry_run": {"type": "boolean", "default": False},
                "allow_critical": {"type": "boolean", "default": False, "description": "Allow rollback when deletion cascades into critical elements outside the batch."},
                "force": {"type": "boolean", "default": False, "description": "Allow rollback when cascaded total deletion exceeds 100 elements."}
            }
        }
    },
    {
        "name": "revit_checkpoint",
        "description": "Save active .rvt and copy a timestamped backup snapshot into <project_dir>\\checkpoints\\.",
        "inputSchema": {
            "type": "object",
            "properties": {"label": {"type": "string", "default": "checkpoint"}}
        }
    },

    # --- 4. Family Library, Custom Window Builder, Walls, Furniture & Alignment ---
    {
        "name": "revit_search_library",
        "description": "Search local Revit 2018 .rfa family library on disk without touching Revit.",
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
        "description": "Resolve and load official China architectural/structural families by role (garage_shutter, casement_mul, combo_win_3x3/3x2/2x1, awning_high_win, bay_window, entrance_door, glass_double_door, sliding_glass_door, wood_panel_door, double_wood_door, arch/struct columns, beams, footings, tree/shrub) with optional resize & type_mark.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "role": {"type": "string", "enum": sorted(ARCH_ROLE_PRESETS.keys())},
                "load": {"type": "boolean", "default": False},
                "new_type_name": {"type": "string"},
                "type_mark": {"type": "string"},
                "width_mm": {"type": "number"},
                "height_mm": {"type": "number"}
            },
            "required": ["role"]
        }
    },
    {
        "name": "revit_create_custom_window_rfa",
        "description": "Build a genuine wall-hosted OST_Windows .rfa from 公制窗.rft (3-sided bay window 'bay_3sided', rect bay 'bay_rect', multi-grid 'casement', or 'arched') in mm, save to disk, and auto-load into project with type_mark — counts in Window Schedules!",
        "inputSchema": {
            "type": "object",
            "properties": {
                "style": {"type": "string", "enum": ["bay_3sided", "bay_rect", "casement", "arched"], "default": "bay_3sided"},
                "family_name": {"type": "string"},
                "width_mm": {"type": "number", "default": 2400},
                "height_mm": {"type": "number", "default": 1800},
                "sill_height_mm": {"type": "number", "default": 900},
                "protrusion_mm": {"type": "number", "default": 600},
                "frame_width_mm": {"type": "number", "default": 60},
                "cols": {"type": "integer", "default": 3},
                "rows": {"type": "integer", "default": 2},
                "type_mark": {"type": "string"},
                "out_path": {"type": "string"},
                "template_path": {"type": "string"},
                "load_into_project": {"type": "boolean", "default": True},
                "frame_rgb": {"type": "array", "items": {"type": "integer"}}
            }
        }
    },
    {
        "name": "revit_inspect_rfa",
        "description": "Open an .rfa read-only in Revit 2018 to inspect category, FamilyPlacementType, solid bbox (mm), and writable params.",
        "inputSchema": {
            "type": "object",
            "properties": {"path": {"type": "string"}},
            "required": ["path"]
        }
    },
    {
        "name": "revit_load_family",
        "description": "Safely load an .rfa into active document (auto-handles .txt type catalogs and suppresses popups).",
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
        "description": "Create a compound WallType with structural core + exterior insulation/finish layer for 0mm exterior accuracy with CoreCenterline.",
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
        "description": "Place, resize, orient, and 0.0mm 3D solid bbox-snap any loadable family (porches, canopies, furniture, fixtures).",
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
                "facing": {"type": "array", "items": {"type": "number"}},
                "rotate_deg": {"type": "number", "default": 0},
                "snap": {
                    "type": "object",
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
        "description": "Align, rotate, flip, nudge, or 0.0mm 3D solid bbox-snap any existing element.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "element_id": {"type": "integer"},
                "flip_facing": {"type": "boolean", "default": False},
                "flip_hand": {"type": "boolean", "default": False},
                "facing": {"type": "array", "items": {"type": "number"}},
                "rotate_deg": {"type": "number", "default": 0},
                "dx_mm": {"type": "number", "default": 0},
                "dy_mm": {"type": "number", "default": 0},
                "dz_mm": {"type": "number", "default": 0},
                "snap": {
                    "type": "object",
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
        "description": "Cut a rectangular opening in a floor slab and return verified area_before_m2 vs area_after_m2.",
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
        "description": "Create a TopographySurface and optional excavated BuildingPad in mm.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "bounds_mm": {"type": "array", "items": {"type": "number"}},
                "elevation_mm": {"type": "number", "default": -1200},
                "material_name": {"type": "string", "default": "场地草坪"},
                "rgb": {"type": "array", "items": {"type": "integer"}},
                "pad_level": {"type": "string"},
                "pad_polygon_mm": {"type": "array", "items": {"type": "array", "items": {"type": "number"}}},
                "batch_id": {"type": "string"}
            },
            "required": ["bounds_mm"]
        }
    },
    {
        "name": "revit_create_sloped_ramp",
        "description": "Create a verified multi-segment straight or curved sloped ramp (handles SlabShapeEditor + Regenerate).",
        "inputSchema": {
            "type": "object",
            "properties": {
                "level": {"type": "string", "default": "1F"},
                "floor_type": {"type": "string", "default": "场地_车库坡道_250mm"},
                "quads_mm": {
                    "type": "array",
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
                "allow_partial": {"type": "boolean", "default": False},
                "batch_id": {"type": "string"}
            },
            "required": ["quads_mm"]
        }
    },
    {
        "name": "revit_exec",
        "description": (
            "Escape hatch (disabled if REVIT_BRIDGE_DISABLE_EXEC=1): run C# 5 Revit 2018 API code with global modal-dialog shield & SHA-256 cache. "
            "In scope: uiapp, uidoc, doc, args, MM(mm), ToMM(ft), PT(x,y,z), GetLevel, GetView, DupOrGet, SetMM, SolidBBoxMM, RotateToFacing, RotateDeg, "
            "SnapBox, FlipWallKeepHosted, SafeLoadFamily, StartSafeTx(targetDoc, name), CreateFamilyDoc(kind), SetFloorTypeThicknessMM(ft, mm), CreateFamilyMaterial(targetDoc, name, r, g, b, trans), Log(msg)."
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
                "timeout_ms": {"type": "integer", "default": 120000}
            },
            "required": ["code"]
        }
    },

    # --- 6. QA Audit, 3D Clash Radar, Annotation, View Switching, Export & Save ---
    {
        "name": "revit_clash_check",
        "description": "3D spatial clash & support radar: beams crushing openings, floating beam ends, columns blocking doors/windows, floating columns, stair headroom, duplicate overlaps.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "tolerance_mm": {"type": "number", "default": 20},
                "support_tolerance_mm": {"type": "number", "default": 220},
                "min_stair_headroom_mm": {"type": "number", "default": 2000}
            }
        }
    },
    {
        "name": "revit_audit_model",
        "description": "14-check architectural QA auditor (stair-floor clashes, inverted bay windows, uncovered roofs, GenericModel fake doors/windows/trees/unit-errors, floating steps/furniture, missing tags/marks, completeness gate, flat ramps, interior elevations).",
        "inputSchema": {
            "type": "object",
            "properties": {"ramp_keyword": {"type": "string", "default": "坡道"}}
        }
    },
    {
        "name": "revit_fix_elevations",
        "description": "Reposition interior N/S/E/W elevation cameras outside model bounds, disable Far Clipping, set Fine+Shading, hide planting.",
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
        "description": "Add exterior Grid Dimensions and Door/Window tags to a FloorPlan view in one call.",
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
        "description": "Export one or multiple views to PNG. Set return_image=true to embed base64 PNG image blocks directly in the MCP response (up to 4 views).",
        "inputSchema": {
            "type": "object",
            "properties": {
                "view_name": {"type": "string"},
                "view_type": {"type": "string"},
                "view_id": {"type": "integer"},
                "out_path": {"type": "string"},
                "views": {
                    "type": "array",
                    "maxItems": 4,
                    "items": {
                        "oneOf": [
                            {"type": "string"},
                            {
                                "type": "object",
                                "properties": {
                                    "view_name": {"type": "string"},
                                    "view_type": {"type": "string"},
                                    "view_id": {"type": "integer"},
                                    "out_path": {"type": "string"}
                                }
                            }
                        ]
                    }
                },
                "out_dir": {"type": "string"},
                "width_px": {"type": "integer", "default": 1600},
                "return_image": {"type": "boolean", "default": False}
            }
        }
    },
    {
        "name": "revit_switch_view",
        "description": "Switch active view in Revit 2018 by view_name/view_type or view_id.",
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
        "description": "Silently save active .rvt document (or SaveAs to path).",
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
        "revit_create_custom_window_rfa",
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
    "sill_mm": "sill_height_mm",
    "points": "points_mm",
    "polygon": "points_mm",
    "polygon_mm": "points_mm",
    "bounds": "bounds_mm",
    "category": "target_category",
    "levels_target": "target_levels",
    "target_level": "target_levels",
    "source": "source_level",
    "id": "element_id",
    "ids": "element_ids",
    "workflow": "scene",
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
    return isinstance(v, (int, float)) and not isinstance(v, bool) and math.isfinite(v)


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


def _validate_value(val, schema, path, errors):
    if not isinstance(schema, dict):
        return
    if "oneOf" in schema and isinstance(schema["oneOf"], list):
        branch_errs = []
        for branch in schema["oneOf"]:
            sub_errors = []
            _validate_value(val, branch, path, sub_errors)
            if not sub_errors:
                return
            branch_errs.append(sub_errors[0])
        errors.append(f"参数 '{path}' 不符合任何允许的格式（oneOf）：{'; '.join(branch_errs[:2])}")
        return

    st = schema.get("type")
    if st and not _check_type(val, st):
        errors.append(f"参数 '{path}' 类型错误：需要 {st}，但收到 {type(val).__name__} ({repr(val)[:60]})")
        return
    if "enum" in schema and val not in schema["enum"]:
        errors.append(f"参数 '{path}' 取值 '{val}' 不合法，可选值: {schema['enum']}")
        return
    if st == "object" and schema.get("properties") and isinstance(val, dict):
        _validate_object_fields(val, schema, f"{path}.", errors)
        return
    if st == "array" and isinstance(val, list):
        max_items = schema.get("maxItems")
        if isinstance(max_items, int) and len(val) > max_items:
            errors.append(f"参数 '{path}' 最多允许 {max_items} 项，但收到 {len(val)} 项")
            return
        item_schema = schema.get("items")
        if isinstance(item_schema, dict):
            for idx, elem in enumerate(val[:50]):
                before_cnt = len(errors)
                _validate_value(elem, item_schema, f"{path}[{idx}]", errors)
                if len(errors) > before_cnt:
                    break
                if len(errors) >= 6:
                    return


def _validate_object_fields(obj, schema, prefix, errors, allow_internal=False):
    props = schema.get("properties") or {}
    allowed = set(props.keys())
    if allow_internal:
        allowed |= INTERNAL_PASSTHROUGH_KEYS

    for req in schema.get("required") or []:
        if req not in obj or obj[req] is None:
            alias_hit = [k for k in obj.keys() if _suggest_key(k, {req}) == req]
            if alias_hit:
                errors.append(f"缺少必填参数 '{prefix}{req}'（你传了 '{prefix}{alias_hit[0]}'，请改名为 '{req}'）")
            else:
                errors.append(f"缺少必填参数 '{prefix}{req}'")
        elif props.get(req, {}).get("type") == "string" and isinstance(obj[req], str) and not obj[req].strip():
            errors.append(f"必填字符串参数 '{prefix}{req}' 不能为空")

    if props:
        for k in obj.keys():
            if k not in allowed:
                sugg = _suggest_key(k, set(props.keys()))
                if sugg:
                    errors.append(f"未知参数 '{prefix}{k}'，你是不是想写 '{sugg}'？")
                else:
                    sample = ", ".join(sorted(props.keys())[:10])
                    errors.append(f"未知参数 '{prefix}{k}'（允许的参数包括: {sample}）")

    for k, v in obj.items():
        if v is None or k not in props:
            continue
        _validate_value(v, props[k], f"{prefix}{k}", errors)
        if len(errors) >= 6:
            return


def validate_tool_args(name, args):
    """Fast zero-dependency pre-validation giving weak models exact fix hints before touching Revit."""
    tool = TOOLS_BY_NAME.get(name)
    if not tool:
        sugg = difflib.get_close_matches(name or "", list(TOOLS_BY_NAME.keys()), n=3, cutoff=0.5)
        hint = f"最接近的工具名: {sugg}" if sugg else f"请先调用 tools/list 查看 {len(TOOLS)} 个可用工具。"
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
            if name == "revit_create_floor" and args.get("thickness_mm") is not None and args["thickness_mm"] <= 10:
                errors.append("'thickness_mm' 必须为大于 10 的毫米数值（如 120、150）。")
            if name == "revit_create_floor" and args.get("openings_mm"):
                for oidx, op in enumerate(args["openings_mm"][:50]):
                    if isinstance(op, dict):
                        if op["min_x_mm"] >= op["max_x_mm"] or op["min_y_mm"] >= op["max_y_mm"]:
                            errors.append(f"'openings_mm[{oidx}]' 必须满足 min_x_mm < max_x_mm 且 min_y_mm < max_y_mm。")
                            break
                    elif isinstance(op, list):
                        if len(op) < 3 or not all(_is_pt2(pt) for pt in op):
                            errors.append(f"'openings_mm[{oidx}]' 多边形洞口至少需要 3 个 [x, y] 毫米坐标点。")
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
                    errors.append(f"'openings[{idx}]' 缺少族标识，请传 symbol_id 或 family_name（先用 revit_resolve_arch_family 或 revit_create_custom_window_rfa 获取）。")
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
            elif mode in ("u_shaped", "l_shaped"):
                if not _is_pt2(args.get("p0")):
                    errors.append(f"双跑转折楼梯 (mode='{mode}') 必须提供起跑起点 p0=[x0, y0] 毫米坐标。")
                if args.get("direction") is not None and not _is_pt2(args.get("direction")):
                    errors.append("'direction' 必须是二维方向向量 [dx, dy]，例如 [0, 1] 或 [1, 0]。")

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
            pad_poly = args.get("pad_polygon_mm")
            if pad_poly is not None:
                if len(pad_poly) < 3 or not all(_is_pt2(pt) for pt in pad_poly):
                    errors.append("'pad_polygon_mm' 至少需要 3 个二维坐标点 [[x0,y0], [x1,y1], [x2,y2]]。")

        elif name == "revit_create_sheet":
            for vidx, vitem in enumerate((args.get("views") or [])[:50]):
                if isinstance(vitem, str):
                    if not vitem.strip():
                        errors.append(f"'views[{vidx}]' 视图名称不能为空字符串。")
                        break
                elif isinstance(vitem, dict):
                    has_vn = bool((vitem.get("view_name") or "").strip())
                    has_vid = vitem.get("view_id") is not None and vitem.get("view_id", 0) > 0
                    if not has_vn and not has_vid:
                        errors.append(f"'views[{vidx}]' 对象必须提供 view_name 或正整数 view_id。")
                        break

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

        elif name == "revit_delete_elements":
            eid = args.get("element_id")
            eids = args.get("element_ids") or []
            if (eid is None or eid <= 0) and len(eids) == 0:
                errors.append("请提供正整数 element_id 或非空数组 element_ids=[...]。")

        elif name == "revit_set_parameters":
            if args.get("element_id", 0) <= 0:
                errors.append("'element_id' 必须是正整数 ElementId。")
            has_any = any(args.get(k) for k in ("params", "params_mm", "type_params", "type_params_mm")) or (args.get("thickness_mm") is not None)
            if not has_any:
                errors.append("请至少提供一个待修改参数组：params、params_mm、type_params、type_params_mm 或 thickness_mm。")

        elif name == "revit_create_custom_window_rfa":
            for dim_k in ("width_mm", "height_mm", "protrusion_mm", "frame_width_mm"):
                if args.get(dim_k) is not None and args[dim_k] <= 0:
                    errors.append(f"'{dim_k}' 必须大于 0（单位 mm）。")
            rgb = args.get("frame_rgb")
            if rgb is not None and len(rgb) != 3:
                errors.append("'frame_rgb' 必须是 3 个 0-255 整数 [r, g, b]。")

        elif name == "revit_create_levels_grids":
            if not (args.get("levels") or args.get("x_grids") or args.get("y_grids")):
                errors.append("revit_create_levels_grids 不能空调用：请至少提供非空的 levels、x_grids 或 y_grids。")

        elif name == "revit_create_rooms":
            if not args.get("rooms") and not args.get("auto_detect"):
                errors.append("revit_create_rooms 不能空调用：请传入非空 rooms=[{x_mm, y_mm, name}] 或设置 auto_detect=true。")

        elif name == "revit_switch_view":
            has_vn = bool((args.get("view_name") or "").strip())
            has_vid = args.get("view_id") is not None and args.get("view_id", 0) > 0
            if not has_vn and not has_vid:
                errors.append("revit_switch_view 必须提供 view_name 或正整数 view_id。")

        elif name == "revit_export_view":
            views_arg = args.get("views")
            has_target = (
                bool((args.get("view_name") or "").strip())
                or (args.get("view_id") is not None and args.get("view_id", 0) > 0)
                or bool(views_arg)
                or bool((args.get("out_path") or "").strip())
            )
            if not has_target:
                errors.append("revit_export_view 不能空调用：请提供 view_name、view_id、views 列表或 out_path。")
            if isinstance(views_arg, list):
                for vidx, vitem in enumerate(views_arg[:10]):
                    if isinstance(vitem, str):
                        if not vitem.strip():
                            errors.append(f"'views[{vidx}]' 视图名称不能为空字符串。")
                            break
                    elif isinstance(vitem, dict):
                        has_vn = isinstance(vitem.get("view_name"), str) and bool(vitem["view_name"].strip())
                        vid_val = vitem.get("view_id")
                        has_vid = isinstance(vid_val, int) and not isinstance(vid_val, bool) and vid_val > 0
                        if not has_vn and not has_vid:
                            errors.append(f"'views[{vidx}]' 对象必须提供非空 view_name 或正整数 view_id。")
                            break
                    else:
                        errors.append(f"'views[{vidx}]' 必须是视图名字符串或 {{view_name/view_id}} 对象。")
                        break

        elif name == "revit_read_linked_cad":
            has_dwg = bool((args.get("dwg_path") or "").strip())
            has_cid = args.get("cad_id") is not None and args.get("cad_id", 0) > 0
            if not has_dwg and not has_cid:
                errors.append("revit_read_linked_cad 必须提供 dwg_path（本地 .dwg/.dxf 路径）或正整数 cad_id（已链接 CAD 的 ElementId）。")

    if errors:
        return {
            "ok": False,
            "error": f"Parameter validation failed for '{name}': " + "; ".join(errors[:6]),
            "validation_errors": errors[:6],
            "hint": "请根据 validation_errors 修正参数名或坐标格式后重试（本次未向 Revit 发送请求，未修改模型）。",
        }
    return None


def _diagnose_connection_failure(err):
    repo_root = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
    install_bat = os.path.join(repo_root, "install.bat")
    install_ps1 = os.path.join(repo_root, "install.ps1")
    doctor_bat = os.path.join(repo_root, "doctor.bat")
    res = {
        "ok": False,
        "error": f"Bridge unreachable at {BASE_URL}: {err}",
    }
    if os.name != "nt":
        res["setup_required"] = True
        res["hint"] = (
            "Autodesk Revit 2018 Bridge only runs on Windows x64 with Autodesk Revit 2018 installed "
            "(detected non-Windows OS)."
        )
        return res
    roam_app = (os.environ.get("APPDATA") or "").strip()
    if not roam_app:
        home = os.path.expanduser("~")
        if home and home != "~":
            roam_app = os.path.join(home, "AppData", "Roaming")
    addin_xml = os.path.join(roam_app, "Autodesk", "Revit", "Addins", "2018", "Revit2018Bridge.addin") if roam_app else ""
    if addin_xml and not os.path.isfile(addin_xml):
        res["setup_required"] = True
        res["missing_addin"] = addin_xml
        res["install_bat"] = install_bat
        res["install_ps1"] = install_ps1
        res["doctor_bat"] = doctor_bat
        res["install_command"] = f'powershell -ExecutionPolicy Bypass -File "{install_ps1}"'
        res["hint"] = (
            "Revit 2018 C# Add-in 尚未安装注册（缺少 Revit2018Bridge.addin）。"
            f"请先关闭 Revit 2018，运行 {install_bat}（或命令: powershell -ExecutionPolicy Bypass -File \"{install_ps1}\"）"
            "编译注册本地插件，随后重启 Revit 2018 并在首次弹窗点击「总是加载 (Always Load)」。"
        )
        return res
    res["setup_required"] = False
    if addin_xml:
        res["addin_manifest"] = addin_xml
    res["doctor_bat"] = doctor_bat
    res["hint"] = (
        "Revit2018Bridge.addin 已注册，但本地桥接端口未监听。"
        f"请确认 Autodesk Revit 2018 已启动（首次弹窗点击「总是加载」）；若仍无法连接，请运行 {doctor_bat} 一键诊断。"
    )
    return res


def call_bridge(route, payload=None, timeout=65):
    url = BASE_URL + route
    headers = {"Accept": "application/json"}
    token = _load_bridge_token()
    if token:
        headers["X-Bridge-Token"] = token
    data = None
    method = "GET"
    if payload is not None:
        send_payload = dict(payload) if isinstance(payload, dict) else payload
        if isinstance(send_payload, dict) and "timeout_ms" not in send_payload:
            send_payload["timeout_ms"] = max(60000, int((timeout - 5) * 1000))
        data = json.dumps(send_payload, ensure_ascii=False).encode("utf-8")
        headers["Content-Type"] = "application/json; charset=utf-8"
        method = "POST"
    req = urllib.request.Request(url, data=data, headers=headers, method=method)
    opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
    try:
        with opener.open(req, timeout=timeout) as resp:
            parsed = json.loads(resp.read().decode("utf-8", errors="replace"))
            if not isinstance(parsed, dict):
                return {"ok": False, "error": f"Bridge returned non-object JSON ({type(parsed).__name__})", "raw": parsed}
            return parsed
    except urllib.error.HTTPError as e:
        raw = e.read().decode("utf-8", errors="replace")
        try:
            parsed = json.loads(raw)
            if not isinstance(parsed, dict):
                parsed = {"ok": False, "http_status": e.code, "error": f"Non-object HTTP {e.code} JSON", "raw": parsed}
        except Exception:
            parsed = {"ok": False, "http_status": e.code, "error": raw}
        parsed["ok"] = False
        parsed["http_status"] = e.code
        if e.code == 401 and "hint" not in parsed:
            parsed["hint"] = "本地 Token 校验失败。请核对 REVIT_BRIDGE_TOKEN 与 %LOCALAPPDATA%\\Revit2018Bridge\\bridge.token，或运行 doctor.bat 排查。"
        return parsed
    except Exception as e:
        return _diagnose_connection_failure(e)


def get_workflow(args):
    scene = (args.get("scene") or "").strip().lower()
    wf = WORKFLOW_PROMPTS.get(scene)
    if not wf:
        return {
            "ok": False,
            "error": f"Unknown workflow scene: {scene}",
            "available_scenes": sorted(WORKFLOW_PROMPTS.keys()),
        }
    return {
        "ok": True,
        "scene": scene,
        "description": wf["description"],
        "workflow": wf["text"],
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


def _dedup_string_list(items, max_unique=20):
    if not isinstance(items, list) or len(items) <= 1:
        return items
    counts = {}
    order = []
    for it in items:
        s = it if isinstance(it, str) else json.dumps(it, ensure_ascii=False, separators=(",", ":"))
        if s not in counts:
            counts[s] = 0
            order.append(s)
        counts[s] += 1
    out = []
    for s in order[:max_unique]:
        c = counts[s]
        out.append(f"{s} (x{c})" if c > 1 else s)
    if len(order) > max_unique:
        out.append(f"... (+{len(order) - max_unique} more unique messages)")
    return out


def _compact_response(name, res):
    """Trim redundant warnings/oversized echo arrays and inject high-signal next_step nudges for small-context models."""
    if not isinstance(res, dict):
        return res
    out = dict(res)

    # 1. Deduplicate repetitive warnings / failure_errors
    for wkey in ("warnings", "failure_errors"):
        if isinstance(out.get(wkey), list):
            if len(out[wkey]) == 0:
                out.pop(wkey, None)
            else:
                out[wkey] = _dedup_string_list(out[wkey])

    # 2. Cap oversized repetitive echo arrays while preserving totals, batch_id, and all error/failed lists
    cap_rules = {
        "segments": 40,
        "host_results": 25,
        "created": 30,
        "placed": 30,
        "deleted_ids": 30,
    }
    for k, cap in cap_rules.items():
        val = out.get(k)
        if isinstance(val, list) and len(val) > cap:
            out[f"{k}_total"] = len(val)
            out[k] = val[:15] + [{"_omitted": len(val) - 20}] + val[-5:]

    # 3. Dynamic 1-line next_step nudges for weak/lazy models
    if "next_step" not in out:
        if name == "revit_health" and out.get("ok") and not out.get("has_document"):
            out["next_step"] = "当前无活动文档：请先调用 revit_new_document() 新建项目或 revit_open_document(path=...) 打开已有 .rvt。"
        elif name == "revit_create_custom_window_rfa" and out.get("ok") and out.get("loaded"):
            out["next_step"] = f"已载入原生 OST_Windows 窗族 (symbol_id={out.get('symbol_id')})，可直接调用 revit_place_openings 放置到宿主墙（auto_orient_exterior=true）。"
        elif name == "revit_create_stair" and out.get("ok"):
            out["next_step"] = "原生楼梯已创建：请核对 bbox_mm 并在上层楼板使用 revit_cut_floor_opening 掏出楼梯洞口，再用 revit_create_railing(stair_id=...) 配栏杆。"
        elif name == "revit_create_schedule" and out.get("ok") and out.get("is_empty"):
            out["next_step"] = "该明细表 0 条数据（若门窗表为空请检查是否误用 OST_GenericModel 冒充门窗）；传 delete_if_empty=true 可避免留下空表。"
        elif name == "revit_audit_model" and out.get("ok") and out.get("passed") is False:
            out["next_step"] = "审计未通过：请逐项修复报告中的问题后重新运行 revit_audit_model() 直到 passed=true。"

    return out


def _extract_exported_pngs(res, max_images=4):
    if not isinstance(res, dict):
        return []
    paths = []
    fp = res.get("file_path")
    if isinstance(fp, str) and fp:
        paths.append(fp)
    exp = res.get("exported")
    if isinstance(exp, list):
        for item in exp:
            if isinstance(item, dict) and isinstance(item.get("file_path"), str):
                paths.append(item["file_path"])
            elif isinstance(item, str):
                paths.append(item)
    blocks = []
    for p in paths:
        if len(blocks) >= max_images:
            break
        if not os.path.isfile(p):
            continue
        try:
            if os.path.getsize(p) > 6 * 1024 * 1024:
                continue
            with open(p, "rb") as f:
                raw_bytes = f.read()
            if not raw_bytes.startswith(b"\x89PNG\r\n\x1a\n"):
                continue
            b64 = base64.b64encode(raw_bytes).decode("ascii")
            blocks.append({"type": "image", "data": b64, "mimeType": "image/png"})
        except Exception:
            continue
    return blocks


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
    "revit_delete_elements": ("/delete_elements", 65),
    "revit_set_parameters": ("/set_parameters", 65),
    "revit_create_custom_window_rfa": ("/create_custom_window_rfa", 120),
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
    if name == "revit_get_workflow":
        return get_workflow(args)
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
        return _compact_response(name, res)
    if name == "revit_search_library":
        return search_library(args)
    if name == "revit_resolve_arch_family":
        return _compact_response(name, resolve_arch_family(args))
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
        return _compact_response(name, call_bridge("/create_columns", payload, timeout=90))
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
        return _compact_response(name, call_bridge("/create_beams", payload, timeout=90))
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
        return _compact_response(name, call_bridge("/create_foundations", payload, timeout=90))
    if name == "revit_create_rooms":
        payload = dict(args)
        if not payload.get("room_tag_rfa"):
            rt = _find_room_tag_rfa()
            if rt:
                payload["room_tag_rfa"] = rt
        return _compact_response(name, call_bridge("/create_rooms", payload, timeout=90))
    if name == "revit_create_sheet":
        payload = dict(args)
        if not payload.get("titleblock_rfa"):
            tb = _find_titleblock_rfa(payload.get("paper_size", "A1"))
            if tb:
                payload["titleblock_rfa"] = tb
        return _compact_response(name, call_bridge("/create_sheet", payload, timeout=90))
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
        return _compact_response(name, call_bridge("/place_trees", payload, timeout=90))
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
        return _compact_response(name, call_bridge("/auto_annotate_plan", payload, timeout=65))
    if name == "revit_exec":
        t_s = max(125, int(args.get("timeout_ms", 120000)) // 1000 + 10)
        return _compact_response(name, call_bridge("/exec", args, timeout=t_s))
    if name in DIRECT_ROUTES:
        route, timeout = DIRECT_ROUTES[name]
        payload = None if name in ("revit_summary", "revit_list_batches") else args
        return _compact_response(name, call_bridge(route, payload, timeout=timeout))
    return {"ok": False, "error": f"Unknown tool: {name}"}


def send_msg(obj):
    line = json.dumps(obj, ensure_ascii=False, separators=(",", ":"))
    sys.stdout.write(line + "\n")
    sys.stdout.flush()


SUPPORTED_PROTOCOL_VERSIONS = ("2024-11-05", "2025-03-26", "2025-06-18")
DEFAULT_PROTOCOL_VERSION = "2024-11-05"


def handle_rpc_message(msg, profile="all"):
    """Process a single JSON-RPC 2.0 MCP message and return response dict (or None for notifications)."""
    if not isinstance(msg, dict):
        return {
            "jsonrpc": "2.0",
            "id": None,
            "error": {"code": -32600, "message": "Invalid Request: JSON-RPC message must be a JSON object."},
        }

    req_id = msg.get("id")
    method = msg.get("method")
    if not isinstance(method, str) or not method:
        return {
            "jsonrpc": "2.0",
            "id": req_id,
            "error": {"code": -32600, "message": "Invalid Request: 'method' must be a non-empty string."},
        }

    raw_params = msg.get("params")
    if raw_params is None:
        params = {}
    elif isinstance(raw_params, dict):
        params = raw_params
    else:
        return {
            "jsonrpc": "2.0",
            "id": req_id,
            "error": {"code": -32602, "message": f"Invalid params: expected object, got {type(raw_params).__name__}."},
        }

    try:
        if method == "initialize":
            req_ver = params.get("protocolVersion")
            negotiated = req_ver if (isinstance(req_ver, str) and req_ver in SUPPORTED_PROTOCOL_VERSIONS) else DEFAULT_PROTOCOL_VERSION
            return {
                "jsonrpc": "2.0",
                "id": req_id,
                "result": {
                    "protocolVersion": negotiated,
                    "capabilities": {"tools": {}, "prompts": {}},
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
        if method == "prompts/list":
            plist = [
                {
                    "name": k,
                    "description": v["description"],
                    "arguments": [],
                }
                for k, v in WORKFLOW_PROMPTS.items()
            ]
            return {"jsonrpc": "2.0", "id": req_id, "result": {"prompts": plist}}
        if method == "prompts/get":
            pname_raw = params.get("name")
            pname = pname_raw.strip().lower() if isinstance(pname_raw, str) else ""
            wf = WORKFLOW_PROMPTS.get(pname)
            if not wf:
                return {
                    "jsonrpc": "2.0",
                    "id": req_id,
                    "error": {"code": -32602, "message": f"Unknown prompt: {pname}. Available: {sorted(WORKFLOW_PROMPTS.keys())}"},
                }
            return {
                "jsonrpc": "2.0",
                "id": req_id,
                "result": {
                    "description": wf["description"],
                    "messages": [
                        {"role": "user", "content": {"type": "text", "text": wf["text"]}}
                    ],
                },
            }
        if method == "tools/call":
            tname = params.get("name")
            targs = params.get("arguments")
            if not isinstance(tname, str) or not tname:
                return {
                    "jsonrpc": "2.0",
                    "id": req_id,
                    "error": {"code": -32602, "message": "Invalid params: tools/call requires string 'name'."},
                }
            # Enforce --profile on tools/call as well as tools/list!
            p_norm = (profile or "all").strip().lower()
            if tname in PROFILE_EXCLUDES.get(p_norm, set()):
                res = {
                    "ok": False,
                    "error": f"Tool '{tname}' is disabled under active profile '{p_norm}'. Restart MCP with --profile all to enable it.",
                }
            else:
                res = dispatch_tool(tname, targs)
            if not isinstance(res, dict):
                res = {"ok": False, "error": f"Tool '{tname}' returned non-object result ({type(res).__name__})", "raw": res}
            # Respect explicit ok=False or missing-ok with error; do not falsely flag ok-less success dicts as errors
            is_err = (res.get("ok") is False) or ("ok" not in res and bool(res.get("error")))
            content = [{"type": "text", "text": json.dumps(res, ensure_ascii=False, separators=(",", ":"))}]
            if tname == "revit_export_view" and isinstance(targs, dict) and targs.get("return_image") and not is_err:
                content.extend(_extract_exported_pngs(res))
            return {
                "jsonrpc": "2.0",
                "id": req_id,
                "result": {
                    "content": content,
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
    except Exception as exc:
        return {
            "jsonrpc": "2.0",
            "id": req_id,
            "error": {"code": -32603, "message": f"Internal error handling '{method}': {exc}"},
        }


def main(argv=None):
    env_profile = (os.environ.get("REVIT_MCP_PROFILE") or "all").strip().lower()
    if env_profile not in PROFILE_EXCLUDES:
        env_profile = "all"
    parser = argparse.ArgumentParser(description="Revit 2018 Bridge stdio MCP Server v5.2.3")
    parser.add_argument(
        "--profile",
        choices=["all", "arch", "civil"],
        default=env_profile,
        help="Tool profile exposed in tools/list & tools/call (all=52, arch=47, civil=44). Default: all.",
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
        except Exception as exc:
            send_msg({
                "jsonrpc": "2.0",
                "id": None,
                "error": {"code": -32700, "message": f"Parse error: {exc}"},
            })
            continue
        try:
            resp = handle_rpc_message(msg, profile=profile)
            if resp is not None:
                send_msg(resp)
        except Exception as exc:
            rid = msg.get("id") if isinstance(msg, dict) else None
            send_msg({
                "jsonrpc": "2.0",
                "id": rid,
                "error": {"code": -32603, "message": f"Internal server error: {exc}"},
            })


if __name__ == "__main__":
    main()

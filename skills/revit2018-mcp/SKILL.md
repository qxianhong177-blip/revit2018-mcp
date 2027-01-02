---
name: revit2018-mcp
description: Operate Autodesk Revit 2018 (Windows x64) via the 52 revit2018-bridge MCP tools (BIM modeling, custom windows, U/L stairs, CAD recognition, 16G101 rebar, clash/audit, BOM CSV).
user-invocable: true
---

# Revit 2018 Bridge MCP

1. Call `revit_health()` first (`has_document=false` -> `revit_new_document()`).
2. If `127.0.0.1:48884` is unreachable on Windows: ask the user to close Revit 2018, run `install.bat` inside the installed `revit2018-mcp` plugin folder, restart Revit 2018 and click **Always Load**, then verify with `doctor.bat`.
3. Pull the stage checklist on demand with `revit_get_workflow(scene="bim_exam"|"cad_to_bim"|"rc_frame"|"custom_family")`.
4. Never fake doors, windows, stairs, or structure with `OST_GenericModel`; finish with `revit_fix_elevations()` -> `revit_auto_annotate_plan()` -> `revit_clash_check()` + `revit_audit_model()` (`passed: true`) -> `revit_export_view(return_image=true)`.

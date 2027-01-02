---
name: revit2018-mcp
description: Setup and safety guardrails for operating Autodesk Revit 2018 (Windows x64, Python 3.8+) via the 52 revit2018-bridge MCP tools.
user-invocable: true
---

# Revit 2018 Bridge Setup & Safety Guardrails

## 1. Startup & First-Time Windows Add-in Setup
- Always call `revit_health()` first. If `has_document: false`, call `revit_new_document()`.
- This bundle installs only the DSH MCP server and skill; Revit 2018 requires a one-time local C# Add-in registration (`Revit2018Bridge_v2.dll` compiled with built-in `.NET 4.x csc.exe` on Windows x64).
- If `revit_health()` reports `setup_required: true`, read its returned exact `install_command` / `install_bat` path (typically `%USERPROFILE%\.dsh\profiles\<profile>\node_modules\revit2018-mcp\install.bat`, where `<profile>` is `desktop` for DSH Desktop or `web` for `dsh web`), instruct the user to close Revit 2018, run that installer once, restart Revit 2018, click **Always Load**, and verify with `doctor.bat`.

## 2. Destructive Action & Security Constraints
- **`revit_exec` executes arbitrary C# 5 code inside Revit 2018**: treat it as a last resort only when none of the 50 native tools apply. Explain the C# snippet and get explicit user confirmation before calling `revit_exec`. Never suggest bypassing `REVIT_BRIDGE_DISABLE_EXEC=1` if disabled.
- **Preview before bulk or destructive edits**: always call `dry_run=true` first on `revit_delete_elements`, `revit_rollback_batch`, `revit_copy_level_elements`, and `revit_create_rebar`, and confirm with the user before deleting or rolling back existing model elements.
- **Automatic dialog handling**: the bridge suppresses Revit warnings and cancels non-destructive modal dialogs automatically (destructive save/delete prompts are not auto-confirmed); remind the user to save before major edits or call `revit_checkpoint()`.

## 3. Modeling Quality & Finish Gate
- Call `revit_get_workflow(scene="bim_exam"|"cad_to_bim"|"rc_frame"|"custom_family")` on demand for full multi-stage checklists.
- Never fake doors, windows, stairs, or structure with `OST_GenericModel`; use native tools (`revit_resolve_arch_family`, `revit_create_custom_window_rfa`, `revit_create_stair`).
- Before finishing, run `revit_fix_elevations()` -> `revit_auto_annotate_plan()` -> `revit_clash_check()` + `revit_audit_model()` (`passed: true`) -> `revit_export_view(return_image=true)` -> `revit_save()`.

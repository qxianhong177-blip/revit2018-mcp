# Revit 2018 Bridge v5.2 — Engineering Playbook & Verified Gotchas

This bridge connects any MCP client (Antigravity, Cursor, Claude Desktop, Cline, Trae, Cherry Studio, DeepSeek Harness `dsh`) directly to Autodesk Revit 2018 over token-authenticated local loopback HTTP (`http://127.0.0.1:48884`) + stdio MCP (`revit2018_mcp.py`, **52 native tools**, MCP native `prompts/list`, compact JSON responses, client-side validation, and `doctor.bat` diagnostics).

## 0. v5.2 Golden Rules (Zero Modal Freezes + Custom Windows + U/L Stairs + Compact Context)
- **One-Call Workflow Cards (`revit_get_workflow` / MCP `prompts/list`)**: Instead of pasting huge prompts every turn, call `revit_get_workflow(scene="bim_exam"|"cad_to_bim"|"rc_frame"|"custom_family")` to load the exact stage checklist & anti-lazy redlines on demand.
- **True `OST_Windows` Custom Window Builder (`revit_create_custom_window_rfa`)**: NEVER use `公制常规模型.rft` (`OST_GenericModel`) to fake windows or doors! For 3-sided bay windows (`bay_3sided`, e.g. C5), rectangular bay windows (`bay_rect`), custom multi-grid windows (`casement`), or arched windows (`arched`), call `revit_create_custom_window_rfa` to build a genuine wall-hosted `OST_Windows` `.rfa` from `公制窗.rft`, auto-load it, and assign `type_mark` so native Window Schedules & tags work automatically.
- **Native 2-Flight Stairs & Granular CRUD**: Use `revit_create_stair(mode="u_shaped"|"l_shaped")` for native two-flight stairs with automatic intermediate landings; use `revit_delete_elements` and `revit_set_parameters` (including `thickness_mm` for Floor `CompoundStructure`) for surgical edits without rolling back an entire batch.
- **Isolated Room Creation, Empty-Schedule Guards & Sheet Reuse**: `revit_create_rooms` isolates each room in its own `SubTransaction` and returns `available_closed_circuits_mm` when walls aren't enclosed; `revit_create_schedule` reports `element_count`/`is_empty` and supports `delete_if_empty=true`; `revit_create_sheet` supports `replace_existing=true`, `steal_viewports=true`, and `titleblock_params={...}`.
- **Global Modal Dialog Shield in `revit_exec`**: Every `revit_exec` call now wraps execution in a temporary `Application.FailuresProcessing` handler so even user-created transactions in family documents cannot pop up blocking Revit modal dialogs; C# 5 / Revit 2018 API compiler errors automatically return exact fix hints (`StartSafeTx`, `CreateFamilyDoc`, `SetFloorTypeThicknessMM`, `CreateFamilyMaterial`).
- **Fast Diagnostics & Safe Dry-Run Previews**:
  - Run `doctor.bat` (or `python src/revit_cli.py doctor`) anytime to verify Revit 2018, DLL/MCP version match, token, port `48884`, and client configs.
  - High-impact batch operations (`revit_rollback_batch`, `revit_copy_level_elements`, `revit_create_rebar`) support `dry_run=true` to preview targets, Pingfa parse results, and element counts before modifying the document.
  - Client-side validation rejects mistyped field names (e.g. `start`/`end` instead of `p0`/`p1`) with immediate fix hints, and C# error responses automatically include `available_levels`/`available_views` + Chinese `hint` for 1-shot self-recovery.
- **16G101 / 22G101 Pingfa to True 3D Rebar (`revit_create_rebar`)**:
  - Concrete hosts MUST be valid `RebarHostData` structural elements: use `revit_create_columns(structural=true)` (`OST_StructuralColumns`), `revit_create_beams` (`OST_StructuralFraming`), `revit_create_foundations` (`OST_StructuralFoundation`), or `revit_create_floor(structural=true)` (`OST_Floors`) — architectural columns (`OST_Columns`) cannot host rebar in Revit!
  - Pass Chinese Pingfa directly (`pingfa="KL1 250x600 C8@100/200(2) 2C20; 4C22 G4C12"` or `pingfa="KZ1 500x500 12C20 C10@100/200"`) or structured JSON overrides. `show_solid_in_3d=true` automatically makes 3D steel bars visible and unobscured inside concrete in `{三维}`!
  - Run `revit_export_bom_csv()` afterward to get exact modeled steel tonnage grouped by bar grade & diameter (`modeled_rebar_by_diameter`) right inside the Excel CSV!
- **Smart CAD Recognition (`revit_read_linked_cad` v5.0)**:
  - Call `revit_read_linked_cad(dwg_path=..., summary_only=true, auto_recognize=true)` to get `suggested_x_grids_mm`/`suggested_y_grids_mm`, merged double-line wall centerlines (`detected_walls` with `p0`, `p1`, `thickness_mm`), and closed rectangular column boxes (`detected_columns` with `x_mm`, `y_mm`, `width_mm`, `depth_mm`) in one ultra-compact payload!
- **Civil Multi-Story RC Frame Workflow (`v4.5`)**:
  1. Create all levels & X/Y grids upfront via `revit_create_levels_grids(cleanup_default_levels=true)`.
  2. Build `1F` + standard floor `2F` cleanly with **`revit_create_columns(structural=true)`**, **`revit_create_foundations(auto_under_columns=true)`**, **`revit_create_beams`**, and **`revit_create_floor(structural=true, openings_mm=[...])`**.
  3. Replicate `2F` onto upper stories (`3F`..`6F`) in one call via **`revit_copy_level_elements(source_level="2F", target_levels=["3F","4F","5F","6F"])`** — prevents coordinate drift & LLM amnesia while cleanly rebinding base/top levels!
  4. Use **`revit_spatial_summary()`** anytime to inspect compact per-story counts, spans, and missing-member flags (`< 1k tokens`).
  5. Run **`revit_clash_check()`** alongside **`revit_audit_model()`** to catch beams crushing doors/windows, unsupported floating beam ends, columns blocking openings, floating upper columns, beam-stair collisions, and duplicate overlaps; export Excel-ready UTF-8-BOM takeoff via **`revit_export_bom_csv()`**.
- **CAD (.dwg/.dxf) First**: If a CAD drawing is available, call **`revit_read_linked_cad(dwg_path=..., summary_only=true)`** first to get layer names and `suggested_x_grids_mm`/`suggested_y_grids_mm`, then query wall/axis/column layers to model with 0.1mm precision!
- **NEVER Fake Trees/Columns/Railings/Steps with `DirectShape` / `OST_GenericModel`**: Always use **`revit_place_trees`**, **`revit_create_columns`**, **`revit_create_railing`**, **`revit_create_steps`**, **`revit_resolve_arch_family`** (16 China presets), or user-provided `.rfa` files via `revit_load_family`.
- **Exact 3D Alignment for Custom Loadable `.rfa` Families**: External porch/gate/canopy/stair `.rfa` files often have off-center origins. Always inspect with `revit_inspect_rfa` (read `alignment_hint` & `overall_solid_bbox_mm`), then align with **`revit_place_furniture(snap={...})`** or **`revit_align_element(element_id=..., snap={...})`** for 0.0mm wall & ground alignment!
- **Reshaping Floors & Cutting Stairwell Openings**: Revit 2018 API does not allow in-place Floor sketch editing — use **`revit_create_floor(replace_floor_id=..., points_mm=..., openings_mm=[...])`** or **`revit_cut_floor_opening`**.
- **Automatic Outward Bay Windows (`C5` / 飘窗)**: Keep `auto_orient_exterior=true` (default) in `revit_place_openings` (or pass explicit `exterior_dir=[dx,dy]`).
- **Final Deliverables (Rooms, Schedules, Sections, Sheets)**: Use **`revit_create_section`**, **`revit_create_rooms(auto_detect=true)`**, **`revit_create_schedule`** (`doors`/`windows`/`rooms`/`walls`/`columns`), and **`revit_create_sheet`** (`A0`–`A3` metric titleblock + automatic viewport grid layout).
- **Mandatory 14-Check QA Finish Gate**: Before declaring done, ALWAYS run `revit_fix_elevations()` -> `revit_auto_annotate_plan(...)` -> `revit_clash_check()` + `revit_audit_model()` (must pass 0 issues including `stair_floor_clashes`, `inverted_protruding_openings`, `generic_model_abuses`, and `incomplete_model_issues`) -> `revit_export_view(return_image=true)`.

## 1. Standard Modeling Workflow (Zero-Error Loop)
1. **Context First**: Call `revit_health` + `revit_summary` + `revit_query_elements(level="F2")` to read exact grid coordinates, level elevations, and existing elements in mm. Never guess origin coordinates.
2. **Read ALL Reference PDF Pages Upfront (Especially Site Plan & Roof Plan)**:
   - Always inspect the **Site Plan (总平面图)**, **Roof Plan (屋顶平面图)**, **all 4 Elevations**, and **Sections** *before* modeling roofs, columns, site, or furniture.
   - Map every room's exact `[X_min..X_max, Y_min..Y_max]` enclosed boundary from the Floor Plans before placing ANY furniture or plumbing fixture — never place indoor fixtures (beds, bathtubs, toilets, sofas) on open terraces or outdoor platforms!
   - Distinguish column subtypes per spec/elevations: **Full 2-story corner columns** (to eave), **Porch entrance columns** (no middle section, top flush under 2F balcony slab bottom), and **Open terrace corner columns** (no upper section, top flush with 2F railing).
3. **Inspect Unfamiliar Families Before Placing**: Always call `revit_inspect_rfa(path)` on third-party/teammate `.rfa` files to check:
   - `FamilyPlacementType` (`OneLevelBased` vs `OneLevelBasedHosted` vs wall-hosted);
   - Dummy host wall extrusions accidentally left inside Generic Model families (strip them in family doc before loading);
   - Exact local outward protrusion direction (`+Y` vs `-Y`) and `Z=0` baseline.
4. **Use Real Architectural Library Families & Asymmetric Compound Walls (v2.2)**:
   - NEVER fall back to bare template flush doors or blank fixed windows! Use **`revit_resolve_arch_family(role, load=True, ...)`** to resolve & load real China library families (`卷帘门`, `单扇平开窗2 - 带贴面`, `组合窗 - 三层三列/三层双列/双层单列`, `上悬窗 - 带贴面`, `双面嵌板镶玻璃门 3 - 带亮窗`, `双扇推拉门6 - 带亮窗`, `单嵌板木门`).
   - For exterior walls with separate structural core + exterior insulation/finish (e.g., `200mm core + 100mm exterior`), use **`revit_create_asymmetric_wall_type`** and place with `CoreCenterline` so outer dimensions hit `0 mm` error.
   - Assemble 1/4 decorative column modules strictly by corner topology (1/4 inner corner, 1/2 pilaster, 3/4 outer corner, 4/4 freestanding porch column) — never dump 4/4 blocks into interior corners.
   - For `240mm` thick roofs with eave top `+240mm` above wall level (e.g., `7200 → 7440`, `12000 → 12240`), set `Base Offset = 0` so the roof underside sits flush on the wall top with zero gap.
   - For multi-file comparison/reference inspection, ALWAYS use **`revit_inspect_rvt_readonly(path)`** (background `OpenDocumentFile` + `Close(false)`) instead of stacking multiple `revit_open_document` UI tabs (prevents Revit 2018 memory/disconnect crashes).
   - For site excavation & exterior annotation, use **`revit_create_topography_and_pad`**, **`revit_create_sloped_ramp`**, and **`revit_auto_annotate_plan`** (multi-tier exterior grid dimensions + door/window tags).
5. **Automated Pre-Export QA Audit (`revit_audit_model` + `revit_fix_elevations`)**:
   - Before exporting views, ALWAYS run **`revit_fix_elevations()`** (ensures all 4 N/S/E/W elevation cameras sit outside the full site/building bounding box with Far Clipping disabled) and **`revit_audit_model()`** to mathematically catch:
     - Floating furniture (no supporting slab underneath);
     - Outdoor/unroofed beds, bathtubs, toilets, or sofas;
     - Porch/terrace columns piercing upper balcony slabs;
     - Flat ramps whose Z-drop failed silently;
     - Windows taller than host walls or elevation markers cutting inside the building.
6. **Mandatory Multi-View + Close-Up Visual Verification**: Call `revit_export_view` in batch (`场地`, `B1/F1/F2/F3`, `南/北/东/西`, `1-1剖面图`, `{三维}`, plus close-up 3D checks of porch columns, terraces, and sunken garage ramps) and inspect EVERY PNG via `read_file` before reporting done.
7. **Silent Save**: Call `revit_save()` once verified.

## 2. Verified Revit 2018 Gotchas (Mitigated in v2.1)
- **`SlabShapeEditor` Silent Zero-Vertex Trap (CRITICAL)**: Calling `sse.Enable()` and immediately iterating `sse.SlabShapeVertices` iterates **0 vertices** (leaving every sloped ramp flat at its base level!). You MUST call **`doc.Regenerate()` AFTER `sse.Enable()`** before modifying vertices — or use the new **`revit_create_sloped_ramp`** tool which enforces this and verifies actual 3D Z-drop!
- **Default Template Elevation Markers Cut Large Buildings**: `DefaultCHSCHS.rte`'s built-in `北` and `东` elevation cameras sit at `~11–13m` (inside larger villas), slicing the building like a section; moving `ElevationMarker` alone does not always move a pinned `ViewSection.Origin`, and default `Far Clipping = 15m` clips deep stair towers. Always run **`revit_fix_elevations()`** (recreates cameras outside full site bounds & sets `VIEWER_BOUND_FAR_CLIPPING = 0`).
- **Custom Window `.rfa` Wall Cutting**: When creating custom windows from `公制窗.rft`, delete the template's default rectangular `Opening` and create a full-size matching `FamilyCreate.NewOpening(hostWall, curves)` (e.g., arched top for `C7`), and verify the host wall in the project extends to full double height with no duplicate upper-level wall blocking the opening.
- **RPC Trees in `ShadingWithEdges` Mode**: Default Revit `RPC 树` families render as giant 12m+ flat gray cross-planes that obscure facades. For clean 3D & Site Plan presentation, build lightweight 3D sculpted green foliage families using `NewRevolution` (avoid `NewBlend` which throws `InternalException` on coplanar loops) and hide `OST_Planting` in orthographic Elevation/Section views.
- **C# 5 / .NET 4.6 Rules in `revit_exec`**:
  - Use `doc.Application` (NOT `app`);
  - `SafeLoadFamily(path, sym, overwrite)` returns `Autodesk.Revit.DB.Family` (NOT `FamilySymbol` — extract symbol via `fam.GetFamilySymbolIds()` and call `fs.Activate()`);
  - Use `string.Format(...)` (no `$"..."`), explicit `x != null` (no `?.`), `Math.Sqrt(dx*dx + dy*dy)` (no `Math.Hypot`), `ViewFamily.ThreeDimensional` (no `ThreeD`), `Blend.BottomOffset/TopOffset` (no `FirstEnd/SecondEnd`).
- **Modal Warning / Error Hangs**: Fixed via `BridgeFailurePreprocessor : IFailuresPreprocessor` attached to every auto transaction — non-fatal warnings are deleted & returned in `warnings[]`; fatal errors roll back cleanly into `failure_errors[]` with zero modal popup freeze.
- **Type Catalog (`.txt`) Popups**: `SafeLoadFamily` / `revit_load_family` detects `.txt` and calls `doc.LoadFamilySymbol(...)` instead of triggering a modal dialog.
- **Windows GBK Stdio & System Proxy**: Both `revit2018_mcp.py` and `revit_cli.py` force UTF-8 stdio and `urllib.request.ProxyHandler({})` so Chinese family paths never crash and system proxies never reject `127.0.0.1`.
- **Floor Opening Coincident Boundary Degeneracy**: Extend wall-side opening edges `~50mm` into surrounding wall thickness and verify `area_cut_m2 > 0` from `revit_cut_floor_opening`.
- **Wall Flipping Flips Hosted Doors/Windows**: Always use `FlipWallKeepHosted(wall)` in `revit_exec`.
- **EngineeringPlan vs FloorPlan**: Always export/switch with `view_type="FloorPlan"` (`楼层平面`) for architectural plans.
- **Revit 2018 API Boundary (Railing Balusters)**: `RailingType.BalusterPlacement` was introduced in Revit 2019. Keep a pre-configured vertical-baluster railing type in a template `.rvt` and duplicate it.

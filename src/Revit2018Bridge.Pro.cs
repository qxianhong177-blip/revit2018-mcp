using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Structure;
using Autodesk.Revit.UI;

namespace Revit2018Bridge
{
    // =========================================================================
    // v4.0 Full-Lifecycle BIM Pro Endpoints (C# 5 / Revit 2018 API):
    //   1. /read_linked_cad  — Link/Read DWG/DXF CAD geometry & layers in mm
    //   2. /create_columns   — Batch native Arch/Structural Columns
    //   3. /create_railing   — Native Balcony/Terrace/Stair Railings
    //   4. /create_section   — Native Architectural Section Views (1-1剖面图)
    //   5. /create_rooms     — Batch Rooms (explicit or auto-detect) + Area Tags
    //   6. /create_schedule  — Native Door/Window/Room/Wall/Column Schedules
    //   7. /create_sheet     — One-Click Sheet Creation + Auto-Layout Viewports
    // =========================================================================
    public partial class BridgeEventHandler
    {
        // =====================================================================
        // 1. READ LINKED / IMPORTED CAD (.dwg / .dxf) GEOMETRY & LAYERS
        // =====================================================================
        private Dictionary<string, object> HandleReadLinkedCad(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };

            string dwgPath = GetString(payload, "dwg_path", null);
            int cadIdInt = GetInt(payload, "cad_id", -1);
            string levelName = GetString(payload, "level", null);
            double minLenMm = GetDouble(payload, "min_length_mm", 100.0);
            int maxSegs = Math.Max(10, GetInt(payload, "max_segments", 800));
            bool summaryOnly = GetBool(payload, "summary_only", false);

            var layerFilters = new List<string>();
            if (payload.ContainsKey("layer_filter") && payload["layer_filter"] is IEnumerable && !(payload["layer_filter"] is string))
            {
                foreach (object item in (IEnumerable)payload["layer_filter"])
                {
                    if (item != null && !string.IsNullOrWhiteSpace(item.ToString()))
                        layerFilters.Add(item.ToString().Trim());
                }
            }
            else
            {
                string singleLayer = GetString(payload, "layer_filter", null);
                if (!string.IsNullOrWhiteSpace(singleLayer)) layerFilters.Add(singleLayer.Trim());
            }

            ImportInstance cadInst = null;
            bool newlyLinked = false;
            var warnings = new List<string>();

            if (!string.IsNullOrEmpty(dwgPath))
            {
                if (!File.Exists(dwgPath))
                    return new Dictionary<string, object> { { "ok", false }, { "error", "CAD file not found: " + dwgPath } };

                View targetView = null;
                if (!string.IsNullOrEmpty(levelName))
                    targetView = RevitHelpers.FindView(doc, levelName, "FloorPlan", -1);
                if (targetView == null)
                    targetView = new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
                        .FirstOrDefault(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan);
                if (targetView == null)
                    return new Dictionary<string, object> { { "ok", false }, { "error", "No FloorPlan view found to link CAD onto." } };

                BridgeFailurePreprocessor pre;
                ElementId linkId = ElementId.InvalidElementId;
                using (var tx = RevitHelpers.StartSafeTx(doc, "Link CAD Drawing", out pre))
                {
                    DWGImportOptions opts = new DWGImportOptions();
                    opts.Unit = ImportUnit.Millimeter;
                    opts.Placement = ImportPlacement.Origin;
                    opts.ThisViewOnly = false;
                    opts.ColorMode = ImportColorMode.Preserved;
                    bool linked = doc.Link(dwgPath, opts, targetView, out linkId);
                    if (!linked || linkId == null || linkId == ElementId.InvalidElementId)
                    {
                        tx.RollBack();
                        return new Dictionary<string, object> { { "ok", false }, { "error", "Failed to link CAD file: " + dwgPath }, { "warnings", pre.Warnings }, { "failure_errors", pre.Errors } };
                    }
                    doc.Regenerate();
                    tx.Commit();
                }
                warnings.AddRange(pre.Warnings);
                cadInst = doc.GetElement(linkId) as ImportInstance;
                newlyLinked = true;
            }
            else
            {
                var allCads = new FilteredElementCollector(doc).OfClass(typeof(ImportInstance)).Cast<ImportInstance>().ToList();
                if (allCads.Count == 0)
                    return new Dictionary<string, object> { { "ok", false }, { "error", "No linked/imported CAD (ImportInstance) found in document. Pass dwg_path='C:\\path\\to\\plan.dwg' to link one automatically." } };
                cadInst = cadIdInt > 0
                    ? allCads.FirstOrDefault(c => c.Id.IntegerValue == cadIdInt)
                    : allCads.Last();
                if (cadInst == null)
                    return new Dictionary<string, object> { { "ok", false }, { "error", "ImportInstance not found: " + cadIdInt } };
            }

            // Traverse CAD geometry & accumulate layer statistics + segments
            var layerStats = new Dictionary<string, double[]>(StringComparer.OrdinalIgnoreCase); // [lines, arcs, totalLenM]
            var segs = new List<object>();
            var rawXCoords = new List<double>();
            var rawYCoords = new List<double>();
            double minX = 1e9, maxX = -1e9, minY = 1e9, maxY = -1e9;
            int totalMatched = 0;
            bool truncated = false;

            Options gOpt = new Options();
            gOpt.ComputeReferences = false;
            gOpt.IncludeNonVisibleObjects = false;
            GeometryElement rootGe = cadInst.get_Geometry(gOpt);
            if (rootGe != null)
            {
                var stack = new Stack<GeometryElement>();
                stack.Push(rootGe);
                while (stack.Count > 0)
                {
                    GeometryElement cur = stack.Pop();
                    if (cur == null) continue;
                    foreach (GeometryObject gObj in cur)
                    {
                        GeometryInstance gi = gObj as GeometryInstance;
                        if (gi != null)
                        {
                            GeometryElement sub = gi.GetInstanceGeometry();
                            if (sub != null) stack.Push(sub);
                            continue;
                        }

                        string layer = "0";
                        if (gObj.GraphicsStyleId != null && gObj.GraphicsStyleId != ElementId.InvalidElementId)
                        {
                            GraphicsStyle gs = doc.GetElement(gObj.GraphicsStyleId) as GraphicsStyle;
                            if (gs != null && gs.GraphicsStyleCategory != null) layer = gs.GraphicsStyleCategory.Name;
                        }
                        bool layerPass = layerFilters.Count == 0 || layerFilters.Any(f => layer.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0);

                        double[] stat;
                        if (!layerStats.TryGetValue(layer, out stat))
                        {
                            stat = new double[] { 0, 0, 0 };
                            layerStats[layer] = stat;
                        }

                        Line ln = gObj as Line;
                        if (ln != null)
                        {
                            XYZ p0 = ln.GetEndPoint(0), p1 = ln.GetEndPoint(1);
                            double x0 = RevitHelpers.ToMM(p0.X), y0 = RevitHelpers.ToMM(p0.Y);
                            double x1 = RevitHelpers.ToMM(p1.X), y1 = RevitHelpers.ToMM(p1.Y);
                            double len = Hypot2D(x1 - x0, y1 - y0);
                            stat[0] += 1;
                            stat[2] += len / 1000.0;
                            minX = Math.Min(minX, Math.Min(x0, x1)); maxX = Math.Max(maxX, Math.Max(x0, x1));
                            minY = Math.Min(minY, Math.Min(y0, y1)); maxY = Math.Max(maxY, Math.Max(y0, y1));

                            bool isAxisLayer = layer.IndexOf("AXIS", StringComparison.OrdinalIgnoreCase) >= 0
                                || layer.IndexOf("DOTE", StringComparison.OrdinalIgnoreCase) >= 0
                                || layer.IndexOf("GRID", StringComparison.OrdinalIgnoreCase) >= 0
                                || layer.Contains("轴");
                            if (len >= 2500.0 && (isAxisLayer || len >= 6000.0))
                            {
                                if (Math.Abs(x1 - x0) < 5.0) rawXCoords.Add(0.5 * (x0 + x1));
                                else if (Math.Abs(y1 - y0) < 5.0) rawYCoords.Add(0.5 * (y0 + y1));
                            }

                            if (layerPass && len >= minLenMm)
                            {
                                totalMatched++;
                                if (!summaryOnly)
                                {
                                    if (segs.Count < maxSegs)
                                    {
                                        segs.Add(new Dictionary<string, object>
                                        {
                                            { "type", "line" },
                                            { "layer", layer },
                                            { "p0", new double[] { Math.Round(x0, 1), Math.Round(y0, 1) } },
                                            { "p1", new double[] { Math.Round(x1, 1), Math.Round(y1, 1) } },
                                            { "len_mm", Math.Round(len, 1) }
                                        });
                                    }
                                    else truncated = true;
                                }
                            }
                            continue;
                        }

                        Arc arc = gObj as Arc;
                        if (arc != null)
                        {
                            double len = RevitHelpers.ToMM(arc.Length);
                            stat[1] += 1;
                            stat[2] += len / 1000.0;
                            if (arc.IsBound)
                            {
                                XYZ p0 = arc.GetEndPoint(0), p1 = arc.GetEndPoint(1), pm = arc.Evaluate(0.5, true);
                                double x0 = RevitHelpers.ToMM(p0.X), y0 = RevitHelpers.ToMM(p0.Y);
                                double x1 = RevitHelpers.ToMM(p1.X), y1 = RevitHelpers.ToMM(p1.Y);
                                double xm = RevitHelpers.ToMM(pm.X), ym = RevitHelpers.ToMM(pm.Y);
                                minX = Math.Min(minX, Math.Min(x0, Math.Min(x1, xm)));
                                maxX = Math.Max(maxX, Math.Max(x0, Math.Max(x1, xm)));
                                minY = Math.Min(minY, Math.Min(y0, Math.Min(y1, ym)));
                                maxY = Math.Max(maxY, Math.Max(y0, Math.Max(y1, ym)));
                                if (layerPass && len >= minLenMm)
                                {
                                    totalMatched++;
                                    if (!summaryOnly)
                                    {
                                        if (segs.Count < maxSegs)
                                        {
                                            segs.Add(new Dictionary<string, object>
                                            {
                                                { "type", "arc" },
                                                { "layer", layer },
                                                { "p0", new double[] { Math.Round(x0, 1), Math.Round(y0, 1) } },
                                                { "p1", new double[] { Math.Round(x1, 1), Math.Round(y1, 1) } },
                                                { "mid", new double[] { Math.Round(xm, 1), Math.Round(ym, 1) } },
                                                { "radius_mm", Math.Round(RevitHelpers.ToMM(arc.Radius), 1) }
                                            });
                                        }
                                        else truncated = true;
                                    }
                                }
                            }
                            continue;
                        }

                        PolyLine pl = gObj as PolyLine;
                        if (pl != null)
                        {
                            IList<XYZ> coords = pl.GetCoordinates();
                            for (int i = 0; i + 1 < coords.Count; i++)
                            {
                                double x0 = RevitHelpers.ToMM(coords[i].X), y0 = RevitHelpers.ToMM(coords[i].Y);
                                double x1 = RevitHelpers.ToMM(coords[i + 1].X), y1 = RevitHelpers.ToMM(coords[i + 1].Y);
                                double len = Hypot2D(x1 - x0, y1 - y0);
                                stat[0] += 1;
                                stat[2] += len / 1000.0;
                                minX = Math.Min(minX, Math.Min(x0, x1)); maxX = Math.Max(maxX, Math.Max(x0, x1));
                                minY = Math.Min(minY, Math.Min(y0, y1)); maxY = Math.Max(maxY, Math.Max(y0, y1));
                                if (layerPass && len >= minLenMm)
                                {
                                    totalMatched++;
                                    if (!summaryOnly)
                                    {
                                        if (segs.Count < maxSegs)
                                        {
                                            segs.Add(new Dictionary<string, object>
                                            {
                                                { "type", "line" },
                                                { "layer", layer },
                                                { "p0", new double[] { Math.Round(x0, 1), Math.Round(y0, 1) } },
                                                { "p1", new double[] { Math.Round(x1, 1), Math.Round(y1, 1) } },
                                                { "len_mm", Math.Round(len, 1) }
                                            });
                                        }
                                        else truncated = true;
                                    }
                                }
                            }
                        }
                    }
                }
            }

            var layersOut = new Dictionary<string, object>();
            foreach (var kv in layerStats.OrderByDescending(k => k.Value[0] + k.Value[1]))
            {
                layersOut[kv.Key] = new Dictionary<string, object>
                {
                    { "lines", (int)kv.Value[0] },
                    { "arcs", (int)kv.Value[1] },
                    { "total_length_m", Math.Round(kv.Value[2], 2) }
                };
            }

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "cad_id", cadInst.Id.IntegerValue },
                { "cad_name", cadInst.Name },
                { "newly_linked", newlyLinked },
                { "bounds_mm", minX < maxX ? new double[] { Math.Round(minX, 1), Math.Round(minY, 1), Math.Round(maxX, 1), Math.Round(maxY, 1) } : null },
                { "layer_count", layersOut.Count },
                { "layers_summary", layersOut },
                { "suggested_x_grids_mm", ClusterCoords1D(rawXCoords, 15.0) },
                { "suggested_y_grids_mm", ClusterCoords1D(rawYCoords, 15.0) },
                { "matched_segments", totalMatched },
                { "returned_segments", segs.Count },
                { "truncated", truncated },
                { "segments", segs },
                { "warnings", warnings }
            };
        }

        private static List<double> ClusterCoords1D(List<double> vals, double tolMm)
        {
            var res = new List<double>();
            if (vals == null || vals.Count == 0) return res;
            vals.Sort();
            double sum = vals[0];
            int cnt = 1;
            for (int i = 1; i < vals.Count; i++)
            {
                if (vals[i] - (sum / cnt) <= tolMm)
                {
                    sum += vals[i];
                    cnt++;
                }
                else
                {
                    res.Add(Math.Round(sum / cnt, 1));
                    sum = vals[i];
                    cnt = 1;
                }
            }
            res.Add(Math.Round(sum / cnt, 1));
            return res.Take(40).ToList();
        }

        // =====================================================================
        // 2. BATCH NATIVE ARCHITECTURAL / STRUCTURAL COLUMNS
        // =====================================================================
        private Dictionary<string, object> HandleCreateColumns(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };
            var items = GetDictList(payload, "columns");
            if (items.Count == 0) return new Dictionary<string, object> { { "ok", false }, { "error", "columns array is empty." } };

            string batchId = MakeBatchId(payload, "cols");
            string defBaseLv = GetString(payload, "base_level", "1F");
            string defTopLv = GetString(payload, "top_level", "2F");
            string defShape = GetString(payload, "shape", "rect");
            string rectRfa = GetString(payload, "rect_rfa_path", null);
            string roundRfa = GetString(payload, "round_rfa_path", null);

            var createdIds = new List<ElementId>();
            var colsOut = new List<object>();

            BridgeFailurePreprocessor pre;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Create Columns Batch", out pre))
            {
                foreach (var it in items)
                {
                    double xMm = GetDouble(it, "x_mm", 0.0);
                    double yMm = GetDouble(it, "y_mm", 0.0);
                    string bLvName = GetString(it, "base_level", defBaseLv);
                    string tLvName = GetString(it, "top_level", defTopLv);
                    double baseOffMm = GetDouble(it, "base_offset_mm", 0.0);
                    double topOffMm = GetDouble(it, "top_offset_mm", 0.0);
                    double rotDeg = GetDouble(it, "rotate_deg", 0.0);
                    bool isStruct = GetBool(it, "structural", false);
                    string shape = GetString(it, "shape", defShape);
                    int symIdInt = GetInt(it, "symbol_id", -1);
                    string famName = GetString(it, "family_name", null);
                    double? wMm = GetNullableDouble(it, "width_mm");
                    double? dMm = GetNullableDouble(it, "depth_mm");
                    double? diaMm = GetNullableDouble(it, "diameter_mm");

                    Level lvBase = RevitHelpers.GetLevel(doc, bLvName)
                        ?? RevitHelpers.GetLevel(doc, "1F") ?? RevitHelpers.GetLevel(doc, "F1");
                    if (lvBase == null) throw new Exception("Base level not found: " + bLvName);
                    Level lvTop = !string.IsNullOrEmpty(tLvName) ? RevitHelpers.GetLevel(doc, tLvName) : null;

                    FamilySymbol sym = null;
                    if (symIdInt > 0) sym = doc.GetElement(new ElementId(symIdInt)) as FamilySymbol;

                    var colCats = new ElementMulticategoryFilter(new BuiltInCategory[] { BuiltInCategory.OST_Columns, BuiltInCategory.OST_StructuralColumns });
                    if (sym == null)
                    {
                        var loadedCols = new FilteredElementCollector(doc).WherePasses(colCats).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>().ToList();
                        if (!string.IsNullOrEmpty(famName))
                            sym = loadedCols.FirstOrDefault(s => s.FamilyName.IndexOf(famName, StringComparison.OrdinalIgnoreCase) >= 0 || s.Name.IndexOf(famName, StringComparison.OrdinalIgnoreCase) >= 0);
                        if (sym == null)
                        {
                            bool wantRound = string.Equals(shape, "round", StringComparison.OrdinalIgnoreCase) || diaMm.HasValue;
                            sym = loadedCols.FirstOrDefault(s => wantRound
                                ? (s.FamilyName.Contains("圆") || s.FamilyName.IndexOf("Round", StringComparison.OrdinalIgnoreCase) >= 0)
                                : (s.FamilyName.Contains("矩") || s.FamilyName.Contains("方") || s.FamilyName.IndexOf("Rect", StringComparison.OrdinalIgnoreCase) >= 0));
                            if (sym == null)
                            {
                                string tryRfa = wantRound ? roundRfa : rectRfa;
                                if (!string.IsNullOrEmpty(tryRfa) && File.Exists(tryRfa))
                                {
                                    Family fam = RevitHelpers.SafeLoadFamily(doc, tryRfa, null, false);
                                    if (fam != null)
                                    {
                                        foreach (ElementId sid in fam.GetFamilySymbolIds())
                                        {
                                            sym = doc.GetElement(sid) as FamilySymbol;
                                            if (sym != null) break;
                                        }
                                    }
                                }
                            }
                            if (sym == null) sym = loadedCols.FirstOrDefault();
                        }
                    }
                    if (sym == null)
                        throw new Exception("No Column family loaded or found in library. Load a column .rfa via revit_resolve_arch_family(role='arch_column_rect', load=true).");

                    // Optional parametric resize into a clean duplicated type
                    if (wMm.HasValue || dMm.HasValue || diaMm.HasValue)
                    {
                        string newTName = diaMm.HasValue
                            ? string.Format("D{0}", Math.Round(diaMm.Value))
                            : string.Format("{0}x{1}", Math.Round(wMm.GetValueOrDefault(400)), Math.Round(dMm.GetValueOrDefault(wMm.GetValueOrDefault(400))));
                        sym = RevitHelpers.DupOrGet(doc, sym.Id.IntegerValue, newTName) ?? sym;
                        if (diaMm.HasValue)
                        {
                            if (!RevitHelpers.SetMM(sym, "直径", diaMm.Value))
                                if (!RevitHelpers.SetMM(sym, "Diameter", diaMm.Value))
                                    if (!RevitHelpers.SetMM(sym, "半径", diaMm.Value * 0.5))
                                        RevitHelpers.SetMM(sym, "Radius", diaMm.Value * 0.5);
                        }
                        if (wMm.HasValue)
                        {
                            if (!RevitHelpers.SetMM(sym, "宽度", wMm.Value))
                                if (!RevitHelpers.SetMM(sym, "Width", wMm.Value))
                                    RevitHelpers.SetMM(sym, "b", wMm.Value);
                        }
                        if (dMm.HasValue || wMm.HasValue)
                        {
                            double dv = dMm.GetValueOrDefault(wMm.GetValueOrDefault(400));
                            if (!RevitHelpers.SetMM(sym, "深度", dv))
                                if (!RevitHelpers.SetMM(sym, "Depth", dv))
                                    if (!RevitHelpers.SetMM(sym, "高度", dv))
                                        RevitHelpers.SetMM(sym, "h", dv);
                        }
                    }
                    if (!sym.IsActive) sym.Activate();

                    StructuralType stType = (isStruct || (sym.Category != null && sym.Category.Id.IntegerValue == (int)BuiltInCategory.OST_StructuralColumns))
                        ? StructuralType.Column
                        : StructuralType.NonStructural;
                    XYZ pt = new XYZ(RevitHelpers.MM(xMm), RevitHelpers.MM(yMm), lvBase.Elevation);
                    FamilyInstance fi = doc.Create.NewFamilyInstance(pt, sym, lvBase, stType);

                    if (lvTop != null)
                    {
                        Parameter tp = fi.get_Parameter(BuiltInParameter.FAMILY_TOP_LEVEL_PARAM);
                        if (tp != null && !tp.IsReadOnly) try { tp.Set(lvTop.Id); } catch { }
                    }
                    Parameter bo = fi.get_Parameter(BuiltInParameter.FAMILY_BASE_LEVEL_OFFSET_PARAM);
                    if (bo != null && !bo.IsReadOnly) try { bo.Set(RevitHelpers.MM(baseOffMm)); } catch { }
                    Parameter to = fi.get_Parameter(BuiltInParameter.FAMILY_TOP_LEVEL_OFFSET_PARAM);
                    if (to != null && !to.IsReadOnly) try { to.Set(RevitHelpers.MM(topOffMm)); } catch { }

                    if (Math.Abs(rotDeg) > 0.01) RevitHelpers.RotateDeg(doc, fi, rotDeg);

                    createdIds.Add(fi.Id);
                    doc.Regenerate();
                    BoundingBoxXYZ cbb = fi.get_BoundingBox(null);
                    colsOut.Add(new Dictionary<string, object>
                    {
                        { "id", fi.Id.IntegerValue },
                        { "symbol", sym.FamilyName + " :: " + sym.Name },
                        { "min_mm", cbb != null ? new double[] { RevitHelpers.ToMM(cbb.Min.X), RevitHelpers.ToMM(cbb.Min.Y), RevitHelpers.ToMM(cbb.Min.Z) } : null },
                        { "max_mm", cbb != null ? new double[] { RevitHelpers.ToMM(cbb.Max.X), RevitHelpers.ToMM(cbb.Max.Y), RevitHelpers.ToMM(cbb.Max.Z) } : null }
                    });
                }

                TagBatch(doc, createdIds, batchId);
                doc.Regenerate();
                tx.Commit();
            }

            return new Dictionary<string, object>
            {
                { "ok", pre.Errors.Count == 0 },
                { "batch_id", batchId },
                { "created_count", createdIds.Count },
                { "columns", colsOut },
                { "warnings", pre.Warnings },
                { "failure_errors", pre.Errors }
            };
        }

        // =====================================================================
        // 3. NATIVE BALCONY / TERRACE / STAIR RAILINGS
        // =====================================================================
        private Dictionary<string, object> HandleCreateRailing(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };

            string batchId = MakeBatchId(payload, "rail");
            int stairIdInt = GetInt(payload, "stair_id", -1);
            string rtName = GetString(payload, "railing_type", null);
            string lvName = GetString(payload, "level", "2F");
            bool closed = GetBool(payload, "closed", false);
            double offsetMm = GetDouble(payload, "offset_mm", 0.0);

            var allRTypes = new FilteredElementCollector(doc).OfClass(typeof(RailingType)).Cast<RailingType>().ToList();
            if (allRTypes.Count == 0)
                return new Dictionary<string, object> { { "ok", false }, { "error", "No RailingType found in document." } };
            RailingType rType = !string.IsNullOrEmpty(rtName)
                ? (allRTypes.FirstOrDefault(x => x.Name == rtName) ?? allRTypes.FirstOrDefault(x => x.Name.IndexOf(rtName, StringComparison.OrdinalIgnoreCase) >= 0) ?? allRTypes.First())
                : allRTypes.First();

            var createdIds = new List<ElementId>();
            double totalLenMm = 0.0;

            BridgeFailurePreprocessor pre;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Create Railing", out pre))
            {
                if (stairIdInt > 0)
                {
                    string posStr = GetString(payload, "position", "treads");
                    RailingPlacementPosition pos = string.Equals(posStr, "stringer", StringComparison.OrdinalIgnoreCase)
                        ? RailingPlacementPosition.Stringer
                        : RailingPlacementPosition.Treads;
                    ICollection<ElementId> rIds = Railing.Create(doc, new ElementId(stairIdInt), rType.Id, pos);
                    if (rIds != null) createdIds.AddRange(rIds);
                }
                else
                {
                    var pts = GetPoints2D(payload, "points_mm");
                    if (pts.Count < 2)
                        return new Dictionary<string, object> { { "ok", false }, { "error", "Provide either points_mm (>= 2 vertices) or stair_id." } };

                    Level lv = RevitHelpers.GetLevel(doc, lvName);
                    if (lv == null) return new Dictionary<string, object> { { "ok", false }, { "error", "Level not found: " + lvName } };

                    CurveLoop cl = new CurveLoop();
                    int segCount = closed ? pts.Count : (pts.Count - 1);
                    for (int i = 0; i < segCount; i++)
                    {
                        double[] a = pts[i], b = pts[(i + 1) % pts.Count];
                        double segLen = Hypot2D(b[0] - a[0], b[1] - a[1]);
                        if (segLen < 10.0) continue;
                        totalLenMm += segLen;
                        cl.Append(Line.CreateBound(RevitHelpers.PT(a[0], a[1], 0), RevitHelpers.PT(b[0], b[1], 0)));
                    }
                    Railing rail = Railing.Create(doc, cl, rType.Id, lv.Id);
                    if (rail != null)
                    {
                        if (Math.Abs(offsetMm) > 0.1)
                        {
                            Parameter op = rail.LookupParameter("底部偏移") ?? rail.LookupParameter("Base Offset");
                            if (op != null && !op.IsReadOnly && op.StorageType == StorageType.Double)
                                try { op.Set(RevitHelpers.MM(offsetMm)); } catch { }
                        }
                        createdIds.Add(rail.Id);
                    }
                }

                TagBatch(doc, createdIds, batchId);
                doc.Regenerate();
                tx.Commit();
            }

            return new Dictionary<string, object>
            {
                { "ok", pre.Errors.Count == 0 && createdIds.Count > 0 },
                { "batch_id", batchId },
                { "railing_ids", createdIds.Select(x => x.IntegerValue).ToList() },
                { "railing_type", rType.Name },
                { "total_length_mm", Math.Round(totalLenMm, 1) },
                { "warnings", pre.Warnings },
                { "failure_errors", pre.Errors }
            };
        }

        // =====================================================================
        // 4. NATIVE ARCHITECTURAL SECTION VIEW (1-1剖面图)
        // =====================================================================
        private Dictionary<string, object> HandleCreateSection(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };
            double[] p0 = GetDoubleArray(payload, "p0");
            double[] p1 = GetDoubleArray(payload, "p1");
            if (p0.Length < 2 || p1.Length < 2)
                return new Dictionary<string, object> { { "ok", false }, { "error", "p0 [x0,y0] and p1 [x1,y1] cut line endpoints in mm are required." } };

            string secName = GetString(payload, "name", "1-1剖面图");
            double depthMm = Math.Max(500.0, GetDouble(payload, "depth_mm", 8000.0));
            int scale = Math.Max(1, GetInt(payload, "scale", 100));
            bool hidePlant = GetBool(payload, "hide_planting", true);
            double[] lookArr = GetDoubleArray(payload, "look_dir");
            double? minZOpt = GetNullableDouble(payload, "min_z_mm");
            double? maxZOpt = GetNullableDouble(payload, "max_z_mm");

            double lineDx = p1[0] - p0[0], lineDy = p1[1] - p0[1];
            double lineLen = Hypot2D(lineDx, lineDy);
            if (lineLen < 200.0)
                return new Dictionary<string, object> { { "ok", false }, { "error", "Cut line p0->p1 is too short (< 200mm)." } };

            double midX = 0.5 * (p0[0] + p1[0]), midY = 0.5 * (p0[1] + p1[1]);
            // Unit vector along cut line & its perpendicular candidate
            double lx = lineDx / lineLen, ly = lineDy / lineLen;
            double candX = -ly, candY = lx;

            // Compute model Z range and XY centroid for automatic look_dir & vertical crop
            double mMinZ = 1e9, mMaxZ = -1e9, bMinX = 1e9, bMaxX = -1e9, bMinY = 1e9, bMaxY = -1e9;
            foreach (Element e in new FilteredElementCollector(doc)
                .WherePasses(new ElementMulticategoryFilter(new BuiltInCategory[] { BuiltInCategory.OST_Walls, BuiltInCategory.OST_Roofs, BuiltInCategory.OST_Floors }))
                .WhereElementIsNotElementType())
            {
                BoundingBoxXYZ bb = e.get_BoundingBox(null);
                if (bb == null) continue;
                mMinZ = Math.Min(mMinZ, RevitHelpers.ToMM(bb.Min.Z)); mMaxZ = Math.Max(mMaxZ, RevitHelpers.ToMM(bb.Max.Z));
                bMinX = Math.Min(bMinX, RevitHelpers.ToMM(bb.Min.X)); bMaxX = Math.Max(bMaxX, RevitHelpers.ToMM(bb.Max.X));
                bMinY = Math.Min(bMinY, RevitHelpers.ToMM(bb.Min.Y)); bMaxY = Math.Max(bMaxY, RevitHelpers.ToMM(bb.Max.Y));
            }
            if (mMinZ > mMaxZ) { mMinZ = -1000.0; mMaxZ = 10000.0; }
            double minZ = minZOpt.HasValue ? minZOpt.Value : (mMinZ - 1500.0);
            double maxZ = maxZOpt.HasValue ? maxZOpt.Value : (mMaxZ + 2000.0);

            double lookX, lookY;
            if (lookArr.Length >= 2 && Hypot2D(lookArr[0], lookArr[1]) > 1e-6)
            {
                double dot = lookArr[0] * candX + lookArr[1] * candY;
                if (dot >= 0) { lookX = candX; lookY = candY; }
                else { lookX = -candX; lookY = -candY; }
            }
            else
            {
                double bCx = bMinX < bMaxX ? 0.5 * (bMinX + bMaxX) : midX;
                double bCy = bMinY < bMaxY ? 0.5 * (bMinY + bMaxY) : midY;
                double dot = (bCx - midX) * candX + (bCy - midY) * candY;
                if (dot >= 0) { lookX = candX; lookY = candY; }
                else { lookX = -candX; lookY = -candY; }
            }

            ViewFamilyType secVft = new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType))
                .Cast<ViewFamilyType>().FirstOrDefault(v => v.ViewFamily == ViewFamily.Section);
            if (secVft == null)
                return new Dictionary<string, object> { { "ok", false }, { "error", "No Section ViewFamilyType found in document." } };

            // Verified right-handed Revit ViewSection Transform:
            // BasisZ = lookDir (into screen), BasisY = Up (0,0,1), BasisX = BasisY x BasisZ (det = +1)
            XYZ basisZ = new XYZ(lookX, lookY, 0.0).Normalize();
            XYZ basisY = XYZ.BasisZ;
            XYZ basisX = basisY.CrossProduct(basisZ).Normalize();

            Transform t = Transform.Identity;
            t.Origin = RevitHelpers.PT(midX, midY, 0.0);
            t.BasisX = basisX;
            t.BasisY = basisY;
            t.BasisZ = basisZ;

            BoundingBoxXYZ sbox = new BoundingBoxXYZ();
            sbox.Transform = t;
            sbox.Min = new XYZ(RevitHelpers.MM(-0.5 * lineLen), RevitHelpers.MM(minZ), 0.0);
            sbox.Max = new XYZ(RevitHelpers.MM(0.5 * lineLen), RevitHelpers.MM(maxZ), RevitHelpers.MM(depthMm));
            for (int i = 0; i < 3; i++) { sbox.set_MinEnabled(i, true); sbox.set_MaxEnabled(i, true); }

            ViewSection vs = null;
            BridgeFailurePreprocessor pre;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Create Section View", out pre))
            {
                vs = ViewSection.CreateSection(doc, secVft.Id, sbox);
                if (!string.IsNullOrEmpty(secName))
                {
                    // Make unique if a view with that name already exists
                    string finalName = secName;
                    var existingNames = new HashSet<string>(new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Select(v => v.Name), StringComparer.OrdinalIgnoreCase);
                    int suffix = 2;
                    while (existingNames.Contains(finalName)) { finalName = secName + "_" + suffix; suffix++; }
                    try { vs.Name = finalName; } catch { }
                }
                vs.Scale = scale;
                vs.DetailLevel = ViewDetailLevel.Fine;
                vs.DisplayStyle = DisplayStyle.ShadingWithEdges;
                if (hidePlant)
                {
                    try { vs.SetCategoryHidden(new ElementId(BuiltInCategory.OST_Planting), true); } catch { }
                }
                doc.Regenerate();
                tx.Commit();
            }

            return new Dictionary<string, object>
            {
                { "ok", pre.Errors.Count == 0 && vs != null },
                { "view_id", vs != null ? vs.Id.IntegerValue : -1 },
                { "view_name", vs != null ? vs.Name : null },
                { "look_dir", new double[] { Math.Round(lookX, 3), Math.Round(lookY, 3) } },
                { "z_range_mm", new double[] { Math.Round(minZ, 1), Math.Round(maxZ, 1) } },
                { "depth_mm", depthMm },
                { "scale", scale },
                { "warnings", pre.Warnings },
                { "failure_errors", pre.Errors }
            };
        }

        // =====================================================================
        // 5. BATCH ROOMS & ROOM AREA TAGS
        // =====================================================================
        private Dictionary<string, object> HandleCreateRooms(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };
            string batchId = MakeBatchId(payload, "rooms");
            string lvName = GetString(payload, "level", "1F");
            string viewName = GetString(payload, "view_name", null);
            bool autoDetect = GetBool(payload, "auto_detect", false);
            bool tagRooms = GetBool(payload, "tag_rooms", true);
            string roomTagRfa = GetString(payload, "room_tag_rfa", null);
            var reqRooms = GetDictList(payload, "rooms");

            Level lv = RevitHelpers.GetLevel(doc, lvName);
            if (lv == null) return new Dictionary<string, object> { { "ok", false }, { "error", "Level not found: " + lvName } };

            ViewPlan vp = !string.IsNullOrEmpty(viewName)
                ? (RevitHelpers.FindView(doc, viewName, "FloorPlan", -1) as ViewPlan)
                : new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
                    .FirstOrDefault(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan && v.GenLevel != null && v.GenLevel.Id == lv.Id);

            var createdIds = new List<ElementId>();
            var roomsOut = new List<object>();
            int tagsCreated = 0;

            BridgeFailurePreprocessor pre;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Create Rooms and Tags", out pre))
            {
                FamilySymbol areaTagSym = null;
                if (tagRooms && !string.IsNullOrEmpty(roomTagRfa) && File.Exists(roomTagRfa))
                {
                    Family fam = RevitHelpers.SafeLoadFamily(doc, roomTagRfa, null, false);
                    if (fam != null)
                    {
                        foreach (ElementId sid in fam.GetFamilySymbolIds())
                        {
                            areaTagSym = doc.GetElement(sid) as FamilySymbol;
                            if (areaTagSym != null) break;
                        }
                    }
                }

                Action<Room, double, double> maybeTag = (rm, xMm, yMm) =>
                {
                    if (!tagRooms || vp == null || rm == null) return;
                    try
                    {
                        RoomTag rt = doc.Create.NewRoomTag(new LinkElementId(rm.Id), new UV(RevitHelpers.MM(xMm), RevitHelpers.MM(yMm)), vp.Id);
                        if (rt != null)
                        {
                            if (areaTagSym != null)
                            {
                                try { rt.ChangeTypeId(areaTagSym.Id); } catch { }
                            }
                            tagsCreated++;
                        }
                    }
                    catch { }
                };

                if (reqRooms.Count > 0)
                {
                    foreach (var it in reqRooms)
                    {
                        double xMm = GetDouble(it, "x_mm", 0.0);
                        double yMm = GetDouble(it, "y_mm", 0.0);
                        string rName = GetString(it, "name", null);
                        string rNum = GetString(it, "number", null);
                        Room rm = doc.Create.NewRoom(lv, new UV(RevitHelpers.MM(xMm), RevitHelpers.MM(yMm)));
                        if (rm != null)
                        {
                            if (!string.IsNullOrEmpty(rName)) rm.Name = rName;
                            if (!string.IsNullOrEmpty(rNum)) rm.Number = rNum;
                            createdIds.Add(rm.Id);
                            doc.Regenerate();
                            maybeTag(rm, xMm, yMm);
                            roomsOut.Add(new Dictionary<string, object>
                            {
                                { "id", rm.Id.IntegerValue },
                                { "name", rm.Name },
                                { "number", rm.Number },
                                { "area_m2", Math.Round(rm.Area * 0.092903, 2) },
                                { "pt_mm", new double[] { Math.Round(xMm, 1), Math.Round(yMm, 1) } }
                            });
                        }
                    }
                }
                else if (autoDetect || reqRooms.Count == 0)
                {
                    PlanTopology pt = doc.get_PlanTopology(lv);
                    if (pt != null)
                    {
                        foreach (PlanCircuit pc in pt.Circuits)
                        {
                            if (pc == null || pc.IsRoomLocated) continue;
                            Room rm = doc.Create.NewRoom(null, pc);
                            if (rm != null)
                            {
                                createdIds.Add(rm.Id);
                                doc.Regenerate();
                                LocationPoint lp = rm.Location as LocationPoint;
                                double cx = lp != null ? RevitHelpers.ToMM(lp.Point.X) : 0;
                                double cy = lp != null ? RevitHelpers.ToMM(lp.Point.Y) : 0;
                                maybeTag(rm, cx, cy);
                                roomsOut.Add(new Dictionary<string, object>
                                {
                                    { "id", rm.Id.IntegerValue },
                                    { "name", rm.Name },
                                    { "number", rm.Number },
                                    { "area_m2", Math.Round(rm.Area * 0.092903, 2) },
                                    { "pt_mm", new double[] { Math.Round(cx, 1), Math.Round(cy, 1) } }
                                });
                            }
                        }
                    }
                }

                TagBatch(doc, createdIds, batchId);
                doc.Regenerate();
                tx.Commit();
            }

            return new Dictionary<string, object>
            {
                { "ok", pre.Errors.Count == 0 },
                { "batch_id", batchId },
                { "level", lv.Name },
                { "created_count", createdIds.Count },
                { "tags_created", tagsCreated },
                { "rooms", roomsOut },
                { "warnings", pre.Warnings },
                { "failure_errors", pre.Errors }
            };
        }

        // =====================================================================
        // 6. NATIONAL-STANDARD DOOR / WINDOW / ROOM / WALL / COLUMN SCHEDULES
        // =====================================================================
        private Dictionary<string, object> HandleCreateSchedule(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };
            string catKey = (GetString(payload, "category", "doors") ?? "doors").Trim().ToLowerInvariant();
            string customName = GetString(payload, "name", null);
            bool hasItemize = payload.ContainsKey("itemize_every_instance");

            BuiltInCategory bic;
            string defaultName;
            bool defaultItemize;
            BuiltInParameter[] wantParams;
            bool addCountField = true;

            if (catKey == "windows" || catKey == "window" || catKey == "窗")
            {
                bic = BuiltInCategory.OST_Windows;
                defaultName = "窗明细表";
                defaultItemize = false;
                wantParams = new BuiltInParameter[]
                {
                    BuiltInParameter.ALL_MODEL_TYPE_MARK,
                    BuiltInParameter.ELEM_FAMILY_AND_TYPE_PARAM,
                    BuiltInParameter.WINDOW_WIDTH,
                    BuiltInParameter.WINDOW_HEIGHT,
                    BuiltInParameter.FAMILY_WIDTH_PARAM,
                    BuiltInParameter.FAMILY_HEIGHT_PARAM,
                    BuiltInParameter.SCHEDULE_LEVEL_PARAM
                };
            }
            else if (catKey == "rooms" || catKey == "room" || catKey == "房间")
            {
                bic = BuiltInCategory.OST_Rooms;
                defaultName = "房间面积明细表";
                defaultItemize = true;
                addCountField = false;
                wantParams = new BuiltInParameter[]
                {
                    BuiltInParameter.ROOM_NUMBER,
                    BuiltInParameter.ROOM_NAME,
                    BuiltInParameter.LEVEL_NAME,
                    BuiltInParameter.ROOM_AREA
                };
            }
            else if (catKey == "walls" || catKey == "wall" || catKey == "墙")
            {
                bic = BuiltInCategory.OST_Walls;
                defaultName = "墙体工程量明细表";
                defaultItemize = false;
                wantParams = new BuiltInParameter[]
                {
                    BuiltInParameter.ELEM_FAMILY_AND_TYPE_PARAM,
                    BuiltInParameter.WALL_BASE_CONSTRAINT,
                    BuiltInParameter.HOST_AREA_COMPUTED,
                    BuiltInParameter.HOST_VOLUME_COMPUTED
                };
            }
            else if (catKey == "columns" || catKey == "column" || catKey == "柱")
            {
                bic = BuiltInCategory.OST_Columns;
                defaultName = "柱明细表";
                defaultItemize = false;
                wantParams = new BuiltInParameter[]
                {
                    BuiltInParameter.ELEM_FAMILY_AND_TYPE_PARAM,
                    BuiltInParameter.FAMILY_BASE_LEVEL_PARAM,
                    BuiltInParameter.FAMILY_TOP_LEVEL_PARAM
                };
            }
            else
            {
                bic = BuiltInCategory.OST_Doors;
                defaultName = "门明细表";
                defaultItemize = false;
                wantParams = new BuiltInParameter[]
                {
                    BuiltInParameter.ALL_MODEL_TYPE_MARK,
                    BuiltInParameter.ELEM_FAMILY_AND_TYPE_PARAM,
                    BuiltInParameter.DOOR_WIDTH,
                    BuiltInParameter.DOOR_HEIGHT,
                    BuiltInParameter.FAMILY_WIDTH_PARAM,
                    BuiltInParameter.FAMILY_HEIGHT_PARAM,
                    BuiltInParameter.SCHEDULE_LEVEL_PARAM
                };
            }

            string schedName = string.IsNullOrEmpty(customName) ? defaultName : customName;
            bool itemize = hasItemize ? GetBool(payload, "itemize_every_instance", defaultItemize) : defaultItemize;

            ViewSchedule vs = null;
            var addedFieldNames = new List<string>();
            BridgeFailurePreprocessor pre;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Create Schedule", out pre))
            {
                vs = ViewSchedule.CreateSchedule(doc, new ElementId(bic));
                var existingNames = new HashSet<string>(new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>().Select(v => v.Name), StringComparer.OrdinalIgnoreCase);
                string finalName = schedName;
                int sfx = 2;
                while (existingNames.Contains(finalName)) { finalName = schedName + "_" + sfx; sfx++; }
                try { vs.Name = finalName; } catch { }

                ScheduleDefinition def = vs.Definition;
                IList<SchedulableField> avail = def.GetSchedulableFields();
                var addedParamIds = new HashSet<int>();
                ScheduleField firstSortField = null;

                foreach (BuiltInParameter bip in wantParams)
                {
                    int pid = (int)bip;
                    if (addedParamIds.Contains(pid)) continue;
                    SchedulableField sf = avail.FirstOrDefault(f => f.ParameterId != null && f.ParameterId.IntegerValue == pid);
                    if (sf != null)
                    {
                        try
                        {
                            ScheduleField fld = def.AddField(sf);
                            addedParamIds.Add(pid);
                            addedFieldNames.Add(fld.GetName());
                            if (firstSortField == null) firstSortField = fld;
                        }
                        catch { }
                    }
                }
                if (addCountField)
                {
                    SchedulableField cntSf = avail.FirstOrDefault(f => f.FieldType == ScheduleFieldType.Count);
                    if (cntSf != null)
                    {
                        try
                        {
                            ScheduleField cf = def.AddField(cntSf);
                            addedFieldNames.Add(cf.GetName());
                        }
                        catch { }
                    }
                }

                if (firstSortField != null)
                {
                    ScheduleSortGroupField sgf = new ScheduleSortGroupField(firstSortField.FieldId, ScheduleSortOrder.Ascending);
                    def.AddSortGroupField(sgf);
                }
                def.IsItemized = itemize;
                def.ShowGrandTotal = true;
                def.ShowGrandTotalCount = true;
                def.ShowGrandTotalTitle = true;

                doc.Regenerate();
                tx.Commit();
            }

            // Read back rendered schedule rows so AI can verify BOM immediately
            var rows = new List<object>();
            if (vs != null)
            {
                TableSectionData body = vs.GetTableData().GetSectionData(SectionType.Body);
                if (body != null)
                {
                    int nRows = Math.Min(body.NumberOfRows, 60);
                    int nCols = body.NumberOfColumns;
                    for (int r = 0; r < nRows; r++)
                    {
                        var rowVals = new List<string>();
                        for (int c = 0; c < nCols; c++)
                        {
                            try { rowVals.Add(vs.GetCellText(SectionType.Body, r, c) ?? ""); }
                            catch { rowVals.Add(""); }
                        }
                        if (rowVals.Any(s => !string.IsNullOrWhiteSpace(s))) rows.Add(rowVals);
                    }
                }
            }

            return new Dictionary<string, object>
            {
                { "ok", pre.Errors.Count == 0 && vs != null },
                { "schedule_id", vs != null ? vs.Id.IntegerValue : -1 },
                { "schedule_name", vs != null ? vs.Name : null },
                { "category", catKey },
                { "fields", addedFieldNames },
                { "row_count", rows.Count },
                { "rows", rows },
                { "warnings", pre.Warnings },
                { "failure_errors", pre.Errors }
            };
        }

        // =====================================================================
        // 7. ONE-CLICK SHEET CREATION & AUTO-LAYOUT (A0/A1/A2/A3 + VIEWPORTS)
        // =====================================================================
        private Dictionary<string, object> HandleCreateSheet(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };

            string sheetNum = GetString(payload, "sheet_number", "A-101");
            string sheetName = GetString(payload, "sheet_name", "建筑施工图");
            string paperSize = (GetString(payload, "paper_size", "A1") ?? "A1").Trim().ToUpperInvariant();
            string tbRfa = GetString(payload, "titleblock_rfa", null);
            int defScale = GetInt(payload, "default_scale", 0);

            var reqViews = new List<Dictionary<string, object>>();
            if (payload.ContainsKey("views") && payload["views"] is IEnumerable)
            {
                foreach (object item in (IEnumerable)payload["views"])
                {
                    if (item is string) reqViews.Add(new Dictionary<string, object> { { "view_name", item.ToString() } });
                    else if (item is Dictionary<string, object>) reqViews.Add((Dictionary<string, object>)item);
                }
            }
            var reqScheds = new List<string>();
            if (payload.ContainsKey("schedules") && payload["schedules"] is IEnumerable)
            {
                foreach (object item in (IEnumerable)payload["schedules"])
                    if (item != null && !string.IsNullOrWhiteSpace(item.ToString())) reqScheds.Add(item.ToString().Trim());
            }

            ViewSheet sheet = null;
            string tbUsed = "(none)";
            var placedViews = new List<object>();
            var placedScheds = new List<object>();
            var skipped = new List<string>();

            BridgeFailurePreprocessor pre;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Create Sheet and Layout Views", out pre))
            {
                var allTbs = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_TitleBlocks)
                    .OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>().ToList();
                FamilySymbol tbSym = allTbs.FirstOrDefault(s => s.FamilyName.IndexOf(paperSize, StringComparison.OrdinalIgnoreCase) >= 0 || s.Name.IndexOf(paperSize, StringComparison.OrdinalIgnoreCase) >= 0);

                if (tbSym == null && !string.IsNullOrEmpty(tbRfa) && File.Exists(tbRfa))
                {
                    Family fam = RevitHelpers.SafeLoadFamily(doc, tbRfa, null, false);
                    if (fam != null)
                    {
                        foreach (ElementId sid in fam.GetFamilySymbolIds())
                        {
                            tbSym = doc.GetElement(sid) as FamilySymbol;
                            if (tbSym != null) break;
                        }
                    }
                }
                if (tbSym == null) tbSym = allTbs.FirstOrDefault();
                if (tbSym != null && !tbSym.IsActive) tbSym.Activate();

                ElementId tbId = tbSym != null ? tbSym.Id : ElementId.InvalidElementId;
                if (tbSym != null) tbUsed = tbSym.FamilyName + " :: " + tbSym.Name;

                sheet = ViewSheet.Create(doc, tbId);
                // Ensure unique sheet number
                var existingNums = new HashSet<string>(new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>().Select(s => s.SheetNumber), StringComparer.OrdinalIgnoreCase);
                string finalNum = sheetNum;
                int sfx = 2;
                while (existingNums.Contains(finalNum)) { finalNum = sheetNum + "-" + sfx; sfx++; }
                try { sheet.SheetNumber = finalNum; } catch { }
                try { sheet.Name = sheetName; } catch { }
                doc.Regenerate();

                // Detect usable sheet drawable area in feet (default A1 = 841x594mm)
                double minX = RevitHelpers.MM(45.0), maxX = RevitHelpers.MM(790.0);
                double minY = RevitHelpers.MM(45.0), maxY = RevitHelpers.MM(560.0);
                Element tbInst = new FilteredElementCollector(doc, sheet.Id).OfCategory(BuiltInCategory.OST_TitleBlocks).WhereElementIsNotElementType().FirstOrDefault();
                if (tbInst != null)
                {
                    BoundingBoxXYZ tbb = tbInst.get_BoundingBox(sheet);
                    if (tbb != null && (tbb.Max.X - tbb.Min.X) > 0.5)
                    {
                        minX = tbb.Min.X + RevitHelpers.MM(40.0);
                        maxX = tbb.Max.X - RevitHelpers.MM(25.0);
                        minY = tbb.Min.Y + RevitHelpers.MM(55.0);
                        maxY = tbb.Max.Y - RevitHelpers.MM(25.0);
                    }
                }

                // Resolve target views
                var resolvedViews = new List<View>();
                foreach (var rv in reqViews)
                {
                    string vn = GetString(rv, "view_name", null);
                    string vt = GetString(rv, "view_type", null);
                    int vid = GetInt(rv, "view_id", -1);
                    int vScale = GetInt(rv, "scale", defScale);
                    View v = RevitHelpers.FindView(doc, vn, vt, vid);
                    if (v == null) { skipped.Add("View not found: " + (vn ?? vid.ToString())); continue; }
                    if (!Viewport.CanAddViewToSheet(doc, sheet.Id, v.Id)) { skipped.Add("Cannot add view (already on another sheet?): " + v.Name); continue; }
                    if (vScale > 0 && v.ViewType != ViewType.Schedule) try { v.Scale = vScale; } catch { }
                    resolvedViews.Add(v);
                }

                var resolvedScheds = new List<ViewSchedule>();
                var allScheds = new FilteredElementCollector(doc).OfClass(typeof(ViewSchedule)).Cast<ViewSchedule>().Where(s => !s.IsTemplate).ToList();
                foreach (string sn in reqScheds)
                {
                    ViewSchedule sc = allScheds.FirstOrDefault(x => string.Equals(x.Name, sn, StringComparison.OrdinalIgnoreCase))
                        ?? allScheds.FirstOrDefault(x => x.Name.IndexOf(sn, StringComparison.OrdinalIgnoreCase) >= 0);
                    if (sc != null) resolvedScheds.Add(sc);
                    else skipped.Add("Schedule not found: " + sn);
                }

                // Grid layout for viewports (reserve right strip for schedules if schedules are included)
                double viewMaxX = resolvedScheds.Count > 0 ? (minX + 0.72 * (maxX - minX)) : maxX;
                int nV = resolvedViews.Count;
                if (nV > 0)
                {
                    int cols = nV == 1 ? 1 : (nV <= 4 ? 2 : 3);
                    int rows = (int)Math.Ceiling((double)nV / cols);
                    double cellW = (viewMaxX - minX) / cols;
                    double cellH = (maxY - minY) / rows;
                    for (int i = 0; i < nV; i++)
                    {
                        int r = i / cols;
                        int c = i % cols;
                        double cx = minX + (c + 0.5) * cellW;
                        double cy = maxY - (r + 0.5) * cellH;
                        View v = resolvedViews[i];
                        try
                        {
                            Viewport vp = Viewport.Create(doc, sheet.Id, v.Id, new XYZ(cx, cy, 0));
                            placedViews.Add(new Dictionary<string, object>
                            {
                                { "viewport_id", vp.Id.IntegerValue },
                                { "view_name", v.Name },
                                { "view_type", v.ViewType.ToString() },
                                { "scale", v.Scale },
                                { "center_mm", new double[] { RevitHelpers.ToMM(cx), RevitHelpers.ToMM(cy) } }
                            });
                        }
                        catch (Exception ex) { skipped.Add("Viewport failed for " + v.Name + ": " + ex.Message); }
                    }
                }

                // Stack schedules cleanly in the right strip
                int nS = resolvedScheds.Count;
                if (nS > 0)
                {
                    double sx = (nV > 0) ? (viewMaxX + RevitHelpers.MM(15.0)) : minX;
                    double stepY = (maxY - minY) / Math.Max(1, nS);
                    for (int i = 0; i < nS; i++)
                    {
                        double sy = maxY - i * stepY;
                        ViewSchedule sc = resolvedScheds[i];
                        try
                        {
                            ScheduleSheetInstance ssi = ScheduleSheetInstance.Create(doc, sheet.Id, sc.Id, new XYZ(sx, sy, 0));
                            placedScheds.Add(new Dictionary<string, object>
                            {
                                { "instance_id", ssi.Id.IntegerValue },
                                { "schedule_name", sc.Name },
                                { "top_left_mm", new double[] { RevitHelpers.ToMM(sx), RevitHelpers.ToMM(sy) } }
                            });
                        }
                        catch (Exception ex) { skipped.Add("Schedule failed for " + sc.Name + ": " + ex.Message); }
                    }
                }

                doc.Regenerate();
                tx.Commit();
            }

            return new Dictionary<string, object>
            {
                { "ok", pre.Errors.Count == 0 && sheet != null },
                { "sheet_id", sheet != null ? sheet.Id.IntegerValue : -1 },
                { "sheet_number", sheet != null ? sheet.SheetNumber : null },
                { "sheet_name", sheet != null ? sheet.Name : null },
                { "titleblock", tbUsed },
                { "placed_views", placedViews },
                { "placed_schedules", placedScheds },
                { "skipped", skipped },
                { "warnings", pre.Warnings },
                { "failure_errors", pre.Errors }
            };
        }
    }
}

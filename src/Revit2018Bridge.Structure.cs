using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Structure;
using Autodesk.Revit.UI;

namespace Revit2018Bridge
{
    // =========================================================================
    // v4.5 Civil Structural Frame, 3D Clash Radar, Anti-Amnesia Summary & BOM CSV
    //   1. /create_beams         — Batch native Concrete/Steel Beams (OST_StructuralFraming)
    //   2. /create_foundations   — Batch Isolated Footings / Pile Caps (auto-under-columns or explicit)
    //   3. /copy_level_elements  — 3-Second Standard Floor Multi-Story Replication with Level Rebinding
    //   4. /clash_check          — Pure-Text 3D Spatial Clash & Unsupported-Beam Radar (for DSH/LLMs)
    //   5. /spatial_summary      — Ultra-Compact Topological Digest (anti-amnesia across 5-8 stories)
    //   6. /export_bom_csv       — Per-Floor Concrete/Formwork/Rebar/Masonry Takeoff -> UTF-8 BOM Excel CSV
    // =========================================================================
    public partial class BridgeEventHandler
    {
        private static bool SetFirstParamMM(Element el, string[] names, double mm)
        {
            if (el == null || names == null) return false;
            for (int i = 0; i < names.Length; i++)
            {
                if (RevitHelpers.SetMM(el, names[i], mm)) return true;
            }
            // Case-insensitive fallback scan over writable double parameters
            foreach (Parameter p in el.Parameters)
            {
                if (p == null || p.IsReadOnly || p.StorageType != StorageType.Double || p.Definition == null) continue;
                string pn = p.Definition.Name ?? "";
                for (int i = 0; i < names.Length; i++)
                {
                    if (string.Equals(pn, names[i], StringComparison.OrdinalIgnoreCase))
                    {
                        try { p.Set(RevitHelpers.MM(mm)); return true; }
                        catch { }
                    }
                }
            }
            return false;
        }

        private static List<string> GetStringList(Dictionary<string, object> payload, string key)
        {
            var res = new List<string>();
            object raw;
            if (payload == null || !payload.TryGetValue(key, out raw)) return res;
            if (raw == null)
                throw new ArgumentException("Parameter '" + key + "' cannot be null; omit the key or pass an array of strings.");
            if (raw is string)
            {
                string s = ((string)raw).Trim();
                if (string.IsNullOrEmpty(s))
                    throw new ArgumentException("Parameter '" + key + "' cannot be an empty string.");
                res.Add(s);
                return res;
            }
            var en = raw as IEnumerable;
            if (en == null)
                throw new ArgumentException(string.Format("Parameter '{0}' must be a string or array of strings, got {1}.", key, raw.GetType().Name));
            int idx = 0;
            foreach (object item in en)
            {
                if (!(item is string) || string.IsNullOrWhiteSpace((string)item))
                    throw new ArgumentException(string.Format("Invalid item at {0}[{1}]: expected non-empty string.", key, idx));
                res.Add(((string)item).Trim());
                idx++;
            }
            return res;
        }

        private static Level ResolveElementLevel(Document doc, Element e, List<Level> sortedLevels)
        {
            if (e == null) return null;
            if (e.LevelId != null && e.LevelId != ElementId.InvalidElementId)
            {
                Level lv = doc.GetElement(e.LevelId) as Level;
                if (lv != null) return lv;
            }
            BuiltInParameter[] lvParams = new BuiltInParameter[]
            {
                BuiltInParameter.INSTANCE_REFERENCE_LEVEL_PARAM,
                BuiltInParameter.FAMILY_BASE_LEVEL_PARAM,
                BuiltInParameter.WALL_BASE_CONSTRAINT,
                BuiltInParameter.STAIRS_BASE_LEVEL_PARAM,
                BuiltInParameter.FAMILY_LEVEL_PARAM,
                BuiltInParameter.LEVEL_PARAM,
                BuiltInParameter.SCHEDULE_LEVEL_PARAM
            };
            for (int i = 0; i < lvParams.Length; i++)
            {
                Parameter p = e.get_Parameter(lvParams[i]);
                if (p != null && p.StorageType == StorageType.ElementId)
                {
                    ElementId eid = p.AsElementId();
                    if (eid != null && eid != ElementId.InvalidElementId)
                    {
                        Level lv = doc.GetElement(eid) as Level;
                        if (lv != null) return lv;
                    }
                }
            }
            if (sortedLevels != null && sortedLevels.Count > 0)
            {
                BoundingBoxXYZ bb = e.get_BoundingBox(null);
                if (bb != null)
                {
                    double z = bb.Min.Z;
                    Level best = sortedLevels[0];
                    double bestDist = Math.Abs(z - best.Elevation);
                    for (int i = 1; i < sortedLevels.Count; i++)
                    {
                        double d = Math.Abs(z - sortedLevels[i].Elevation);
                        if (d < bestDist) { bestDist = d; best = sortedLevels[i]; }
                    }
                    return best;
                }
            }
            return null;
        }

        // =====================================================================
        // 1. BATCH NATIVE STRUCTURAL BEAMS (OST_StructuralFraming)
        // =====================================================================
        private Dictionary<string, object> HandleCreateBeams(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };
            var items = GetDictList(payload, "beams");
            if (items.Count == 0) return new Dictionary<string, object> { { "ok", false }, { "error", "beams array is empty." } };

            string batchId = MakeBatchId(payload, "beams");
            string defLvName = GetString(payload, "level", "2F");
            double defWidthMm = GetDouble(payload, "width_mm", 250.0);
            double defHeightMm = GetDouble(payload, "height_mm", 500.0);
            double defZOffMm = GetDouble(payload, "z_offset_mm", 0.0);
            string defMatKind = (GetString(payload, "material", "concrete") ?? "concrete").Trim().ToLowerInvariant();
            bool defDisallowJoin = GetBool(payload, "disallow_join", false);
            string beamRfa = GetString(payload, "beam_rfa_path", null);
            string steelRfa = GetString(payload, "steel_rfa_path", null);

            var createdIds = new List<ElementId>();
            var beamsOut = new List<object>();

            BridgeFailurePreprocessor pre;
            TransactionStatus txStatus = TransactionStatus.Uninitialized;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Create Structural Beams Batch", out pre))
            {
                foreach (var it in items)
                {
                    double[] p0 = GetDoubleArray(it, "p0");
                    double[] p1 = GetDoubleArray(it, "p1");
                    if (p0.Length < 2 || p1.Length < 2)
                        throw new Exception("Each beam requires p0 [x0,y0] and p1 [x1,y1] in mm.");

                    double segLenMm = Hypot2D(p1[0] - p0[0], p1[1] - p0[1]);
                    if (segLenMm < 50.0)
                        throw new Exception(string.Format("Beam length too short ({0:F1}mm < 50mm).", segLenMm));

                    string lvName = GetString(it, "level", defLvName);
                    double wMm = GetDouble(it, "width_mm", defWidthMm);
                    double hMm = GetDouble(it, "height_mm", defHeightMm);
                    double zOffMm = GetDouble(it, "z_offset_mm", defZOffMm);
                    string matKind = (GetString(it, "material", defMatKind) ?? defMatKind).Trim().ToLowerInvariant();
                    bool disallowJoin = GetBool(it, "disallow_join", defDisallowJoin);
                    int symIdInt = GetInt(it, "symbol_id", -1);
                    string famName = GetString(it, "family_name", null);
                    string typeMark = GetString(it, "type_mark", null);
                    string instMark = GetString(it, "mark", null);

                    Level lv = RevitHelpers.GetLevel(doc, lvName)
                        ?? RevitHelpers.GetLevel(doc, "2F")
                        ?? RevitHelpers.GetLevel(doc, "F2")
                        ?? RevitHelpers.GetLevel(doc, "1F")
                        ?? new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.Elevation).LastOrDefault();
                    if (lv == null) throw new Exception("Reference level not found: " + lvName);

                    FamilySymbol sym = null;
                    if (symIdInt > 0) sym = doc.GetElement(new ElementId(symIdInt)) as FamilySymbol;

                    if (sym == null)
                    {
                        var loadedBeams = new FilteredElementCollector(doc)
                            .OfCategory(BuiltInCategory.OST_StructuralFraming)
                            .OfClass(typeof(FamilySymbol))
                            .Cast<FamilySymbol>()
                            .ToList();

                        if (!string.IsNullOrEmpty(famName))
                        {
                            sym = loadedBeams.FirstOrDefault(s =>
                                s.FamilyName.IndexOf(famName, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                s.Name.IndexOf(famName, StringComparison.OrdinalIgnoreCase) >= 0);
                        }
                        if (sym == null)
                        {
                            bool wantSteel = matKind.Contains("steel") || matKind.Contains("钢");
                            sym = loadedBeams.FirstOrDefault(s => wantSteel
                                ? (s.FamilyName.Contains("钢") || s.FamilyName.IndexOf("Steel", StringComparison.OrdinalIgnoreCase) >= 0 || s.FamilyName.Contains("H"))
                                : (s.FamilyName.Contains("混凝土") || s.FamilyName.Contains("砼") || s.FamilyName.Contains("矩形梁") || s.FamilyName.IndexOf("Concrete", StringComparison.OrdinalIgnoreCase) >= 0));

                            if (sym == null)
                            {
                                string tryRfa = wantSteel ? (steelRfa ?? beamRfa) : beamRfa;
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
                            if (sym == null) sym = loadedBeams.FirstOrDefault();
                        }
                    }

                    if (sym == null)
                        throw new Exception("No Structural Framing (Beam) family loaded or found in library. Load a beam .rfa via revit_load_family or check REVIT_LIBRARY_ROOT.");

                    string typeLabel = !string.IsNullOrEmpty(typeMark)
                        ? string.Format(CultureInfo.InvariantCulture, "{0}_{1}x{2}", typeMark, Math.Round(wMm), Math.Round(hMm))
                        : string.Format(CultureInfo.InvariantCulture, "{0}x{1}", Math.Round(wMm), Math.Round(hMm));
                    bool beamDup;
                    bool reusedInUseBeam;
                    Func<FamilySymbol, bool> matchBeam = (cand) =>
                    {
                        Parameter pw = cand.LookupParameter("b") ?? cand.LookupParameter("宽度") ?? cand.LookupParameter("截面宽度") ?? cand.LookupParameter("Width") ?? cand.LookupParameter("B") ?? cand.LookupParameter("bf");
                        Parameter ph = cand.LookupParameter("h") ?? cand.LookupParameter("高度") ?? cand.LookupParameter("截面高度") ?? cand.LookupParameter("Height") ?? cand.LookupParameter("Depth") ?? cand.LookupParameter("H") ?? cand.LookupParameter("d");
                        if (pw != null && pw.StorageType == StorageType.Double && Math.Abs(RevitHelpers.ToMM(pw.AsDouble()) - wMm) > 0.01) return false;
                        if (ph != null && ph.StorageType == StorageType.Double && Math.Abs(RevitHelpers.ToMM(ph.AsDouble()) - hMm) > 0.01) return false;
                        if (!string.IsNullOrEmpty(typeMark))
                        {
                            Parameter pt = cand.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK);
                            if (pt == null || !string.Equals(pt.AsString() ?? "", typeMark, StringComparison.OrdinalIgnoreCase)) return false;
                        }
                        return true;
                    };
                    FamilySymbol dupBeamSym = RevitHelpers.DupOrGetForEdit(doc, sym.Id.IntegerValue, typeLabel, matchBeam, out beamDup, out reusedInUseBeam);
                    if (dupBeamSym == null)
                        throw new Exception("Failed to duplicate beam FamilySymbol '" + sym.Name + "' to '" + typeLabel + "' (refusing to mutate shared symbol).");
                    sym = dupBeamSym;

                    if (!reusedInUseBeam)
                    {
                        SetFirstParamMM(sym, new string[] { "b", "宽度", "截面宽度", "Width", "B", "bf" }, wMm);
                        SetFirstParamMM(sym, new string[] { "h", "高度", "截面高度", "Height", "Depth", "H", "d" }, hMm);

                        if (!string.IsNullOrEmpty(typeMark))
                        {
                            Parameter ptm = sym.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK);
                            if (ptm != null && !ptm.IsReadOnly) try { ptm.Set(typeMark); } catch { }
                        }
                    }
                    if (!sym.IsActive) sym.Activate();

                    double zFt = lv.Elevation + RevitHelpers.MM(zOffMm);
                    Line beamCurve = Line.CreateBound(
                        new XYZ(RevitHelpers.MM(p0[0]), RevitHelpers.MM(p0[1]), zFt),
                        new XYZ(RevitHelpers.MM(p1[0]), RevitHelpers.MM(p1[1]), zFt));
                    FamilyInstance fi = doc.Create.NewFamilyInstance(beamCurve, sym, lv, StructuralType.Beam);

                    if (disallowJoin)
                    {
                        try
                        {
                            StructuralFramingUtils.DisallowJoinAtEnd(fi, 0);
                            StructuralFramingUtils.DisallowJoinAtEnd(fi, 1);
                        }
                        catch { }
                    }

                    // Ensure reference level & top-of-beam Z offset match requested elevation
                    doc.Regenerate();
                    BoundingBoxXYZ bbCheck = fi.get_BoundingBox(null);
                    double targetTopZMm = RevitHelpers.ToMM(lv.Elevation) + zOffMm;
                    if (bbCheck != null)
                    {
                        double actualTopZMm = RevitHelpers.ToMM(bbCheck.Max.Z);
                        double driftMm = targetTopZMm - actualTopZMm;
                        if (Math.Abs(driftMm) > 2.0)
                        {
                            Parameter zOffParam = fi.get_Parameter(BuiltInParameter.Z_OFFSET_VALUE);
                            if (zOffParam != null && !zOffParam.IsReadOnly)
                            {
                                try
                                {
                                    zOffParam.Set(zOffParam.AsDouble() + RevitHelpers.MM(driftMm));
                                    doc.Regenerate();
                                }
                                catch { }
                            }
                        }
                    }

                    if (!string.IsNullOrEmpty(instMark))
                    {
                        Parameter pm = fi.get_Parameter(BuiltInParameter.ALL_MODEL_MARK);
                        if (pm != null && !pm.IsReadOnly) try { pm.Set(instMark); } catch { }
                    }

                    createdIds.Add(fi.Id);
                    BoundingBoxXYZ bb = fi.get_BoundingBox(null);
                    beamsOut.Add(new Dictionary<string, object>
                    {
                        { "id", fi.Id.IntegerValue },
                        { "level", lv.Name },
                        { "symbol", sym.FamilyName + " :: " + sym.Name },
                        { "p0_mm", new double[] { Math.Round(p0[0], 1), Math.Round(p0[1], 1) } },
                        { "p1_mm", new double[] { Math.Round(p1[0], 1), Math.Round(p1[1], 1) } },
                        { "length_mm", Math.Round(segLenMm, 1) },
                        { "section_mm", new double[] { Math.Round(wMm, 1), Math.Round(hMm, 1) } },
                        { "min_mm", bb != null ? new double[] { RevitHelpers.ToMM(bb.Min.X), RevitHelpers.ToMM(bb.Min.Y), RevitHelpers.ToMM(bb.Min.Z) } : null },
                        { "max_mm", bb != null ? new double[] { RevitHelpers.ToMM(bb.Max.X), RevitHelpers.ToMM(bb.Max.Y), RevitHelpers.ToMM(bb.Max.Z) } : null }
                    });
                }

                TagBatch(doc, createdIds, batchId);
                doc.Regenerate();
                txStatus = tx.Commit();
            }

            bool committedBeams = (txStatus == TransactionStatus.Committed);
            var aliveBeams = committedBeams ? createdIds.Where(id => doc.GetElement(id) != null).ToList() : new List<ElementId>();
            if (committedBeams && aliveBeams.Count > 0) RecordCommittedBatch(doc, batchId, aliveBeams);
            return new Dictionary<string, object>
            {
                { "ok", committedBeams && pre.Errors.Count == 0 && aliveBeams.Count > 0 },
                { "committed", committedBeams },
                { "tx_status", txStatus.ToString() },
                { "batch_id", batchId },
                { "created_count", aliveBeams.Count },
                { "succeeded_ids", aliveBeams.Select(x => x.IntegerValue).ToList() },
                { "beams", beamsOut },
                { "warnings", pre.Warnings },
                { "failure_errors", pre.Errors }
            };
        }

        // =====================================================================
        // 2. BATCH ISOLATED FOUNDATIONS / PILE CAPS (OST_StructuralFoundation)
        // =====================================================================
        private Dictionary<string, object> HandleCreateFoundations(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };

            string batchId = MakeBatchId(payload, "foundations");
            var explicitItems = GetDictList(payload, "foundations");
            bool autoUnderCols = GetBool(payload, "auto_under_columns", explicitItems.Count == 0);
            string reqLvName = GetString(payload, "level", null);
            double defLenMm = GetDouble(payload, "length_mm", 1800.0);
            double defWidMm = GetDouble(payload, "width_mm", 1800.0);
            double defThkMm = GetDouble(payload, "thickness_mm", 500.0);
            double defZOffMm = GetDouble(payload, "z_offset_mm", 0.0);
            string defKind = (GetString(payload, "kind", "rect") ?? "rect").Trim().ToLowerInvariant();
            string footingRfa = GetString(payload, "footing_rfa_path", null);
            string defTypeMark = GetString(payload, "type_mark", "JC1");

            var allLevels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>()
                .OrderBy(l => l.Elevation).ToList();
            if (allLevels.Count == 0)
                return new Dictionary<string, object> { { "ok", false }, { "error", "No levels found in document." } };

            // Build target placement list (either explicit coordinates or auto-detected under lowest-level columns)
            var workItems = new List<Dictionary<string, object>>();
            int skippedExisting = 0;

            if (explicitItems.Count > 0)
            {
                workItems.AddRange(explicitItems);
            }
            if (autoUnderCols)
            {
                var colFilter = new ElementMulticategoryFilter(new BuiltInCategory[]
                {
                    BuiltInCategory.OST_StructuralColumns,
                    BuiltInCategory.OST_Columns
                });
                var allCols = new FilteredElementCollector(doc).WherePasses(colFilter).WhereElementIsNotElementType().ToList();
                if (allCols.Count == 0 && workItems.Count == 0)
                    return new Dictionary<string, object> { { "ok", false }, { "error", "No columns found in document for auto_under_columns=true. Create columns first or pass explicit foundations=[{x_mm, y_mm, ...}]." } };

                Level targetColBaseLv = !string.IsNullOrEmpty(reqLvName) ? RevitHelpers.GetLevel(doc, reqLvName) : null;
                if (targetColBaseLv == null && allCols.Count > 0)
                {
                    double minColElev = 1e9;
                    foreach (Element c in allCols)
                    {
                        Level clv = ResolveElementLevel(doc, c, allLevels);
                        if (clv != null && clv.Elevation < minColElev)
                        {
                            minColElev = clv.Elevation;
                            targetColBaseLv = clv;
                        }
                    }
                }
                if (targetColBaseLv == null) targetColBaseLv = allLevels[0];

                // Gather existing foundations to prevent duplicate stacking
                var existingFootingsXY = new List<double[]>();
                foreach (Element ef in new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_StructuralFoundation).WhereElementIsNotElementType())
                {
                    BoundingBoxXYZ ebb = ef.get_BoundingBox(null);
                    if (ebb != null)
                        existingFootingsXY.Add(new double[] { 0.5 * RevitHelpers.ToMM(ebb.Min.X + ebb.Max.X), 0.5 * RevitHelpers.ToMM(ebb.Min.Y + ebb.Max.Y) });
                }

                foreach (Element col in allCols)
                {
                    Level clv = ResolveElementLevel(doc, col, allLevels);
                    if (clv == null || clv.Id.IntegerValue != targetColBaseLv.Id.IntegerValue) continue;

                    double cxMm = 0, cyMm = 0, colBaseZMm = RevitHelpers.ToMM(targetColBaseLv.Elevation);
                    LocationPoint lp = col.Location as LocationPoint;
                    BoundingBoxXYZ cbb = col.get_BoundingBox(null);
                    if (lp != null)
                    {
                        cxMm = RevitHelpers.ToMM(lp.Point.X);
                        cyMm = RevitHelpers.ToMM(lp.Point.Y);
                    }
                    else if (cbb != null)
                    {
                        cxMm = 0.5 * RevitHelpers.ToMM(cbb.Min.X + cbb.Max.X);
                        cyMm = 0.5 * RevitHelpers.ToMM(cbb.Min.Y + cbb.Max.Y);
                    }
                    if (cbb != null) colBaseZMm = RevitHelpers.ToMM(cbb.Min.Z);

                    bool alreadyHas = existingFootingsXY.Any(p => Hypot2D(p[0] - cxMm, p[1] - cyMm) < 300.0);
                    if (alreadyHas) { skippedExisting++; continue; }

                    double autoZOff = payload.ContainsKey("z_offset_mm")
                        ? defZOffMm
                        : Math.Round(colBaseZMm - RevitHelpers.ToMM(targetColBaseLv.Elevation), 1);

                    var autoItem = new Dictionary<string, object>
                    {
                        { "x_mm", cxMm },
                        { "y_mm", cyMm },
                        { "level", targetColBaseLv.Name },
                        { "length_mm", defLenMm },
                        { "width_mm", defWidMm },
                        { "thickness_mm", defThkMm },
                        { "z_offset_mm", autoZOff },
                        { "host_column_id", col.Id.IntegerValue }
                    };
                    workItems.Add(autoItem);
                    existingFootingsXY.Add(new double[] { cxMm, cyMm });
                }
            }

            if (workItems.Count == 0)
            {
                return new Dictionary<string, object>
                {
                    { "ok", true },
                    { "batch_id", batchId },
                    { "created_count", 0 },
                    { "skipped_existing", skippedExisting },
                    { "foundations", new List<object>() },
                    { "note", "All lowest-level columns already have foundations underneath." }
                };
            }

            var createdIds = new List<ElementId>();
            var fndOut = new List<object>();

            BridgeFailurePreprocessor pre;
            TransactionStatus txStatus = TransactionStatus.Uninitialized;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Create Structural Foundations Batch", out pre))
            {
                foreach (var it in workItems)
                {
                    double xMm = GetDouble(it, "x_mm", 0.0);
                    double yMm = GetDouble(it, "y_mm", 0.0);
                    string lvName = GetString(it, "level", reqLvName);
                    double lenMm = GetDouble(it, "length_mm", defLenMm);
                    double widMm = GetDouble(it, "width_mm", defWidMm);
                    double thkMm = GetDouble(it, "thickness_mm", defThkMm);
                    double zOffMm = GetDouble(it, "z_offset_mm", defZOffMm);
                    double rotDeg = GetDouble(it, "rotate_deg", 0.0);
                    int symIdInt = GetInt(it, "symbol_id", -1);
                    string famName = GetString(it, "family_name", null);
                    string typeMark = GetString(it, "type_mark", defTypeMark);
                    string instMark = GetString(it, "mark", null);
                    int hostColId = GetInt(it, "host_column_id", -1);

                    Level lv = (!string.IsNullOrEmpty(lvName) ? RevitHelpers.GetLevel(doc, lvName) : null) ?? allLevels[0];

                    FamilySymbol sym = null;
                    if (symIdInt > 0) sym = doc.GetElement(new ElementId(symIdInt)) as FamilySymbol;

                    if (sym == null)
                    {
                        var loadedFnds = new FilteredElementCollector(doc)
                            .OfCategory(BuiltInCategory.OST_StructuralFoundation)
                            .OfClass(typeof(FamilySymbol))
                            .Cast<FamilySymbol>()
                            .ToList();

                        if (!string.IsNullOrEmpty(famName))
                        {
                            sym = loadedFnds.FirstOrDefault(s =>
                                s.FamilyName.IndexOf(famName, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                s.Name.IndexOf(famName, StringComparison.OrdinalIgnoreCase) >= 0);
                        }
                        if (sym == null && !string.IsNullOrEmpty(footingRfa) && File.Exists(footingRfa))
                        {
                            string rfaStem = Path.GetFileNameWithoutExtension(footingRfa);
                            sym = loadedFnds.FirstOrDefault(s => string.Equals(s.FamilyName, rfaStem, StringComparison.OrdinalIgnoreCase));
                            if (sym == null)
                            {
                                Family fam = RevitHelpers.SafeLoadFamily(doc, footingRfa, null, false);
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
                        if (sym == null)
                        {
                            sym = loadedFnds.FirstOrDefault(s =>
                                defKind.Contains("pile") ? (s.FamilyName.Contains("桩") || s.FamilyName.IndexOf("Pile", StringComparison.OrdinalIgnoreCase) >= 0) :
                                defKind.Contains("slop") ? s.FamilyName.Contains("坡") :
                                defKind.Contains("step") ? s.FamilyName.Contains("阶") :
                                (s.FamilyName.Contains("基脚") || s.FamilyName.Contains("独立基础") || s.FamilyName.IndexOf("Footing", StringComparison.OrdinalIgnoreCase) >= 0))
                                ?? loadedFnds.FirstOrDefault();
                        }
                    }

                    if (sym == null)
                        throw new Exception("No Structural Foundation family loaded or found in library. Check REVIT_LIBRARY_ROOT or load a foundation .rfa.");

                    string newTName = string.Format(CultureInfo.InvariantCulture, "{0}_{1}x{2}x{3}",
                        string.IsNullOrEmpty(typeMark) ? "JC" : typeMark,
                        Math.Round(lenMm), Math.Round(widMm), Math.Round(thkMm));
                    bool fndDup;
                    bool reusedInUseFnd;
                    Func<FamilySymbol, bool> matchFnd = (cand) =>
                    {
                        Parameter pl = cand.LookupParameter("长度") ?? cand.LookupParameter("Length") ?? cand.LookupParameter("基础长度") ?? cand.LookupParameter("承台长") ?? cand.LookupParameter("长") ?? cand.LookupParameter("L") ?? cand.LookupParameter("a") ?? cand.LookupParameter("A1");
                        Parameter pw = cand.LookupParameter("宽度") ?? cand.LookupParameter("Width") ?? cand.LookupParameter("基础宽度") ?? cand.LookupParameter("承台宽") ?? cand.LookupParameter("宽") ?? cand.LookupParameter("W") ?? cand.LookupParameter("B") ?? cand.LookupParameter("b") ?? cand.LookupParameter("B1");
                        Parameter pth = cand.LookupParameter("基础厚度") ?? cand.LookupParameter("厚度") ?? cand.LookupParameter("Foundation Thickness") ?? cand.LookupParameter("Thickness") ?? cand.LookupParameter("承台高") ?? cand.LookupParameter("高度") ?? cand.LookupParameter("Height") ?? cand.LookupParameter("H") ?? cand.LookupParameter("h") ?? cand.LookupParameter("h1");
                        if (pl != null && pl.StorageType == StorageType.Double && Math.Abs(RevitHelpers.ToMM(pl.AsDouble()) - lenMm) > 0.01) return false;
                        if (pw != null && pw.StorageType == StorageType.Double && Math.Abs(RevitHelpers.ToMM(pw.AsDouble()) - widMm) > 0.01) return false;
                        if (pth != null && pth.StorageType == StorageType.Double && Math.Abs(RevitHelpers.ToMM(pth.AsDouble()) - thkMm) > 0.01) return false;
                        if (!string.IsNullOrEmpty(typeMark))
                        {
                            Parameter ptm = cand.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK);
                            if (ptm == null || !string.Equals(ptm.AsString() ?? "", typeMark, StringComparison.OrdinalIgnoreCase)) return false;
                        }
                        return true;
                    };
                    FamilySymbol dupFndSym = RevitHelpers.DupOrGetForEdit(doc, sym.Id.IntegerValue, newTName, matchFnd, out fndDup, out reusedInUseFnd);
                    if (dupFndSym == null)
                        throw new Exception("Failed to duplicate foundation FamilySymbol '" + sym.Name + "' to '" + newTName + "' (refusing to mutate shared symbol).");
                    sym = dupFndSym;

                    if (!reusedInUseFnd)
                    {
                        SetFirstParamMM(sym, new string[] { "长度", "Length", "基础长度", "承台长", "长", "L", "a", "A1" }, lenMm);
                        SetFirstParamMM(sym, new string[] { "宽度", "Width", "基础宽度", "承台宽", "宽", "W", "B", "b", "B1" }, widMm);
                        SetFirstParamMM(sym, new string[] { "基础厚度", "厚度", "Foundation Thickness", "Thickness", "承台高", "高度", "Height", "H", "h", "h1" }, thkMm);

                        if (!string.IsNullOrEmpty(typeMark))
                        {
                            Parameter ptm = sym.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK);
                            if (ptm != null && !ptm.IsReadOnly) try { ptm.Set(typeMark); } catch { }
                        }
                    }
                    if (!sym.IsActive) sym.Activate();

                    XYZ pt = new XYZ(RevitHelpers.MM(xMm), RevitHelpers.MM(yMm), lv.Elevation + RevitHelpers.MM(zOffMm));
                    FamilyInstance fi = doc.Create.NewFamilyInstance(pt, sym, lv, StructuralType.Footing);

                    // Set offset from level parameter & snap top of footing precisely to lv.Elevation + zOffMm
                    Parameter offP = fi.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM)
                        ?? fi.get_Parameter(BuiltInParameter.INSTANCE_FREE_HOST_OFFSET_PARAM)
                        ?? fi.get_Parameter(BuiltInParameter.INSTANCE_ELEVATION_PARAM);
                    if (offP != null && !offP.IsReadOnly && offP.StorageType == StorageType.Double)
                    {
                        try { offP.Set(RevitHelpers.MM(zOffMm)); } catch { }
                    }

                    if (Math.Abs(rotDeg) > 0.01) RevitHelpers.RotateDeg(doc, fi, rotDeg);

                    double targetTopZMm = RevitHelpers.ToMM(lv.Elevation) + zOffMm;
                    RevitHelpers.SnapBox3D(doc, fi, null, null, xMm, null, null, yMm, null, targetTopZMm);

                    if (!string.IsNullOrEmpty(instMark))
                    {
                        Parameter pm = fi.get_Parameter(BuiltInParameter.ALL_MODEL_MARK);
                        if (pm != null && !pm.IsReadOnly) try { pm.Set(instMark); } catch { }
                    }

                    createdIds.Add(fi.Id);
                    BoundingBoxXYZ bb = fi.get_BoundingBox(null);
                    fndOut.Add(new Dictionary<string, object>
                    {
                        { "id", fi.Id.IntegerValue },
                        { "level", lv.Name },
                        { "host_column_id", hostColId },
                        { "symbol", sym.FamilyName + " :: " + sym.Name },
                        { "center_xy_mm", new double[] { Math.Round(xMm, 1), Math.Round(yMm, 1) } },
                        { "min_mm", bb != null ? new double[] { RevitHelpers.ToMM(bb.Min.X), RevitHelpers.ToMM(bb.Min.Y), RevitHelpers.ToMM(bb.Min.Z) } : null },
                        { "max_mm", bb != null ? new double[] { RevitHelpers.ToMM(bb.Max.X), RevitHelpers.ToMM(bb.Max.Y), RevitHelpers.ToMM(bb.Max.Z) } : null }
                    });
                }

                TagBatch(doc, createdIds, batchId);
                doc.Regenerate();
                txStatus = tx.Commit();
            }

            bool committedFnds = (txStatus == TransactionStatus.Committed);
            var aliveFnds = committedFnds ? createdIds.Where(id => doc.GetElement(id) != null).ToList() : new List<ElementId>();
            if (committedFnds && aliveFnds.Count > 0) RecordCommittedBatch(doc, batchId, aliveFnds);
            return new Dictionary<string, object>
            {
                { "ok", committedFnds && pre.Errors.Count == 0 && aliveFnds.Count > 0 },
                { "committed", committedFnds },
                { "tx_status", txStatus.ToString() },
                { "batch_id", batchId },
                { "created_count", aliveFnds.Count },
                { "succeeded_ids", aliveFnds.Select(x => x.IntegerValue).ToList() },
                { "skipped_existing", skippedExisting },
                { "foundations", fndOut },
                { "warnings", pre.Warnings },
                { "failure_errors", pre.Errors }
            };
        }

        // =====================================================================
        // 3. STANDARD FLOOR ONE-CLICK MULTI-STORY REPLICATION
        // =====================================================================
        private Dictionary<string, object> HandleCopyLevelElements(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };

            string srcLvName = GetString(payload, "source_level", null);
            var tgtLvNames = GetStringList(payload, "target_levels");
            if (string.IsNullOrEmpty(srcLvName) || tgtLvNames.Count == 0)
                return new Dictionary<string, object> { { "ok", false }, { "error", "Both source_level (e.g. '2F') and target_levels (e.g. ['3F','4F','5F']) are required." } };

            var sortedLevels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>()
                .OrderBy(l => l.Elevation).ToList();
            Level srcLv = RevitHelpers.GetLevel(doc, srcLvName);
            if (srcLv == null)
                return new Dictionary<string, object> { { "ok", false }, { "error", "source_level not found: " + srcLvName } };

            string batchId = MakeBatchId(payload, "copy_lv");
            bool adjustTop = GetBool(payload, "adjust_top_constraints", true);
            bool includeUpperBeams = GetBool(payload, "include_ceiling_beams", false);
            bool dryRun = GetBool(payload, "dry_run", false);

            var reqCats = GetStringList(payload, "categories");
            if (reqCats.Count == 0)
            {
                reqCats.AddRange(new string[] { "Columns", "Beams", "Walls", "Floors", "Doors", "Windows", "Railings", "Stairs" });
            }
            var catSet = new HashSet<string>(reqCats, StringComparer.OrdinalIgnoreCase);
            bool wantCols = catSet.Contains("Columns") || catSet.Contains("StructuralColumns");
            bool wantBeams = catSet.Contains("Beams") || catSet.Contains("StructuralFraming");
            bool wantWalls = catSet.Contains("Walls");
            bool wantFloors = catSet.Contains("Floors");
            bool wantDoors = catSet.Contains("Doors");
            bool wantWindows = catSet.Contains("Windows");
            bool wantRailings = catSet.Contains("Railings");
            bool wantStairs = catSet.Contains("Stairs");
            bool wantFurniture = catSet.Contains("Furniture") || catSet.Contains("PlumbingFixtures");

            int srcIdx = sortedLevels.FindIndex(l => l.Id.IntegerValue == srcLv.Id.IntegerValue);
            Level srcNextLv = (srcIdx >= 0 && srcIdx + 1 < sortedLevels.Count) ? sortedLevels[srcIdx + 1] : null;

            // Collect source elements belonging to srcLv
            var copyGroupIds = new List<ElementId>();
            var srcWallIdSet = new HashSet<int>();
            var srcFloorIdSet = new HashSet<int>();
            var srcBeams = new List<FamilyInstance>();

            if (wantCols)
            {
                var colFilter = new ElementMulticategoryFilter(new BuiltInCategory[] { BuiltInCategory.OST_StructuralColumns, BuiltInCategory.OST_Columns });
                foreach (Element c in new FilteredElementCollector(doc).WherePasses(colFilter).WhereElementIsNotElementType())
                {
                    Parameter bp = c.get_Parameter(BuiltInParameter.FAMILY_BASE_LEVEL_PARAM);
                    int bId = (bp != null && bp.AsElementId() != null) ? bp.AsElementId().IntegerValue : (c.LevelId != null ? c.LevelId.IntegerValue : -1);
                    if (bId == srcLv.Id.IntegerValue) copyGroupIds.Add(c.Id);
                }
            }

            if (wantWalls)
            {
                foreach (Wall w in new FilteredElementCollector(doc).OfClass(typeof(Wall)).Cast<Wall>())
                {
                    string wtn = w.WallType != null ? w.WallType.Name : "";
                    if (wtn.Contains("挡土") || wtn.Contains("围墙")) continue;
                    Parameter bp = w.get_Parameter(BuiltInParameter.WALL_BASE_CONSTRAINT);
                    if (bp != null && bp.AsElementId() != null && bp.AsElementId().IntegerValue == srcLv.Id.IntegerValue)
                    {
                        copyGroupIds.Add(w.Id);
                        srcWallIdSet.Add(w.Id.IntegerValue);
                    }
                }
            }

            if (wantWalls && (wantDoors || wantWindows))
            {
                var opFilter = new ElementMulticategoryFilter(new BuiltInCategory[] { BuiltInCategory.OST_Doors, BuiltInCategory.OST_Windows });
                foreach (FamilyInstance fi in new FilteredElementCollector(doc).WherePasses(opFilter).WhereElementIsNotElementType().Cast<FamilyInstance>())
                {
                    if (fi.Category == null) continue;
                    int cid = fi.Category.Id.IntegerValue;
                    if (cid == (int)BuiltInCategory.OST_Doors && !wantDoors) continue;
                    if (cid == (int)BuiltInCategory.OST_Windows && !wantWindows) continue;
                    if (fi.Host != null && srcWallIdSet.Contains(fi.Host.Id.IntegerValue))
                        copyGroupIds.Add(fi.Id);
                }
            }

            if (wantFloors)
            {
                foreach (Floor fl in new FilteredElementCollector(doc).OfClass(typeof(Floor)).Cast<Floor>())
                {
                    string ftn = fl.FloorType != null ? fl.FloorType.Name : "";
                    if (ftn.Contains("坡道") || ftn.Contains("道路") || ftn.Contains("人行道")) continue;
                    if (fl.LevelId != null && fl.LevelId.IntegerValue == srcLv.Id.IntegerValue)
                    {
                        copyGroupIds.Add(fl.Id);
                        srcFloorIdSet.Add(fl.Id.IntegerValue);
                    }
                }
                // Include hosted Floor Openings (stairwell cutouts!) alongside their host Floor
                if (srcFloorIdSet.Count > 0)
                {
                    foreach (Opening op in new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_FloorOpening).WhereElementIsNotElementType().Cast<Opening>())
                    {
                        if (op.Host != null && srcFloorIdSet.Contains(op.Host.Id.IntegerValue))
                            copyGroupIds.Add(op.Id);
                    }
                }
            }

            if (wantRailings)
            {
                foreach (Element r in new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_StairsRailing).WhereElementIsNotElementType())
                {
                    if (r.LevelId != null && r.LevelId.IntegerValue == srcLv.Id.IntegerValue)
                        copyGroupIds.Add(r.Id);
                }
            }

            if (wantStairs)
            {
                foreach (Stairs st in new FilteredElementCollector(doc).OfClass(typeof(Stairs)).Cast<Stairs>())
                {
                    Parameter bp = st.get_Parameter(BuiltInParameter.STAIRS_BASE_LEVEL_PARAM);
                    if (bp != null && bp.AsElementId() != null && bp.AsElementId().IntegerValue == srcLv.Id.IntegerValue)
                        copyGroupIds.Add(st.Id);
                }
            }

            if (wantFurniture)
            {
                var furnFilter = new ElementMulticategoryFilter(new BuiltInCategory[] { BuiltInCategory.OST_Furniture, BuiltInCategory.OST_PlumbingFixtures });
                foreach (Element fe in new FilteredElementCollector(doc).WherePasses(furnFilter).WhereElementIsNotElementType())
                {
                    if (fe.LevelId != null && fe.LevelId.IntegerValue == srcLv.Id.IntegerValue)
                        copyGroupIds.Add(fe.Id);
                }
            }

            if (wantBeams)
            {
                foreach (FamilyInstance bm in new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_StructuralFraming).WhereElementIsNotElementType().Cast<FamilyInstance>())
                {
                    Level rlv = ResolveElementLevel(doc, bm, sortedLevels);
                    if (rlv == null) continue;
                    if (rlv.Id.IntegerValue == srcLv.Id.IntegerValue ||
                        (includeUpperBeams && srcNextLv != null && rlv.Id.IntegerValue == srcNextLv.Id.IntegerValue))
                    {
                        srcBeams.Add(bm);
                    }
                }
            }

            if (copyGroupIds.Count == 0 && srcBeams.Count == 0)
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "error", "No matching elements found on source_level '" + srcLv.Name + "'." }
                };
            }

            // Validate target levels before starting any transaction (also powers dry_run preview)
            var resolvedTargets = new List<Level>();
            foreach (string tgtName in tgtLvNames)
            {
                Level tgtLv = RevitHelpers.GetLevel(doc, tgtName);
                if (tgtLv == null)
                    return new Dictionary<string, object> { { "ok", false }, { "error", "target_level not found: " + tgtName } };
                if (tgtLv.Id.IntegerValue != srcLv.Id.IntegerValue)
                    resolvedTargets.Add(tgtLv);
            }
            if (resolvedTargets.Count == 0)
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "error", "All target_levels match source_level '" + srcLv.Name + "'; nothing to copy." }
                };
            }

            if (dryRun)
            {
                var catCounts = new Dictionary<string, int>();
                foreach (ElementId cid in copyGroupIds)
                {
                    Element se = doc.GetElement(cid);
                    if (se == null) continue;
                    string cn = (se.Category != null && !string.IsNullOrEmpty(se.Category.Name)) ? se.Category.Name : se.GetType().Name;
                    catCounts[cn] = catCounts.ContainsKey(cn) ? (catCounts[cn] + 1) : 1;
                }
                if (srcBeams.Count > 0) catCounts["StructuralFraming(Beams)"] = srcBeams.Count;
                var targetPlan = new List<object>();
                foreach (Level tgtLv in resolvedTargets)
                {
                    int tgtIdx = sortedLevels.FindIndex(l => l.Id.IntegerValue == tgtLv.Id.IntegerValue);
                    Level tgtNextLv = (tgtIdx >= 0 && tgtIdx + 1 < sortedLevels.Count) ? sortedLevels[tgtIdx + 1] : null;
                    targetPlan.Add(new Dictionary<string, object>
                    {
                        { "target_level", tgtLv.Name },
                        { "target_elevation_mm", RevitHelpers.ToMM(tgtLv.Elevation) },
                        { "dz_mm", RevitHelpers.ToMM(tgtLv.Elevation - srcLv.Elevation) },
                        { "top_rebind_level", (adjustTop && tgtNextLv != null) ? tgtNextLv.Name : null },
                        { "would_copy_count", copyGroupIds.Count + srcBeams.Count }
                    });
                }
                return new Dictionary<string, object>
                {
                    { "ok", true },
                    { "dry_run", true },
                    { "source_level", srcLv.Name },
                    { "source_elevation_mm", RevitHelpers.ToMM(srcLv.Elevation) },
                    { "source_elements_per_level", copyGroupIds.Count + srcBeams.Count },
                    { "source_by_category", catCounts },
                    { "total_would_create", (copyGroupIds.Count + srcBeams.Count) * resolvedTargets.Count },
                    { "target_plan", targetPlan },
                    { "hint", "预览模式未复制任何构件。确认目标标高和数量无误后请传 dry_run=false 执行复制。" }
                };
            }

            // v5.0.1 Fix #2: Match copied walls/columns by geometric XY + TypeId instead of pasted[pi] array index!
            // (ElementTransformUtils.CopyElements can reorder returned IDs when Curtain Walls + Mullions are in the batch!)
            var srcWallSpecs = new List<Tuple<int, double, double, double, double>>();
            var srcColSpecs  = new List<Tuple<int, double, double, double, double>>();
            for (int si = 0; si < copyGroupIds.Count; si++)
            {
                Element se = doc.GetElement(copyGroupIds[si]);
                Wall sw = se as Wall;
                if (sw != null)
                {
                    LocationCurve lc = sw.Location as LocationCurve;
                    XYZ smid = lc != null ? lc.Curve.Evaluate(0.5, true) : XYZ.Zero;
                    Parameter bo = sw.get_Parameter(BuiltInParameter.WALL_BASE_OFFSET);
                    Parameter to = sw.get_Parameter(BuiltInParameter.WALL_TOP_OFFSET);
                    srcWallSpecs.Add(Tuple.Create(
                        sw.GetTypeId().IntegerValue,
                        RevitHelpers.ToMM(smid.X), RevitHelpers.ToMM(smid.Y),
                        bo != null ? bo.AsDouble() : 0.0,
                        to != null ? to.AsDouble() : 0.0));
                }
                else if (se is FamilyInstance && se.Category != null &&
                    (se.Category.Id.IntegerValue == (int)BuiltInCategory.OST_Columns || se.Category.Id.IntegerValue == (int)BuiltInCategory.OST_StructuralColumns))
                {
                    LocationPoint lp = se.Location as LocationPoint;
                    XYZ spt = lp != null ? lp.Point : XYZ.Zero;
                    Parameter bo = se.get_Parameter(BuiltInParameter.FAMILY_BASE_LEVEL_OFFSET_PARAM);
                    Parameter to = se.get_Parameter(BuiltInParameter.FAMILY_TOP_LEVEL_OFFSET_PARAM);
                    srcColSpecs.Add(Tuple.Create(
                        se.GetTypeId().IntegerValue,
                        RevitHelpers.ToMM(spt.X), RevitHelpers.ToMM(spt.Y),
                        bo != null ? bo.AsDouble() : 0.0,
                        to != null ? to.AsDouble() : 0.0));
                }
            }

            var allCreatedIds = new List<ElementId>();
            var perLevelStats = new List<object>();

            BridgeFailurePreprocessor pre;
            TransactionStatus txStatus = TransactionStatus.Uninitialized;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Copy Standard Level Elements", out pre))
            {
                var copyOpts = new CopyPasteOptions();

                foreach (string tgtName in tgtLvNames)
                {
                    Level tgtLv = RevitHelpers.GetLevel(doc, tgtName);
                    if (tgtLv == null) throw new Exception("target_level not found: " + tgtName);
                    if (tgtLv.Id.IntegerValue == srcLv.Id.IntegerValue) continue;

                    int tgtIdx = sortedLevels.FindIndex(l => l.Id.IntegerValue == tgtLv.Id.IntegerValue);
                    Level tgtNextLv = (tgtIdx >= 0 && tgtIdx + 1 < sortedLevels.Count) ? sortedLevels[tgtIdx + 1] : null;
                    double dzFt = tgtLv.Elevation - srcLv.Elevation;
                    bool movingUp = dzFt >= 0;

                    int lvCreated = 0;

                    // A) Copy non-beam elements via ElementTransformUtils + cleanly rebind Base/Top Level parameters!
                    if (copyGroupIds.Count > 0)
                    {
                        var pasted = ElementTransformUtils.CopyElements(
                            doc, copyGroupIds, doc, Transform.CreateTranslation(new XYZ(0, 0, dzFt)), copyOpts).ToList();

                        for (int pi = 0; pi < pasted.Count; pi++)
                        {
                            ElementId nid = pasted[pi];
                            Element ne = doc.GetElement(nid);
                            if (ne == null) continue;
                            allCreatedIds.Add(nid);
                            lvCreated++;

                            Wall nw = ne as Wall;
                            if (nw != null)
                            {
                                double origBaseOff = 0.0, origTopOff = 0.0;
                                bool matchedWall = false;
                                LocationCurve nlc = nw.Location as LocationCurve;
                                if (nlc != null)
                                {
                                    XYZ nmid = nlc.Curve.Evaluate(0.5, true);
                                    double nx = RevitHelpers.ToMM(nmid.X), ny = RevitHelpers.ToMM(nmid.Y);
                                    int ntid = nw.GetTypeId().IntegerValue;
                                    double bestD = 250.0;
                                    foreach (var sp in srcWallSpecs)
                                    {
                                        if (sp.Item1 != ntid) continue;
                                        double d = Math.Sqrt((sp.Item2 - nx) * (sp.Item2 - nx) + (sp.Item3 - ny) * (sp.Item3 - ny));
                                        if (d < bestD)
                                        {
                                            bestD = d;
                                            origBaseOff = sp.Item4;
                                            origTopOff = sp.Item5;
                                            matchedWall = true;
                                        }
                                    }
                                }

                                Parameter bp = nw.get_Parameter(BuiltInParameter.WALL_BASE_CONSTRAINT);
                                Parameter bo = nw.get_Parameter(BuiltInParameter.WALL_BASE_OFFSET);
                                Parameter tp = nw.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE);
                                Parameter to = nw.get_Parameter(BuiltInParameter.WALL_TOP_OFFSET);
                                bool hasTopLv = tp != null && !tp.IsReadOnly && tp.AsElementId() != ElementId.InvalidElementId;

                                if (movingUp && adjustTop && tgtNextLv != null && hasTopLv)
                                {
                                    try { tp.Set(tgtNextLv.Id); } catch { }
                                    if (matchedWall && to != null && !to.IsReadOnly) try { to.Set(origTopOff); } catch { }
                                }
                                if (bp != null && !bp.IsReadOnly) try { bp.Set(tgtLv.Id); } catch { }
                                if (matchedWall && bo != null && !bo.IsReadOnly) try { bo.Set(origBaseOff); } catch { }
                                if (!movingUp && adjustTop && tgtNextLv != null && hasTopLv)
                                {
                                    try { tp.Set(tgtNextLv.Id); } catch { }
                                    if (matchedWall && to != null && !to.IsReadOnly) try { to.Set(origTopOff); } catch { }
                                }
                                continue;
                            }

                            Floor nfl = ne as Floor;
                            if (nfl != null)
                            {
                                Parameter lp = nfl.get_Parameter(BuiltInParameter.LEVEL_PARAM);
                                Parameter ho = nfl.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM);
                                double curZ = ((lp != null && doc.GetElement(lp.AsElementId()) is Level)
                                    ? ((Level)doc.GetElement(lp.AsElementId())).Elevation : tgtLv.Elevation)
                                    + (ho != null ? ho.AsDouble() : 0.0);
                                double cleanOff = curZ - tgtLv.Elevation;
                                if (lp != null && !lp.IsReadOnly) try { lp.Set(tgtLv.Id); } catch { }
                                if (ho != null && !ho.IsReadOnly) try { ho.Set(Math.Abs(cleanOff) < 1e-4 ? 0.0 : cleanOff); } catch { }
                                continue;
                            }

                            Stairs nst = ne as Stairs;
                            if (nst != null)
                            {
                                Parameter sbp = nst.get_Parameter(BuiltInParameter.STAIRS_BASE_LEVEL_PARAM);
                                Parameter stp = nst.get_Parameter(BuiltInParameter.STAIRS_TOP_LEVEL_PARAM);
                                if (movingUp)
                                {
                                    if (adjustTop && tgtNextLv != null && stp != null && !stp.IsReadOnly) try { stp.Set(tgtNextLv.Id); } catch { }
                                    if (sbp != null && !sbp.IsReadOnly) try { sbp.Set(tgtLv.Id); } catch { }
                                }
                                else
                                {
                                    if (sbp != null && !sbp.IsReadOnly) try { sbp.Set(tgtLv.Id); } catch { }
                                    if (adjustTop && tgtNextLv != null && stp != null && !stp.IsReadOnly) try { stp.Set(tgtNextLv.Id); } catch { }
                                }
                                continue;
                            }

                            FamilyInstance nfi = ne as FamilyInstance;
                            if (nfi != null && nfi.Category != null)
                            {
                                int bic = nfi.Category.Id.IntegerValue;
                                if (bic == (int)BuiltInCategory.OST_Columns || bic == (int)BuiltInCategory.OST_StructuralColumns)
                                {
                                    double colBaseOff = 0.0, colTopOff = 0.0;
                                    LocationPoint nlp = nfi.Location as LocationPoint;
                                    if (nlp != null)
                                    {
                                        double nx = RevitHelpers.ToMM(nlp.Point.X), ny = RevitHelpers.ToMM(nlp.Point.Y);
                                        int ntid = nfi.GetTypeId().IntegerValue;
                                        double bestD = 250.0;
                                        foreach (var sp in srcColSpecs)
                                        {
                                            if (sp.Item1 != ntid) continue;
                                            double d = Math.Sqrt((sp.Item2 - nx) * (sp.Item2 - nx) + (sp.Item3 - ny) * (sp.Item3 - ny));
                                            if (d < bestD)
                                            {
                                                bestD = d;
                                                colBaseOff = sp.Item4;
                                                colTopOff = sp.Item5;
                                            }
                                        }
                                    }
                                    Parameter cbp = nfi.get_Parameter(BuiltInParameter.FAMILY_BASE_LEVEL_PARAM);
                                    Parameter ctp = nfi.get_Parameter(BuiltInParameter.FAMILY_TOP_LEVEL_PARAM);
                                    Parameter cbo = nfi.get_Parameter(BuiltInParameter.FAMILY_BASE_LEVEL_OFFSET_PARAM);
                                    Parameter cto = nfi.get_Parameter(BuiltInParameter.FAMILY_TOP_LEVEL_OFFSET_PARAM);
                                    if (movingUp)
                                    {
                                        if (adjustTop && tgtNextLv != null && ctp != null && !ctp.IsReadOnly) try { ctp.Set(tgtNextLv.Id); } catch { }
                                        if (cbp != null && !cbp.IsReadOnly) try { cbp.Set(tgtLv.Id); } catch { }
                                    }
                                    else
                                    {
                                        if (cbp != null && !cbp.IsReadOnly) try { cbp.Set(tgtLv.Id); } catch { }
                                        if (adjustTop && tgtNextLv != null && ctp != null && !ctp.IsReadOnly) try { ctp.Set(tgtNextLv.Id); } catch { }
                                    }
                                    if (cbo != null && !cbo.IsReadOnly) try { cbo.Set(colBaseOff); } catch { }
                                    if (cto != null && !cto.IsReadOnly && adjustTop && tgtNextLv != null) try { cto.Set(colTopOff); } catch { }
                                }
                                else if (bic == (int)BuiltInCategory.OST_Doors || bic == (int)BuiltInCategory.OST_Windows)
                                {
                                    Parameter flp = nfi.get_Parameter(BuiltInParameter.FAMILY_LEVEL_PARAM);
                                    Parameter shp = nfi.get_Parameter(BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM);
                                    double curBase = (flp != null && doc.GetElement(flp.AsElementId()) is Level)
                                        ? ((Level)doc.GetElement(flp.AsElementId())).Elevation : tgtLv.Elevation;
                                    double curSill = shp != null ? shp.AsDouble() : 0.0;
                                    double cleanSill = (curBase + curSill) - tgtLv.Elevation;
                                    if (flp != null && !flp.IsReadOnly) try { flp.Set(tgtLv.Id); } catch { }
                                    if (shp != null && !shp.IsReadOnly) try { shp.Set(Math.Abs(cleanSill) < 1e-4 ? 0.0 : cleanSill); } catch { }
                                }
                            }
                        }
                    }

                    // B) Native recreation of Structural Beams directly bound to target reference level (zero offset drift!)
                    int beamsCopied = 0;
                    foreach (FamilyInstance srcBm in srcBeams)
                    {
                        LocationCurve lc = srcBm.Location as LocationCurve;
                        if (lc == null || lc.Curve == null) continue;
                        Level srcRefLv = ResolveElementLevel(doc, srcBm, sortedLevels) ?? srcLv;
                        Level beamTgtLv = (srcNextLv != null && srcRefLv.Id.IntegerValue == srcNextLv.Id.IntegerValue && tgtNextLv != null)
                            ? tgtNextLv : tgtLv;
                        double beamDz = beamTgtLv.Elevation - srcRefLv.Elevation;

                        Curve newCurve = lc.Curve.CreateTransformed(Transform.CreateTranslation(new XYZ(0, 0, beamDz)));
                        FamilySymbol bSym = srcBm.Symbol;
                        if (!bSym.IsActive) bSym.Activate();
                        FamilyInstance newBm = doc.Create.NewFamilyInstance(newCurve, bSym, beamTgtLv, StructuralType.Beam);

                        Parameter srcZOff = srcBm.get_Parameter(BuiltInParameter.Z_OFFSET_VALUE);
                        Parameter dstZOff = newBm.get_Parameter(BuiltInParameter.Z_OFFSET_VALUE);
                        if (srcZOff != null && dstZOff != null && !dstZOff.IsReadOnly)
                        {
                            try { dstZOff.Set(srcZOff.AsDouble()); } catch { }
                        }
                        allCreatedIds.Add(newBm.Id);
                        lvCreated++;
                        beamsCopied++;
                    }

                    perLevelStats.Add(new Dictionary<string, object>
                    {
                        { "target_level", tgtLv.Name },
                        { "elevation_mm", RevitHelpers.ToMM(tgtLv.Elevation) },
                        { "top_level_bound", tgtNextLv != null ? tgtNextLv.Name : null },
                        { "elements_created", lvCreated },
                        { "beams_created", beamsCopied }
                    });
                }

                TagBatch(doc, allCreatedIds, batchId);
                doc.Regenerate();
                txStatus = tx.Commit();
            }

            bool committedCopy = (txStatus == TransactionStatus.Committed);
            var aliveCopy = committedCopy ? allCreatedIds.Where(id => doc.GetElement(id) != null).ToList() : new List<ElementId>();
            if (committedCopy && aliveCopy.Count > 0) RecordCommittedBatch(doc, batchId, aliveCopy);
            return new Dictionary<string, object>
            {
                { "ok", committedCopy && pre.Errors.Count == 0 && aliveCopy.Count > 0 },
                { "committed", committedCopy },
                { "tx_status", txStatus.ToString() },
                { "batch_id", batchId },
                { "source_level", srcLv.Name },
                { "source_group_count", copyGroupIds.Count + srcBeams.Count },
                { "total_created", aliveCopy.Count },
                { "succeeded_ids", aliveCopy.Select(x => x.IntegerValue).ToList() },
                { "target_results", perLevelStats },
                { "warnings", pre.Warnings },
                { "failure_errors", pre.Errors }
            };
        }

        // =====================================================================
        // 4. PURE-TEXT 3D SPATIAL CLASH & UNSUPPORTED-BEAM RADAR (FOR DSH)
        // =====================================================================
        private static bool AabbOverlapMm(BoundingBoxXYZ a, BoundingBoxXYZ b, double tolMm,
            out double ovX, out double ovY, out double ovZ)
        {
            ovX = 0; ovY = 0; ovZ = 0;
            if (a == null || b == null) return false;
            double ax0 = RevitHelpers.ToMM(a.Min.X), ax1 = RevitHelpers.ToMM(a.Max.X);
            double ay0 = RevitHelpers.ToMM(a.Min.Y), ay1 = RevitHelpers.ToMM(a.Max.Y);
            double az0 = RevitHelpers.ToMM(a.Min.Z), az1 = RevitHelpers.ToMM(a.Max.Z);

            double bx0 = RevitHelpers.ToMM(b.Min.X), bx1 = RevitHelpers.ToMM(b.Max.X);
            double by0 = RevitHelpers.ToMM(b.Min.Y), by1 = RevitHelpers.ToMM(b.Max.Y);
            double bz0 = RevitHelpers.ToMM(b.Min.Z), bz1 = RevitHelpers.ToMM(b.Max.Z);

            ovX = Math.Min(ax1, bx1) - Math.Max(ax0, bx0);
            ovY = Math.Min(ay1, by1) - Math.Max(ay0, by0);
            ovZ = Math.Min(az1, bz1) - Math.Max(az0, bz0);
            return ovX > tolMm && ovY > tolMm && ovZ > tolMm;
        }

        private static bool PointInExpandedBoxXYAndNearZ(double pxMm, double pyMm, double pzMm, BoundingBoxXYZ bb, double xyPadMm, double zPadMm)
        {
            if (bb == null) return false;
            double x0 = RevitHelpers.ToMM(bb.Min.X) - xyPadMm, x1 = RevitHelpers.ToMM(bb.Max.X) + xyPadMm;
            double y0 = RevitHelpers.ToMM(bb.Min.Y) - xyPadMm, y1 = RevitHelpers.ToMM(bb.Max.Y) + xyPadMm;
            double z0 = RevitHelpers.ToMM(bb.Min.Z) - zPadMm, z1 = RevitHelpers.ToMM(bb.Max.Z) + zPadMm;
            return pxMm >= x0 && pxMm <= x1 && pyMm >= y0 && pyMm <= y1 && pzMm >= z0 && pzMm <= z1;
        }

        private Dictionary<string, object> HandleClashCheck(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };

            double tolMm = Math.Max(5.0, GetDouble(payload, "tolerance_mm", 20.0));
            double supportTolMm = Math.Max(50.0, GetDouble(payload, "support_tolerance_mm", 220.0));
            double minHeadroomMm = Math.Max(1800.0, GetDouble(payload, "min_stair_headroom_mm", 2000.0));

            var sortedLevels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>()
                .OrderBy(l => l.Elevation).ToList();
            double lowestLvZMm = sortedLevels.Count > 0 ? RevitHelpers.ToMM(sortedLevels[0].Elevation) : 0.0;

            var beams = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_StructuralFraming)
                .WhereElementIsNotElementType().Cast<FamilyInstance>().ToList();
            var cols = new FilteredElementCollector(doc)
                .WherePasses(new ElementMulticategoryFilter(new BuiltInCategory[] { BuiltInCategory.OST_StructuralColumns, BuiltInCategory.OST_Columns }))
                .WhereElementIsNotElementType().ToList();
            var walls = new FilteredElementCollector(doc).OfClass(typeof(Wall)).Cast<Wall>().ToList();
            var floors = new FilteredElementCollector(doc).OfClass(typeof(Floor)).Cast<Floor>().ToList();
            var fnds = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_StructuralFoundation)
                .WhereElementIsNotElementType().ToList();
            var openings = new FilteredElementCollector(doc)
                .WherePasses(new ElementMulticategoryFilter(new BuiltInCategory[] { BuiltInCategory.OST_Doors, BuiltInCategory.OST_Windows }))
                .WhereElementIsNotElementType().Cast<FamilyInstance>().ToList();
            var stairs = new FilteredElementCollector(doc).OfClass(typeof(Stairs)).Cast<Stairs>().ToList();

            // Pre-cache all BoundingBoxes ONCE before nested loops (~15-20x faster on 1,000+ beam megastructures!)
            var beamBbs = beams.Select(e => e.get_BoundingBox(null)).ToArray();
            var colBbs = cols.Select(e => e.get_BoundingBox(null)).ToArray();
            var wallBbs = walls.Select(e => e.get_BoundingBox(null)).ToArray();
            var floorBbs = floors.Select(e => e.get_BoundingBox(null)).ToArray();
            var fndBbs = fnds.Select(e => e.get_BoundingBox(null)).ToArray();
            var openBbs = openings.Select(e => e.get_BoundingBox(null)).ToArray();
            var stairBbs = stairs.Select(e => e.get_BoundingBox(null)).ToArray();

            var beamOpeningClashes = new List<object>();
            var unsupportedBeams = new List<object>();
            var colOpeningClashes = new List<object>();
            var floatingColumns = new List<object>();
            var beamStairClashes = new List<object>();
            var duplicateOverlaps = new List<object>();
            var readableReport = new List<string>();

            // 1) Beam vs Door/Window Hard Clashes + 2) Unsupported / Floating Beam Ends + 5) Beam vs Stair Clashes
            for (int bmIdx = 0; bmIdx < beams.Count; bmIdx++)
            {
                FamilyInstance bm = beams[bmIdx];
                BoundingBoxXYZ bbb = beamBbs[bmIdx];
                if (bbb == null) continue;
                Level blv = ResolveElementLevel(doc, bm, sortedLevels);
                string blvName = blv != null ? blv.Name : "?";
                string bLabel = bm.Symbol != null ? bm.Symbol.Name : bm.Name;

                // 1a) Beam vs Door/Window
                for (int oi = 0; oi < openings.Count; oi++)
                {
                    FamilyInstance op = openings[oi];
                    BoundingBoxXYZ obb = openBbs[oi];
                    double ovX, ovY, ovZ;
                    if (AabbOverlapMm(bbb, obb, tolMm, out ovX, out ovY, out ovZ))
                    {
                        string opKind = (op.Category != null && op.Category.Id.IntegerValue == (int)BuiltInCategory.OST_Doors) ? "门" : "窗";
                        Level olv = ResolveElementLevel(doc, op, sortedLevels);
                        string olvName = olv != null ? olv.Name : "?";
                        double bmBotZ = RevitHelpers.ToMM(bbb.Min.Z);
                        double opTopZ = RevitHelpers.ToMM(obb.Max.Z);

                        beamOpeningClashes.Add(new Dictionary<string, object>
                        {
                            { "beam_id", bm.Id.IntegerValue },
                            { "beam_type", bLabel },
                            { "beam_level", blvName },
                            { "beam_bottom_z_mm", bmBotZ },
                            { "opening_id", op.Id.IntegerValue },
                            { "opening_kind", opKind },
                            { "opening_level", olvName },
                            { "opening_top_z_mm", opTopZ },
                            { "intrusion_z_mm", Math.Round(ovZ, 1) }
                        });
                        if (readableReport.Count < 40)
                        {
                            readableReport.Add(string.Format(
                                "[梁压{0}] {1} 梁#{2}({3}, 梁底Z={4:F0}mm) 侵入 {5} {0}#{6}(顶Z={7:F0}mm) 达 {8:F0}mm -> 建议减小梁高或下调门窗顶标高",
                                opKind, blvName, bm.Id.IntegerValue, bLabel, bmBotZ, olvName, op.Id.IntegerValue, opTopZ, ovZ));
                        }
                    }
                }

                // 1b) Beam vs Stair Headroom / Direct Collision
                for (int si = 0; si < stairs.Count; si++)
                {
                    Stairs st = stairs[si];
                    BoundingBoxXYZ sbb = stairBbs[si];
                    double ovX, ovY, ovZ;
                    if (AabbOverlapMm(bbb, sbb, 30.0, out ovX, out ovY, out ovZ))
                    {
                        if (ovX > 250.0 && ovY > 250.0)
                        {
                            beamStairClashes.Add(new Dictionary<string, object>
                            {
                                { "beam_id", bm.Id.IntegerValue },
                                { "beam_type", bLabel },
                                { "stair_id", st.Id.IntegerValue },
                                { "overlap_xyz_mm", new double[] { Math.Round(ovX, 1), Math.Round(ovY, 1), Math.Round(ovZ, 1) } }
                            });
                            if (readableReport.Count < 40)
                            {
                                readableReport.Add(string.Format(
                                    "[梁碰楼梯] {0} 梁#{1}({2}) 穿过楼梯#{3} 梯段净空区 (重合 {4:F0}x{5:F0}x{6:F0}mm) -> 建议移除楼梯井内横梁或移至梯段边界",
                                    blvName, bm.Id.IntegerValue, bLabel, st.Id.IntegerValue, ovX, ovY, ovZ));
                            }
                        }
                    }
                }

                // 2) Beam Endpoint Support Radar
                bool isCantilever = bLabel.Contains("挑") || bLabel.IndexOf("XL", StringComparison.OrdinalIgnoreCase) >= 0;
                LocationCurve lc = bm.Location as LocationCurve;
                if (lc != null && lc.Curve != null)
                {
                    double bmMinZMm = RevitHelpers.ToMM(bbb.Min.Z);
                    double bmMidZMm = 0.5 * RevitHelpers.ToMM(bbb.Min.Z + bbb.Max.Z);
                    bool[] endSupported = new bool[2];
                    double[][] endCoords = new double[2][];

                    for (int ei = 0; ei < 2; ei++)
                    {
                        XYZ ep = lc.Curve.GetEndPoint(ei);
                        double ex = RevitHelpers.ToMM(ep.X), ey = RevitHelpers.ToMM(ep.Y);
                        endCoords[ei] = new double[] { Math.Round(ex, 1), Math.Round(ey, 1), Math.Round(bmMidZMm, 1) };

                        bool sup = false;
                        for (int ci = 0; ci < cols.Count && !sup; ci++)
                        {
                            if (PointInExpandedBoxXYAndNearZ(ex, ey, bmMinZMm, colBbs[ci], supportTolMm, 350.0))
                                sup = true;
                        }
                        for (int wi = 0; wi < walls.Count && !sup; wi++)
                        {
                            if (PointInExpandedBoxXYAndNearZ(ex, ey, bmMinZMm, wallBbs[wi], supportTolMm, 350.0))
                                sup = true;
                        }
                        for (int bi = 0; bi < beams.Count && !sup; bi++)
                        {
                            if (bi == bmIdx) continue;
                            if (PointInExpandedBoxXYAndNearZ(ex, ey, bmMidZMm, beamBbs[bi], supportTolMm, 350.0))
                                sup = true;
                        }
                        endSupported[ei] = sup;
                    }

                    if ((!endSupported[0] && !endSupported[1]) || (!isCantilever && (!endSupported[0] || !endSupported[1])))
                    {
                        string whichEnd = (!endSupported[0] && !endSupported[1]) ? "两端均悬空" : (!endSupported[0] ? "起点(p0)悬空" : "终点(p1)悬空");
                        double[] badPt = !endSupported[0] ? endCoords[0] : endCoords[1];
                        unsupportedBeams.Add(new Dictionary<string, object>
                        {
                            { "beam_id", bm.Id.IntegerValue },
                            { "beam_type", bLabel },
                            { "level", blvName },
                            { "status", whichEnd },
                            { "p0_supported", endSupported[0] },
                            { "p1_supported", endSupported[1] },
                            { "unsupported_pt_mm", badPt }
                        });
                        if (readableReport.Count < 40)
                        {
                            readableReport.Add(string.Format(
                                "[悬空梁] {0} 梁#{1}({2}) {3} (悬空点 X={4:F0}, Y={5:F0}mm 未搭在任何柱/主梁/承重墙上)",
                                blvName, bm.Id.IntegerValue, bLabel, whichEnd, badPt[0], badPt[1]));
                        }
                    }
                }
            }

            // 3) Column vs Door/Window Blocking + 4) Floating Upper-Story Columns
            for (int colIdx = 0; colIdx < cols.Count; colIdx++)
            {
                Element col = cols[colIdx];
                BoundingBoxXYZ cbb = colBbs[colIdx];
                if (cbb == null) continue;
                Level clv = ResolveElementLevel(doc, col, sortedLevels);
                string clvName = clv != null ? clv.Name : "?";

                for (int oi = 0; oi < openings.Count; oi++)
                {
                    FamilyInstance op = openings[oi];
                    BoundingBoxXYZ obb = openBbs[oi];
                    double ovX, ovY, ovZ;
                    if (AabbOverlapMm(cbb, obb, tolMm + 15.0, out ovX, out ovY, out ovZ))
                    {
                        string opKind = (op.Category != null && op.Category.Id.IntegerValue == (int)BuiltInCategory.OST_Doors) ? "门" : "窗";
                        colOpeningClashes.Add(new Dictionary<string, object>
                        {
                            { "column_id", col.Id.IntegerValue },
                            { "column_level", clvName },
                            { "opening_id", op.Id.IntegerValue },
                            { "opening_kind", opKind },
                            { "overlap_xyz_mm", new double[] { Math.Round(ovX, 1), Math.Round(ovY, 1), Math.Round(ovZ, 1) } }
                        });
                        if (readableReport.Count < 40)
                        {
                            readableReport.Add(string.Format(
                                "[柱挡{0}] {1} 柱#{2} 与 {0}#{3} 发生硬碰撞 (重合 {4:F0}x{5:F0}mm) -> 建议平移门窗避开框架柱",
                                opKind, clvName, col.Id.IntegerValue, op.Id.IntegerValue, ovX, ovY));
                        }
                    }
                }

                // Check upper-story column vertical load transfer
                double colMinZ = RevitHelpers.ToMM(cbb.Min.Z);
                if (colMinZ > lowestLvZMm + 400.0)
                {
                    double cx = 0.5 * RevitHelpers.ToMM(cbb.Min.X + cbb.Max.X);
                    double cy = 0.5 * RevitHelpers.ToMM(cbb.Min.Y + cbb.Max.Y);
                    bool supported = false;

                    for (int i = 0; i < cols.Count && !supported; i++)
                    {
                        if (i == colIdx) continue;
                        BoundingBoxXYZ lbb = colBbs[i];
                        if (lbb != null && Math.Abs(RevitHelpers.ToMM(lbb.Max.Z) - colMinZ) < 350.0 &&
                            PointInExpandedBoxXYAndNearZ(cx, cy, colMinZ, lbb, 150.0, 400.0))
                            supported = true;
                    }
                    for (int i = 0; i < beams.Count && !supported; i++)
                    {
                        if (PointInExpandedBoxXYAndNearZ(cx, cy, colMinZ, beamBbs[i], 150.0, 350.0))
                            supported = true;
                    }
                    for (int i = 0; i < floors.Count && !supported; i++)
                    {
                        if (PointInExpandedBoxXYAndNearZ(cx, cy, colMinZ, floorBbs[i], 100.0, 300.0))
                            supported = true;
                    }
                    for (int i = 0; i < fnds.Count && !supported; i++)
                    {
                        if (PointInExpandedBoxXYAndNearZ(cx, cy, colMinZ, fndBbs[i], 150.0, 350.0))
                            supported = true;
                    }

                    if (!supported)
                    {
                        floatingColumns.Add(new Dictionary<string, object>
                        {
                            { "column_id", col.Id.IntegerValue },
                            { "level", clvName },
                            { "base_xyz_mm", new double[] { Math.Round(cx, 1), Math.Round(cy, 1), Math.Round(colMinZ, 1) } }
                        });
                        if (readableReport.Count < 40)
                        {
                            readableReport.Add(string.Format(
                                "[悬空柱] {0} 柱#{1} 柱脚 (X={2:F0}, Y={3:F0}, Z={4:F0}mm) 下方无下层柱、转换梁或楼板支承",
                                clvName, col.Id.IntegerValue, cx, cy, colMinZ));
                        }
                    }
                }
            }

            // 6) Duplicate Overlapping Structural Members (Beams, Columns, Foundations — pre-cached BBoxes!)
            var structPool = new List<Element>();
            var poolBbs = new List<BoundingBoxXYZ>();
            for (int i = 0; i < beams.Count; i++) { structPool.Add(beams[i]); poolBbs.Add(beamBbs[i]); }
            for (int i = 0; i < cols.Count; i++) { structPool.Add(cols[i]); poolBbs.Add(colBbs[i]); }
            for (int i = 0; i < fnds.Count; i++) { structPool.Add(fnds[i]); poolBbs.Add(fndBbs[i]); }
            var poolCatIds = structPool.Select(e => e.Category != null ? e.Category.Id.IntegerValue : -1).ToArray();
            var poolVols = poolBbs.Select(bb => bb == null ? 0.0 : Math.Max(1.0,
                RevitHelpers.ToMM(bb.Max.X - bb.Min.X) * RevitHelpers.ToMM(bb.Max.Y - bb.Min.Y) * RevitHelpers.ToMM(bb.Max.Z - bb.Min.Z))).ToArray();

            for (int i = 0; i < structPool.Count; i++)
            {
                BoundingBoxXYZ a = poolBbs[i];
                if (a == null) continue;
                int catA = poolCatIds[i];
                double volA = poolVols[i];
                for (int j = i + 1; j < structPool.Count; j++)
                {
                    if (catA != poolCatIds[j]) continue;
                    BoundingBoxXYZ b = poolBbs[j];
                    double ovX, ovY, ovZ;
                    if (AabbOverlapMm(a, b, 30.0, out ovX, out ovY, out ovZ))
                    {
                        double ovVol = ovX * ovY * ovZ;
                        double ratio = ovVol / Math.Min(volA, poolVols[j]);
                        if (ratio >= 0.85)
                        {
                            duplicateOverlaps.Add(new Dictionary<string, object>
                            {
                                { "category", structPool[i].Category.Name },
                                { "id_a", structPool[i].Id.IntegerValue },
                                { "id_b", structPool[j].Id.IntegerValue },
                                { "overlap_ratio", Math.Round(ratio, 2) }
                            });
                            if (readableReport.Count < 40)
                            {
                                readableReport.Add(string.Format(
                                    "[重复重叠构件] {0} #{1} 与 #{2} 空间重合度 {3:P0} -> 疑似重复放置，建议删除其中一个",
                                    structPool[i].Category.Name, structPool[i].Id.IntegerValue, structPool[j].Id.IntegerValue, ratio));
                            }
                        }
                    }
                }
            }

            int totalIssues = beamOpeningClashes.Count + unsupportedBeams.Count + colOpeningClashes.Count
                + floatingColumns.Count + beamStairClashes.Count + duplicateOverlaps.Count;

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "passed", totalIssues == 0 },
                { "total_clashes", totalIssues },
                { "checked_counts", new Dictionary<string, int>
                    {
                        { "beams", beams.Count },
                        { "columns", cols.Count },
                        { "foundations", fnds.Count },
                        { "walls", walls.Count },
                        { "openings", openings.Count },
                        { "stairs", stairs.Count }
                    }
                },
                { "beam_opening_clashes", beamOpeningClashes },
                { "unsupported_beams", unsupportedBeams },
                { "column_opening_clashes", colOpeningClashes },
                { "floating_columns", floatingColumns },
                { "beam_stair_clashes", beamStairClashes },
                { "duplicate_overlaps", duplicateOverlaps },
                { "readable_report", readableReport }
            };
        }

        // =====================================================================
        // 5. ANTI-AMNESIA ULTRA-COMPACT TOPOLOGICAL SUMMARY (FOR MULTI-STORY)
        // =====================================================================
        private Dictionary<string, object> HandleSpatialSummary(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };

            var sortedLevels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>()
                .OrderBy(l => l.Elevation).ToList();

            var xGrids = new List<KeyValuePair<string, double>>();
            var yGrids = new List<KeyValuePair<string, double>>();
            foreach (Grid g in new FilteredElementCollector(doc).OfClass(typeof(Grid)).Cast<Grid>())
            {
                Curve c = g.Curve;
                if (c == null) continue;
                XYZ p0 = c.GetEndPoint(0), p1 = c.GetEndPoint(1);
                double x0 = RevitHelpers.ToMM(p0.X), y0 = RevitHelpers.ToMM(p0.Y);
                double x1 = RevitHelpers.ToMM(p1.X), y1 = RevitHelpers.ToMM(p1.Y);
                if (Math.Abs(x1 - x0) < 20.0) xGrids.Add(new KeyValuePair<string, double>(g.Name, Math.Round(0.5 * (x0 + x1), 1)));
                else if (Math.Abs(y1 - y0) < 20.0) yGrids.Add(new KeyValuePair<string, double>(g.Name, Math.Round(0.5 * (y0 + y1), 1)));
            }
            xGrids = xGrids.OrderBy(k => k.Value).ToList();
            yGrids = yGrids.OrderBy(k => k.Value).ToList();

            var xSpans = new List<double>();
            for (int i = 0; i + 1 < xGrids.Count; i++) xSpans.Add(Math.Round(xGrids[i + 1].Value - xGrids[i].Value, 1));
            var ySpans = new List<double>();
            for (int i = 0; i + 1 < yGrids.Count; i++) ySpans.Add(Math.Round(yGrids[i + 1].Value - yGrids[i].Value, 1));

            // Initialize per-level counters
            var lvStats = new Dictionary<int, int[]>(); // [cols, beams, walls, floors, doors, windows, stairs, rooms, fnds]
            var lvFloorArea = new Dictionary<int, double>();
            var lvBounds = new Dictionary<int, double[]>(); // [minX, minY, maxX, maxY]
            foreach (Level lv in sortedLevels)
            {
                lvStats[lv.Id.IntegerValue] = new int[9];
                lvFloorArea[lv.Id.IntegerValue] = 0.0;
                lvBounds[lv.Id.IntegerValue] = new double[] { 1e9, 1e9, -1e9, -1e9 };
            }

            double allMinX = 1e9, allMinY = 1e9, allMinZ = 1e9, allMaxX = -1e9, allMaxY = -1e9, allMaxZ = -1e9;

            Action<Element, int> accElem = (el, slot) =>
            {
                Level lv = ResolveElementLevel(doc, el, sortedLevels);
                if (lv != null && lvStats.ContainsKey(lv.Id.IntegerValue))
                {
                    lvStats[lv.Id.IntegerValue][slot]++;
                    BoundingBoxXYZ bb = el.get_BoundingBox(null);
                    if (bb != null)
                    {
                        double x0 = RevitHelpers.ToMM(bb.Min.X), y0 = RevitHelpers.ToMM(bb.Min.Y), z0 = RevitHelpers.ToMM(bb.Min.Z);
                        double x1 = RevitHelpers.ToMM(bb.Max.X), y1 = RevitHelpers.ToMM(bb.Max.Y), z1 = RevitHelpers.ToMM(bb.Max.Z);
                        double[] b = lvBounds[lv.Id.IntegerValue];
                        if (x0 < b[0]) b[0] = x0; if (y0 < b[1]) b[1] = y0;
                        if (x1 > b[2]) b[2] = x1; if (y1 > b[3]) b[3] = y1;
                        if (x0 < allMinX) allMinX = x0; if (y0 < allMinY) allMinY = y0; if (z0 < allMinZ) allMinZ = z0;
                        if (x1 > allMaxX) allMaxX = x1; if (y1 > allMaxY) allMaxY = y1; if (z1 > allMaxZ) allMaxZ = z1;
                    }
                }
            };

            var colElems = new FilteredElementCollector(doc)
                .WherePasses(new ElementMulticategoryFilter(new BuiltInCategory[] { BuiltInCategory.OST_StructuralColumns, BuiltInCategory.OST_Columns }))
                .WhereElementIsNotElementType().ToList();
            foreach (Element e in colElems) accElem(e, 0);
            foreach (Element e in new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_StructuralFraming).WhereElementIsNotElementType()) accElem(e, 1);
            foreach (Element e in new FilteredElementCollector(doc).OfClass(typeof(Wall))) accElem(e, 2);
            foreach (Floor fl in new FilteredElementCollector(doc).OfClass(typeof(Floor)).Cast<Floor>())
            {
                accElem(fl, 3);
                Level lv = ResolveElementLevel(doc, fl, sortedLevels);
                if (lv != null && lvFloorArea.ContainsKey(lv.Id.IntegerValue))
                {
                    Parameter pa = fl.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED);
                    if (pa != null) lvFloorArea[lv.Id.IntegerValue] += pa.AsDouble() * 0.09290304;
                }
            }
            foreach (Element e in new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Doors).WhereElementIsNotElementType()) accElem(e, 4);
            foreach (Element e in new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Windows).WhereElementIsNotElementType()) accElem(e, 5);
            foreach (Element e in new FilteredElementCollector(doc).OfClass(typeof(Stairs))) accElem(e, 6);
            foreach (Room rm in new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Rooms).WhereElementIsNotElementType().Cast<Room>())
            {
                if (rm.Area > 0.01) accElem(rm, 7);
            }
            foreach (Element e in new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_StructuralFoundation).WhereElementIsNotElementType()) accElem(e, 8);

            var levelsOut = new List<object>();
            var sb = new StringBuilder();
            sb.AppendLine(string.Format("【模型空间拓扑摘要】文档: {0}", doc.Title));
            if (xGrids.Count > 0 || yGrids.Count > 0)
            {
                sb.AppendLine(string.Format("- X轴网({0}道): {1}",
                    xGrids.Count,
                    string.Join(", ", xGrids.Select(g => string.Format("{0}={1:F0}", g.Key, g.Value)).ToArray())));
                sb.AppendLine(string.Format("- Y轴网({0}道): {1}",
                    yGrids.Count,
                    string.Join(", ", yGrids.Select(g => string.Format("{0}={1:F0}", g.Key, g.Value)).ToArray())));
            }

            for (int i = 0; i < sortedLevels.Count; i++)
            {
                Level lv = sortedLevels[i];
                int lid = lv.Id.IntegerValue;
                int[] st = lvStats[lid];
                double elevMm = RevitHelpers.ToMM(lv.Elevation);
                double? storyH = (i + 1 < sortedLevels.Count)
                    ? (double?)Math.Round(RevitHelpers.ToMM(sortedLevels[i + 1].Elevation - lv.Elevation), 1)
                    : null;
                double[] bd = lvBounds[lid];
                bool hasBounds = bd[0] < bd[2];
                double areaM2 = Math.Round(lvFloorArea[lid], 1);

                var flags = new List<string>();
                bool isTopRoofLevel = (i == sortedLevels.Count - 1 && sortedLevels.Count > 1);
                if (!isTopRoofLevel)
                {
                    if (st[0] == 0 && st[2] == 0) flags.Add("empty_story");
                    if (st[3] == 0) flags.Add("no_floor_slab");
                }
                if (i > 0 && st[1] == 0 && colElems.Count > 0) flags.Add("no_beams_on_level");
                if (flags.Count == 0) flags.Add("populated");

                levelsOut.Add(new Dictionary<string, object>
                {
                    { "level", lv.Name },
                    { "elevation_mm", elevMm },
                    { "story_height_mm", storyH },
                    { "columns", st[0] },
                    { "beams", st[1] },
                    { "walls", st[2] },
                    { "floors", st[3] },
                    { "floor_area_m2", areaM2 },
                    { "doors", st[4] },
                    { "windows", st[5] },
                    { "stairs", st[6] },
                    { "rooms", st[7] },
                    { "foundations", st[8] },
                    { "xy_bounds_mm", hasBounds ? new double[] { Math.Round(bd[0], 0), Math.Round(bd[1], 0), Math.Round(bd[2], 0), Math.Round(bd[3], 0) } : null },
                    { "status_flags", flags }
                });

                sb.AppendLine(string.Format("- {0} (Z={1:F0}mm{2}): 柱={3}, 梁={4}, 墙={5}, 板={6}({7:F1}m²), 门={8}, 窗={9}, 梯={10}, 基础={11} [{12}]",
                    lv.Name, elevMm,
                    storyH.HasValue ? string.Format(", 层高{0:F0}", storyH.Value) : ", 顶标高",
                    st[0], st[1], st[2], st[3], areaM2, st[4], st[5], st[6], st[8],
                    string.Join("/", flags.ToArray())));
            }

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "doc_title", doc.Title },
                { "x_grids_mm", xGrids.Select(g => new Dictionary<string, object> { { "name", g.Key }, { "x_mm", g.Value } }).ToList() },
                { "y_grids_mm", yGrids.Select(g => new Dictionary<string, object> { { "name", g.Key }, { "y_mm", g.Value } }).ToList() },
                { "x_spans_mm", xSpans },
                { "y_spans_mm", ySpans },
                { "grid_intersections", xGrids.Count * yGrids.Count },
                { "overall_bounds_mm", allMinX < allMaxX ? new double[] { Math.Round(allMinX, 0), Math.Round(allMinY, 0), Math.Round(allMinZ, 0), Math.Round(allMaxX, 0), Math.Round(allMaxY, 0), Math.Round(allMaxZ, 0) } : null },
                { "levels_topology", levelsOut },
                { "digest_text", sb.ToString().TrimEnd() }
            };
        }

        // =====================================================================
        // 6. ONE-CLICK CIVIL BOM / QUANTITY TAKEOFF EXPORT TO EXCEL CSV (UTF-8 BOM)
        // =====================================================================
        private static void ComputeElementVolumeAndFaces(Element el, out double volM3, out double sideAreaM2, out double bottomAreaM2, out double topAreaM2)
        {
            volM3 = 0.0;
            sideAreaM2 = 0.0;
            bottomAreaM2 = 0.0;
            topAreaM2 = 0.0;
            if (el == null) return;

            const double Ft3ToM3 = 0.028316846592;
            const double Ft2ToM2 = 0.09290304;

            double solidVolFt3 = 0.0;
            var opt = new Options { DetailLevel = ViewDetailLevel.Fine };
            GeometryElement ge = el.get_Geometry(opt);
            if (ge != null)
            {
                var stack = new Stack<GeometryElement>();
                stack.Push(ge);
                while (stack.Count > 0)
                {
                    GeometryElement cur = stack.Pop();
                    if (cur == null) continue;
                    foreach (GeometryObject obj in cur)
                    {
                        Solid s = obj as Solid;
                        if (s != null && s.Volume > 1e-7)
                        {
                            solidVolFt3 += s.Volume;
                            foreach (Face f in s.Faces)
                            {
                                double aM2 = f.Area * Ft2ToM2;
                                double nz = 0.0;
                                PlanarFace pf = f as PlanarFace;
                                if (pf != null)
                                {
                                    nz = pf.FaceNormal.Z;
                                }
                                else
                                {
                                    try
                                    {
                                        BoundingBoxUV uvBox = f.GetBoundingBox();
                                        UV mid = new UV(0.5 * (uvBox.Min.U + uvBox.Max.U), 0.5 * (uvBox.Min.V + uvBox.Max.V));
                                        nz = f.ComputeNormal(mid).Z;
                                    }
                                    catch { nz = 0.0; }
                                }

                                if (nz > 0.75) topAreaM2 += aM2;
                                else if (nz < -0.75) bottomAreaM2 += aM2;
                                else sideAreaM2 += aM2;
                            }
                        }
                        else
                        {
                            GeometryInstance gi = obj as GeometryInstance;
                            if (gi != null)
                            {
                                GeometryElement sub = gi.GetInstanceGeometry();
                                if (sub != null) stack.Push(sub);
                            }
                        }
                    }
                }
            }

            Parameter pv = el.get_Parameter(BuiltInParameter.HOST_VOLUME_COMPUTED);
            if (pv != null && pv.StorageType == StorageType.Double && pv.AsDouble() > 1e-6)
                volM3 = pv.AsDouble() * Ft3ToM3;
            else
                volM3 = solidVolFt3 * Ft3ToM3;
        }

        private static string CsvEscape(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (s.Contains(",") || s.Contains("\"") || s.Contains("\n") || s.Contains("\r"))
                return "\"" + s.Replace("\"", "\"\"") + "\"";
            return s;
        }

        private class BomBucket
        {
            public string LevelName;
            public double LevelElevMm;
            public string CategoryLabel;
            public string MaterialClass;
            public int Count;
            public double VolumeM3;
            public double FormworkM2;
            public double RebarKg;
            public double RatioKgPerM3;
        }

        private Dictionary<string, object> HandleExportBomCsv(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };

            string outPath = GetString(payload, "out_path", null);
            if (string.IsNullOrEmpty(outPath))
            {
                string safeTitle = SanitizeFileName(string.IsNullOrEmpty(doc.Title) ? "RevitModel" : Path.GetFileNameWithoutExtension(doc.Title));
                string baseDir = !string.IsNullOrEmpty(doc.PathName) && File.Exists(doc.PathName)
                    ? Path.GetDirectoryName(doc.PathName)
                    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
                if (string.IsNullOrEmpty(baseDir) || !Directory.Exists(baseDir))
                    baseDir = Path.GetTempPath();
                outPath = Path.Combine(baseDir, safeTitle + "_BIM工程量汇总表.csv");
            }

            // Empirical rebar ratios (kg/m³) for Chinese civil engineering coursework (user-overridable)
            double ratioFnd = GetDouble(payload, "rebar_ratio_foundation", 70.0);
            double ratioCol = GetDouble(payload, "rebar_ratio_column", 115.0);
            double ratioBeam = GetDouble(payload, "rebar_ratio_beam", 105.0);
            double ratioSlab = GetDouble(payload, "rebar_ratio_slab", 75.0);
            double ratioConcWall = GetDouble(payload, "rebar_ratio_concrete_wall", 90.0);

            var sortedLevels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>()
                .OrderBy(l => l.Elevation).ToList();

            var buckets = new Dictionary<string, BomBucket>();

            Action<Level, string, string, double, double, double> addRow = (lv, catLabel, matClass, vol, formArea, ratio) =>
            {
                string lvName = lv != null ? lv.Name : "未分配标高";
                double lvElev = lv != null ? RevitHelpers.ToMM(lv.Elevation) : -999999.0;
                string key = lvName + "|" + catLabel + "|" + matClass;
                BomBucket b;
                if (!buckets.TryGetValue(key, out b))
                {
                    b = new BomBucket
                    {
                        LevelName = lvName,
                        LevelElevMm = lvElev,
                        CategoryLabel = catLabel,
                        MaterialClass = matClass,
                        RatioKgPerM3 = ratio
                    };
                    buckets[key] = b;
                }
                b.Count += 1;
                b.VolumeM3 += vol;
                b.FormworkM2 += formArea;
                b.RebarKg += vol * ratio;
            };

            // 1. Structural Foundations (模板 = 侧面面积)
            foreach (Element e in new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_StructuralFoundation).WhereElementIsNotElementType())
            {
                double vol, sideA, botA, topA;
                ComputeElementVolumeAndFaces(e, out vol, out sideA, out botA, out topA);
                addRow(ResolveElementLevel(doc, e, sortedLevels), "独立基础/承台", "现浇混凝土", vol, sideA, ratioFnd);
            }

            // 2. Columns (模板 = 四周柱侧面积)
            var colFilter = new ElementMulticategoryFilter(new BuiltInCategory[] { BuiltInCategory.OST_StructuralColumns, BuiltInCategory.OST_Columns });
            foreach (Element e in new FilteredElementCollector(doc).WherePasses(colFilter).WhereElementIsNotElementType())
            {
                double vol, sideA, botA, topA;
                ComputeElementVolumeAndFaces(e, out vol, out sideA, out botA, out topA);
                bool isStructCol = e.Category != null && e.Category.Id.IntegerValue == (int)BuiltInCategory.OST_StructuralColumns;
                string fn = (e is FamilyInstance && ((FamilyInstance)e).Symbol != null) ? ((FamilyInstance)e).Symbol.FamilyName : e.Name;
                bool isConcrete = isStructCol || fn.Contains("混凝土") || fn.Contains("砼") || fn.Contains("矩形柱") || fn.Contains("圆柱");
                addRow(ResolveElementLevel(doc, e, sortedLevels), isStructCol ? "框架结构柱" : "建筑/构造柱",
                    isConcrete ? "现浇混凝土" : "装饰/建筑构件", vol, sideA, isConcrete ? ratioCol : 0.0);
            }

            // 3. Structural Beams (模板 = 梁底面 + 两侧面)
            foreach (Element e in new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_StructuralFraming).WhereElementIsNotElementType())
            {
                double vol, sideA, botA, topA;
                ComputeElementVolumeAndFaces(e, out vol, out sideA, out botA, out topA);
                string fn = (e is FamilyInstance && ((FamilyInstance)e).Symbol != null) ? ((FamilyInstance)e).Symbol.FamilyName : e.Name;
                bool isSteel = fn.Contains("钢") || fn.IndexOf("Steel", StringComparison.OrdinalIgnoreCase) >= 0;
                addRow(ResolveElementLevel(doc, e, sortedLevels), "结构框架梁",
                    isSteel ? "型钢构件" : "现浇混凝土", vol, isSteel ? 0.0 : (sideA + botA), isSteel ? 0.0 : ratioBeam);
            }

            // 4. Floor Slabs (模板 = 板底面 + 板侧边模)
            foreach (Floor fl in new FilteredElementCollector(doc).OfClass(typeof(Floor)).Cast<Floor>())
            {
                string ftn = fl.FloorType != null ? fl.FloorType.Name : "";
                bool isSiteRoad = ftn.Contains("道路") || ftn.Contains("人行道");
                double vol, sideA, botA, topA;
                ComputeElementVolumeAndFaces(fl, out vol, out sideA, out botA, out topA);
                addRow(ResolveElementLevel(doc, fl, sortedLevels),
                    isSiteRoad ? "场地道路/铺装" : (ftn.Contains("坡道") ? "混凝土斜坡道" : "现浇楼板"),
                    isSiteRoad ? "场地铺装" : "现浇混凝土",
                    vol, isSiteRoad ? sideA : (botA + sideA), isSiteRoad ? 0.0 : ratioSlab);
            }

            // 5. Walls — Distinguish Cast-in-Place Concrete Shear/Retaining Walls vs Masonry Infill Walls!
            foreach (Wall w in new FilteredElementCollector(doc).OfClass(typeof(Wall)).Cast<Wall>())
            {
                if (w.WallType != null && w.WallType.Kind == WallKind.Curtain) continue;
                string wtn = w.WallType != null ? w.WallType.Name : "";
                Parameter su = w.get_Parameter(BuiltInParameter.WALL_STRUCTURAL_SIGNIFICANT);
                bool isConcreteWall = (su != null && su.AsInteger() == 1)
                    || wtn.Contains("剪力墙") || wtn.Contains("混凝土") || wtn.Contains("砼") || wtn.Contains("挡土");
                // If explicitly masonry block/brick name, classify as masonry even if structural flag set
                if (wtn.Contains("砌块") || wtn.Contains("砌体") || wtn.Contains("砖")) isConcreteWall = false;

                double vol, sideA, botA, topA;
                ComputeElementVolumeAndFaces(w, out vol, out sideA, out botA, out topA);
                Parameter pa = w.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED);
                double oneSideM2 = (pa != null && pa.AsDouble() > 1e-6) ? (pa.AsDouble() * 0.09290304) : (0.5 * sideA);

                addRow(ResolveElementLevel(doc, w, sortedLevels),
                    isConcreteWall ? "剪力墙/混凝土墙" : "砌体填充墙",
                    isConcreteWall ? "现浇混凝土" : "砌体墙(免支模)",
                    vol, isConcreteWall ? (2.0 * oneSideM2) : 0.0, isConcreteWall ? ratioConcWall : 0.0);
            }

            // 6. Real 3D Modeled OST_Rebar Steel Weight Takeoff (v5.0 exact by diameter & level!)
            var realRebars = new FilteredElementCollector(doc).OfClass(typeof(Rebar)).Cast<Rebar>().ToList();
            int realRebarCount = realRebars.Count;
            int realRebarTotalBars = 0;
            double realRebarTotalLenM = 0.0;
            double realRebarTotalKg = 0.0;
            var rebarByDia = new Dictionary<string, double[]>(); // key "HRB400_20|20" -> [bars, lenM, kg]
            foreach (Rebar rb in realRebars)
            {
                int q; double lm, kg, dm;
                ComputeRebarSteelStats(doc, rb, out q, out lm, out kg, out dm);
                realRebarTotalBars += q;
                realRebarTotalLenM += lm;
                realRebarTotalKg += kg;
                RebarBarType bt = doc.GetElement(rb.GetTypeId()) as RebarBarType;
                string btName = bt != null ? bt.Name : string.Format("D{0:F0}", dm);
                string rk = string.Format("{0}|{1:F0}", btName, dm);
                double[] agg;
                if (!rebarByDia.TryGetValue(rk, out agg))
                {
                    agg = new double[] { 0, 0, 0 };
                    rebarByDia[rk] = agg;
                }
                agg[0] += q;
                agg[1] += lm;
                agg[2] += kg;
            }

            // 7. Door & Window Type Mark Counts
            var openingCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var opFilter = new ElementMulticategoryFilter(new BuiltInCategory[] { BuiltInCategory.OST_Doors, BuiltInCategory.OST_Windows });
            foreach (FamilyInstance fi in new FilteredElementCollector(doc).WherePasses(opFilter).WhereElementIsNotElementType().Cast<FamilyInstance>())
            {
                string kind = (fi.Category != null && fi.Category.Id.IntegerValue == (int)BuiltInCategory.OST_Doors) ? "门" : "窗";
                string tm = "";
                if (fi.Symbol != null)
                {
                    Parameter ptm = fi.Symbol.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK);
                    if (ptm != null) tm = ptm.AsString() ?? "";
                }
                string label = string.Format("{0}|{1}|{2}", kind, string.IsNullOrEmpty(tm) ? "(未编号)" : tm,
                    fi.Symbol != null ? (fi.Symbol.FamilyName + " - " + fi.Symbol.Name) : fi.Name);
                int cur;
                openingCounts.TryGetValue(label, out cur);
                openingCounts[label] = cur + 1;
            }

            // Order rows cleanly by Level elevation then category
            var ordered = buckets.Values
                .OrderBy(b => b.LevelElevMm)
                .ThenBy(b => b.CategoryLabel)
                .ToList();

            double totalConcVolM3 = 0.0, totalMasonryVolM3 = 0.0, totalFormworkM2 = 0.0, totalRebarKg = 0.0;
            int totalStructCount = 0;

            var rowsJson = new List<object>();
            var csv = new StringBuilder();
            csv.AppendLine("楼层,标高(mm),构件类别,材质分类,构件数量,体积(m3),模板接触面积(m2),估算含钢量(kg/m3),估算钢筋重(kg),估算钢筋重(t)");

            foreach (BomBucket b in ordered)
            {
                if (b.MaterialClass == "现浇混凝土") totalConcVolM3 += b.VolumeM3;
                else if (b.MaterialClass.StartsWith("砌体")) totalMasonryVolM3 += b.VolumeM3;
                totalFormworkM2 += b.FormworkM2;
                totalRebarKg += b.RebarKg;
                totalStructCount += b.Count;

                csv.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "{0},{1:F0},{2},{3},{4},{5:F2},{6:F2},{7:F0},{8:F1},{9:F3}",
                    CsvEscape(b.LevelName), b.LevelElevMm, CsvEscape(b.CategoryLabel), CsvEscape(b.MaterialClass),
                    b.Count, b.VolumeM3, b.FormworkM2, b.RatioKgPerM3, b.RebarKg, b.RebarKg / 1000.0));

                rowsJson.Add(new Dictionary<string, object>
                {
                    { "level", b.LevelName },
                    { "elevation_mm", Math.Round(b.LevelElevMm, 1) },
                    { "category", b.CategoryLabel },
                    { "material_class", b.MaterialClass },
                    { "count", b.Count },
                    { "volume_m3", Math.Round(b.VolumeM3, 2) },
                    { "formwork_area_m2", Math.Round(b.FormworkM2, 2) },
                    { "rebar_ratio_kg_m3", b.RatioKgPerM3 },
                    { "estimated_rebar_kg", Math.Round(b.RebarKg, 1) }
                });
            }

            csv.AppendLine(string.Format(CultureInfo.InvariantCulture,
                "全楼总计(现浇混凝土),-,现浇混凝土汇总,现浇混凝土,{0},{1:F2},{2:F2},-,{3:F1},{4:F3}",
                totalStructCount, totalConcVolM3, totalFormworkM2, totalRebarKg, totalRebarKg / 1000.0));
            if (totalMasonryVolM3 > 0.01)
            {
                csv.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "全楼总计(砌体填充墙),-,砌体体积汇总,砌体墙,-,{0:F2},0.00,0,0.0,0.000",
                    totalMasonryVolM3));
            }

            if (rebarByDia.Count > 0)
            {
                csv.AppendLine();
                csv.AppendLine("附表1：三维实配钢筋精确统计(v5.0),钢筋型号,直径(mm),总根数,总长度(m),实配钢重(kg),实配钢重(t)");
                foreach (var kv in rebarByDia.OrderBy(k => k.Key))
                {
                    string[] parts = kv.Key.Split('|');
                    double[] agg = kv.Value;
                    csv.AppendLine(string.Format(CultureInfo.InvariantCulture,
                        "实配钢筋,{0},{1},{2:F0},{3:F2},{4:F2},{5:F4}",
                        CsvEscape(parts[0]), CsvEscape(parts[1]), agg[0], agg[1], agg[2], agg[2] / 1000.0));
                }
                csv.AppendLine(string.Format(CultureInfo.InvariantCulture,
                    "实配钢筋总计,-,-,{0},{1:F2},{2:F2},{3:F4}",
                    realRebarTotalBars, realRebarTotalLenM, realRebarTotalKg, realRebarTotalKg / 1000.0));
            }

            if (openingCounts.Count > 0)
            {
                csv.AppendLine();
                csv.AppendLine("附表2：门窗编号统计,类型标记,族与类型,数量(樘)");
                foreach (var kv in openingCounts.OrderBy(k => k.Key))
                {
                    string[] parts = kv.Key.Split('|');
                    csv.AppendLine(string.Format(CultureInfo.InvariantCulture,
                        "{0},{1},{2},{3}",
                        CsvEscape(parts[0]), CsvEscape(parts[1]), CsvEscape(parts[2]), kv.Value));
                }
            }

            string outDir = Path.GetDirectoryName(outPath);
            if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);
            // UTF-8 with BOM (true) guarantees zero garbled Chinese in Windows Excel / WPS!
            File.WriteAllText(outPath, csv.ToString(), new UTF8Encoding(true));

            var rebarDiaSummary = rebarByDia.OrderBy(k => k.Key).Select(kv =>
            {
                string[] parts = kv.Key.Split('|');
                return new Dictionary<string, object>
                {
                    { "bar_type", parts[0] },
                    { "diameter_mm", double.Parse(parts[1], CultureInfo.InvariantCulture) },
                    { "bar_count", (int)Math.Round(kv.Value[0]) },
                    { "total_length_m", Math.Round(kv.Value[1], 2) },
                    { "weight_kg", Math.Round(kv.Value[2], 2) }
                };
            }).ToList();

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "csv_path", outPath },
                { "encoding", "UTF-8-BOM (Excel ready)" },
                { "row_count", rowsJson.Count },
                { "totals", new Dictionary<string, object>
                    {
                        { "cast_in_place_concrete_m3", Math.Round(totalConcVolM3, 2) },
                        { "masonry_wall_m3", Math.Round(totalMasonryVolM3, 2) },
                        { "formwork_contact_area_m2", Math.Round(totalFormworkM2, 2) },
                        { "estimated_rebar_kg", Math.Round(totalRebarKg, 1) },
                        { "estimated_rebar_tons", Math.Round(totalRebarKg / 1000.0, 3) },
                        { "modeled_3d_rebar_sets", realRebarCount },
                        { "modeled_3d_rebar_bars", realRebarTotalBars },
                        { "modeled_3d_rebar_length_m", Math.Round(realRebarTotalLenM, 2) },
                        { "modeled_3d_rebar_kg", Math.Round(realRebarTotalKg, 2) },
                        { "modeled_3d_rebar_tons", Math.Round(realRebarTotalKg / 1000.0, 4) }
                    }
                },
                { "modeled_rebar_by_diameter", rebarDiaSummary },
                { "rows", rowsJson }
            };
        }
    }
}

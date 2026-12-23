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
    // v3.0 Native Modeling Building Blocks, Batch Rollback/Checkpoint,
    // and Native Promoted QA/Site/Annotation Endpoints (C# 5 / Revit 2018 API)
    // =========================================================================
    public partial class BridgeEventHandler
    {
        private static readonly object _batchLock = new object();
        private static int _batchSeq = 0;

        private static string MakeBatchId(Dictionary<string, object> payload, string prefix)
        {
            string userBatch = GetString(payload, "batch_id", null);
            if (!string.IsNullOrEmpty(userBatch)) return userBatch.Trim();
            int seq;
            lock (_batchLock) { _batchSeq++; seq = _batchSeq; }
            return string.Format("{0}_{1}_{2:D3}", prefix, DateTime.Now.ToString("HHmmss"), seq);
        }

        private static void TagBatch(Document doc, IEnumerable<ElementId> ids, string batchId)
        {
            if (string.IsNullOrEmpty(batchId) || ids == null) return;
            string marker = "MCP:" + batchId;
            foreach (ElementId id in ids)
            {
                if (id == null || id == ElementId.InvalidElementId) continue;
                Element el = doc.GetElement(id);
                if (el == null) continue;
                Parameter p = el.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS);
                if (p != null && !p.IsReadOnly)
                {
                    try { p.Set(marker); } catch { }
                }
            }
        }

        private static double Hypot2D(double dx, double dy) { return Math.Sqrt(dx * dx + dy * dy); }

        private static List<Dictionary<string, object>> GetDictList(Dictionary<string, object> payload, string key)
        {
            var list = new List<Dictionary<string, object>>();
            if (payload == null || !payload.ContainsKey(key) || payload[key] == null) return list;
            var en = payload[key] as IEnumerable;
            if (en == null) return list;
            foreach (object item in en)
            {
                var d = item as Dictionary<string, object>;
                if (d != null) list.Add(d);
            }
            return list;
        }

        private static List<double[]> GetPoints2D(Dictionary<string, object> payload, string key)
        {
            var pts = new List<double[]>();
            if (payload == null || !payload.ContainsKey(key) || payload[key] == null) return pts;
            var en = payload[key] as IEnumerable;
            if (en == null) return pts;
            foreach (object item in en)
            {
                var arr = item as IEnumerable;
                if (arr == null) continue;
                var vals = new List<double>();
                foreach (object v in arr)
                {
                    double dv;
                    if (v != null && double.TryParse(v.ToString(), out dv)) vals.Add(dv);
                }
                if (vals.Count >= 2) pts.Add(new double[] { vals[0], vals[1] });
            }
            return pts;
        }

        private static double[] GetDoubleArray(Dictionary<string, object> payload, string key)
        {
            if (payload == null || !payload.ContainsKey(key) || payload[key] == null) return new double[0];
            var en = payload[key] as IEnumerable;
            if (en == null) return new double[0];
            var vals = new List<double>();
            foreach (object v in en)
            {
                double dv;
                if (v != null && double.TryParse(v.ToString(), out dv)) vals.Add(dv);
            }
            return vals.ToArray();
        }

        private static Material GetOrCreateMaterial(Document doc, string name, byte r, byte g, byte b)
        {
            Material m = new FilteredElementCollector(doc).OfClass(typeof(Material)).Cast<Material>()
                .FirstOrDefault(x => x.Name == name);
            if (m == null) m = doc.GetElement(Material.Create(doc, name)) as Material;
            if (m != null)
            {
                m.Color = new Color(r, g, b);
                m.UseRenderAppearanceForShading = false;
            }
            return m;
        }

        // =====================================================================
        // A. BATCH ROLLBACK & CHECKPOINT (Item 2)
        // =====================================================================
        private Dictionary<string, object> HandleListBatches(Document doc)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };
            var map = new Dictionary<string, List<Element>>();
            foreach (Element el in new FilteredElementCollector(doc).WhereElementIsNotElementType())
            {
                Parameter p = el.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS);
                if (p == null) continue;
                string val = p.AsString();
                if (string.IsNullOrEmpty(val) || !val.StartsWith("MCP:")) continue;
                string bid = val.Substring(4).Trim();
                if (string.IsNullOrEmpty(bid)) continue;
                List<Element> bucket;
                if (!map.TryGetValue(bid, out bucket))
                {
                    bucket = new List<Element>();
                    map[bid] = bucket;
                }
                bucket.Add(el);
            }
            var batches = new List<object>();
            foreach (var kv in map.OrderBy(k => k.Key))
            {
                var catCounts = kv.Value.Where(e => e.Category != null)
                    .GroupBy(e => e.Category.Name)
                    .ToDictionary(g => g.Key, g => g.Count());
                batches.Add(new Dictionary<string, object>
                {
                    { "batch_id", kv.Key },
                    { "element_count", kv.Value.Count },
                    { "categories", catCounts }
                });
            }
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "batch_count", batches.Count },
                { "batches", batches }
            };
        }

        private Dictionary<string, object> HandleRollbackBatch(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };
            string target = GetString(payload, "batch_id", "latest");
            var byBatch = new Dictionary<string, List<ElementId>>();
            foreach (Element el in new FilteredElementCollector(doc).WhereElementIsNotElementType())
            {
                Parameter p = el.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS);
                if (p == null) continue;
                string val = p.AsString();
                if (string.IsNullOrEmpty(val) || !val.StartsWith("MCP:")) continue;
                string bid = val.Substring(4).Trim();
                List<ElementId> ids;
                if (!byBatch.TryGetValue(bid, out ids)) { ids = new List<ElementId>(); byBatch[bid] = ids; }
                ids.Add(el.Id);
            }
            if (byBatch.Count == 0)
                return new Dictionary<string, object> { { "ok", false }, { "error", "No MCP-tagged batches exist in this document." } };

            if (string.Equals(target, "latest", StringComparison.OrdinalIgnoreCase))
            {
                target = byBatch.Keys.OrderBy(k => k).Last();
            }
            List<ElementId> toDelete;
            if (!byBatch.TryGetValue(target, out toDelete) || toDelete.Count == 0)
                return new Dictionary<string, object> { { "ok", false }, { "error", "Batch not found: " + target } };

            BridgeFailurePreprocessor pre;
            int deleted = 0;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Rollback MCP Batch " + target, out pre))
            {
                foreach (ElementId id in toDelete)
                {
                    if (doc.GetElement(id) != null)
                    {
                        try { doc.Delete(id); deleted++; } catch { }
                    }
                }
                doc.Regenerate();
                tx.Commit();
            }
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "rolled_back_batch", target },
                { "deleted_count", deleted },
                { "warnings", pre.Warnings }
            };
        }

        private Dictionary<string, object> HandleCheckpoint(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };
            if (string.IsNullOrEmpty(doc.PathName) || !File.Exists(doc.PathName))
                return new Dictionary<string, object> { { "ok", false }, { "error", "Document has not been saved to disk yet. Call revit_save(path=...) first." } };

            string label = SanitizeFileName(GetString(payload, "label", "checkpoint"));
            doc.Save();
            string baseDir = Path.GetDirectoryName(doc.PathName);
            string cpDir = Path.Combine(baseDir, "checkpoints");
            Directory.CreateDirectory(cpDir);
            string cpName = string.Format("{0}_{1}_{2}.rvt",
                SanitizeFileName(doc.Title), label, DateTime.Now.ToString("yyyyMMdd_HHmmss"));
            string cpPath = Path.Combine(cpDir, cpName);
            File.Copy(doc.PathName, cpPath, true);
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "checkpoint_path", cpPath },
                { "source_path", doc.PathName }
            };
        }

        // =====================================================================
        // B. PURE-JSON MODELING BUILDING BLOCKS (Item 1 — zero C# needed!)
        // =====================================================================
        private Dictionary<string, object> HandleCreateLevelsGrids(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };
            string batchId = MakeBatchId(payload, "lvgrid");
            var createdIds = new List<ElementId>();
            var lvOut = new List<object>();
            var gridOut = new List<object>();

            var reqLevels = GetDictList(payload, "levels");
            var reqXGrids = GetDictList(payload, "x_grids");
            var reqYGrids = GetDictList(payload, "y_grids");
            double extMm = GetDouble(payload, "grid_extension_mm", 3000.0);

            BridgeFailurePreprocessor pre;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Create Levels and Grids", out pre))
            {
                ViewFamilyType fpVft = new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType))
                    .Cast<ViewFamilyType>().FirstOrDefault(v => v.ViewFamily == ViewFamily.FloorPlan);

                foreach (var item in reqLevels)
                {
                    string name = GetString(item, "name", null);
                    double elevMm = GetDouble(item, "elevation_mm", 0.0);
                    bool createPlan = GetBool(item, "create_plan", true);
                    if (string.IsNullOrEmpty(name)) continue;

                    Level lv = RevitHelpers.GetLevel(doc, name);
                    bool isNew = false;
                    if (lv == null)
                    {
                        lv = Level.Create(doc, RevitHelpers.MM(elevMm));
                        lv.Name = name;
                        createdIds.Add(lv.Id);
                        isNew = true;
                    }
                    else
                    {
                        lv.Elevation = RevitHelpers.MM(elevMm);
                    }
                    if (createPlan && fpVft != null)
                    {
                        bool hasPlan = new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
                            .Any(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan && v.GenLevel != null && v.GenLevel.Id == lv.Id);
                        if (!hasPlan)
                        {
                            try
                            {
                                ViewPlan vp = ViewPlan.Create(doc, fpVft.Id, lv.Id);
                                vp.Name = name;
                            }
                            catch { }
                        }
                    }
                    lvOut.Add(new Dictionary<string, object> { { "id", lv.Id.IntegerValue }, { "name", lv.Name }, { "elevation_mm", elevMm }, { "created", isNew } });
                }

                double minX = reqXGrids.Count > 0 ? reqXGrids.Min(g => GetDouble(g, "x_mm", 0)) : 0;
                double maxX = reqXGrids.Count > 0 ? reqXGrids.Max(g => GetDouble(g, "x_mm", 0)) : 10000;
                double minY = reqYGrids.Count > 0 ? reqYGrids.Min(g => GetDouble(g, "y_mm", 0)) : 0;
                double maxY = reqYGrids.Count > 0 ? reqYGrids.Max(g => GetDouble(g, "y_mm", 0)) : 10000;

                var existingGrids = new FilteredElementCollector(doc).OfClass(typeof(Grid)).Cast<Grid>()
                    .ToDictionary(g => g.Name, g => g, StringComparer.OrdinalIgnoreCase);

                foreach (var gx in reqXGrids)
                {
                    string gname = GetString(gx, "name", null);
                    double xMm = GetDouble(gx, "x_mm", 0);
                    if (string.IsNullOrEmpty(gname) || existingGrids.ContainsKey(gname)) continue;
                    Grid g = Grid.Create(doc, Line.CreateBound(RevitHelpers.PT(xMm, minY - extMm, 0), RevitHelpers.PT(xMm, maxY + extMm, 0)));
                    g.Name = gname;
                    createdIds.Add(g.Id);
                    gridOut.Add(new Dictionary<string, object> { { "id", g.Id.IntegerValue }, { "name", g.Name }, { "axis", "X" }, { "pos_mm", xMm } });
                }
                foreach (var gy in reqYGrids)
                {
                    string gname = GetString(gy, "name", null);
                    double yMm = GetDouble(gy, "y_mm", 0);
                    if (string.IsNullOrEmpty(gname) || existingGrids.ContainsKey(gname)) continue;
                    Grid g = Grid.Create(doc, Line.CreateBound(RevitHelpers.PT(minX - extMm, yMm, 0), RevitHelpers.PT(maxX + extMm, yMm, 0)));
                    g.Name = gname;
                    createdIds.Add(g.Id);
                    gridOut.Add(new Dictionary<string, object> { { "id", g.Id.IntegerValue }, { "name", g.Name }, { "axis", "Y" }, { "pos_mm", yMm } });
                }

                TagBatch(doc, createdIds, batchId);
                doc.Regenerate();
                tx.Commit();
            }

            return new Dictionary<string, object>
            {
                { "ok", pre.Errors.Count == 0 },
                { "batch_id", batchId },
                { "levels", lvOut },
                { "grids_created", gridOut },
                { "warnings", pre.Warnings },
                { "failure_errors", pre.Errors }
            };
        }

        private Dictionary<string, object> HandleCreateWalls(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };
            var specs = GetDictList(payload, "walls");
            if (specs.Count == 0) return new Dictionary<string, object> { { "ok", false }, { "error", "walls array is empty." } };

            string batchId = MakeBatchId(payload, "walls");
            string defBaseLv = GetString(payload, "base_level", "F1");
            string defTopLv = GetString(payload, "top_level", null);
            string defWallType = GetString(payload, "wall_type", null);
            double defHeightMm = GetDouble(payload, "height_mm", 3600.0);
            string defLocLine = GetString(payload, "location_line", "WallCenterline");

            var allWallTypes = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>()
                .Where(wt => wt.Kind == WallKind.Basic).ToList();
            WallType fallbackWt = allWallTypes.FirstOrDefault();
            if (fallbackWt == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No Basic WallType found." } };

            var createdIds = new List<ElementId>();
            var createdInfo = new List<object>();

            BridgeFailurePreprocessor pre;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Create Walls Batch", out pre))
            {
                foreach (var w in specs)
                {
                    double[] p0 = GetDoubleArray(w, "p0");
                    double[] p1 = GetDoubleArray(w, "p1");
                    double[] mid = GetDoubleArray(w, "mid");
                    if (p0.Length < 2 || p1.Length < 2) continue;

                    string baseLvName = GetString(w, "base_level", defBaseLv);
                    string topLvName = GetString(w, "top_level", defTopLv);
                    string wtName = GetString(w, "wall_type", defWallType);
                    double hMm = GetDouble(w, "height_mm", defHeightMm);
                    double baseOffMm = GetDouble(w, "base_offset_mm", 0.0);
                    bool flip = GetBool(w, "flip", false);
                    bool structural = GetBool(w, "structural", false);
                    string locLine = GetString(w, "location_line", defLocLine);

                    Level lvBase = RevitHelpers.GetLevel(doc, baseLvName);
                    if (lvBase == null) throw new Exception("Base level not found: " + baseLvName);
                    Level lvTop = !string.IsNullOrEmpty(topLvName) ? RevitHelpers.GetLevel(doc, topLvName) : null;
                    if (lvTop != null) hMm = Math.Max(100.0, (lvTop.Elevation - lvBase.Elevation) * 304.8 - baseOffMm);

                    WallType wt = !string.IsNullOrEmpty(wtName)
                        ? (allWallTypes.FirstOrDefault(x => x.Name == wtName) ?? allWallTypes.FirstOrDefault(x => x.Name.IndexOf(wtName, StringComparison.OrdinalIgnoreCase) >= 0) ?? fallbackWt)
                        : fallbackWt;

                    Curve curve;
                    XYZ pt0 = RevitHelpers.PT(p0[0], p0[1], 0);
                    XYZ pt1 = RevitHelpers.PT(p1[0], p1[1], 0);
                    if (pt0.DistanceTo(pt1) < RevitHelpers.MM(10.0)) continue;
                    if (mid.Length >= 2)
                        curve = Arc.Create(pt0, pt1, RevitHelpers.PT(mid[0], mid[1], 0));
                    else
                        curve = Line.CreateBound(pt0, pt1);

                    Wall wall = Wall.Create(doc, curve, wt.Id, lvBase.Id, RevitHelpers.MM(hMm), RevitHelpers.MM(baseOffMm), flip, structural);
                    if (lvTop != null)
                    {
                        Parameter topP = wall.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE);
                        if (topP != null && !topP.IsReadOnly) topP.Set(lvTop.Id);
                    }
                    Parameter locP = wall.get_Parameter(BuiltInParameter.WALL_KEY_REF_PARAM);
                    if (locP != null && !locP.IsReadOnly)
                    {
                        WallLocationLine wll = WallLocationLine.WallCenterline;
                        if (string.Equals(locLine, "CoreCenterline", StringComparison.OrdinalIgnoreCase)) wll = WallLocationLine.CoreCenterline;
                        else if (string.Equals(locLine, "FinishFaceExterior", StringComparison.OrdinalIgnoreCase)) wll = WallLocationLine.FinishFaceExterior;
                        else if (string.Equals(locLine, "FinishFaceInterior", StringComparison.OrdinalIgnoreCase)) wll = WallLocationLine.FinishFaceInterior;
                        locP.Set((int)wll);
                    }
                    createdIds.Add(wall.Id);
                    createdInfo.Add(new Dictionary<string, object> { { "id", wall.Id.IntegerValue }, { "wall_type", wt.Name }, { "base_level", lvBase.Name } });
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
                { "created_ids", createdIds.Select(x => x.IntegerValue).ToList() },
                { "walls", createdInfo },
                { "warnings", pre.Warnings },
                { "failure_errors", pre.Errors }
            };
        }

        private Dictionary<string, object> HandleCreateFloor(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };
            var pts = GetPoints2D(payload, "points_mm");
            if (pts.Count < 3) return new Dictionary<string, object> { { "ok", false }, { "error", "points_mm requires at least 3 [x,y] vertices." } };

            string batchId = MakeBatchId(payload, "floor");
            string lvName = GetString(payload, "level", "F1");
            string ftName = GetString(payload, "floor_type", null);
            double offsetMm = GetDouble(payload, "offset_mm", 0.0);
            bool structural = GetBool(payload, "structural", false);

            Level lv = RevitHelpers.GetLevel(doc, lvName);
            if (lv == null) return new Dictionary<string, object> { { "ok", false }, { "error", "Level not found: " + lvName } };

            var allFt = new FilteredElementCollector(doc).OfClass(typeof(FloorType)).Cast<FloorType>()
                .Where(f => !f.IsFoundationSlab && f.GetCompoundStructure() != null).ToList();
            FloorType ft = !string.IsNullOrEmpty(ftName)
                ? (allFt.FirstOrDefault(x => x.Name == ftName) ?? allFt.FirstOrDefault(x => x.Name.IndexOf(ftName, StringComparison.OrdinalIgnoreCase) >= 0) ?? allFt.First())
                : allFt.First();

            BridgeFailurePreprocessor pre;
            ElementId newId = ElementId.InvalidElementId;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Create Floor", out pre))
            {
                CurveArray ca = new CurveArray();
                for (int i = 0; i < pts.Count; i++)
                {
                    double[] a = pts[i], b = pts[(i + 1) % pts.Count];
                    if (Hypot2D(b[0] - a[0], b[1] - a[1]) < 5.0) continue;
                    ca.Append(Line.CreateBound(RevitHelpers.PT(a[0], a[1], 0), RevitHelpers.PT(b[0], b[1], 0)));
                }
                Floor fl = doc.Create.NewFloor(ca, ft, lv, structural);
                Parameter op = fl.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM);
                if (op != null && !op.IsReadOnly) op.Set(RevitHelpers.MM(offsetMm));
                newId = fl.Id;
                TagBatch(doc, new[] { newId }, batchId);
                doc.Regenerate();
                tx.Commit();
            }

            return new Dictionary<string, object>
            {
                { "ok", pre.Errors.Count == 0 },
                { "batch_id", batchId },
                { "floor_id", newId.IntegerValue },
                { "floor_type", ft.Name },
                { "level", lv.Name },
                { "warnings", pre.Warnings },
                { "failure_errors", pre.Errors }
            };
        }

        private Dictionary<string, object> HandleCreateRoof(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };
            var pts = GetPoints2D(payload, "points_mm");
            if (pts.Count < 3) return new Dictionary<string, object> { { "ok", false }, { "error", "points_mm requires at least 3 [x,y] vertices." } };

            string batchId = MakeBatchId(payload, "roof");
            string lvName = GetString(payload, "level", "F3");
            string rtName = GetString(payload, "roof_type", null);
            double offsetMm = GetDouble(payload, "offset_mm", 0.0);
            double defSlope = GetDouble(payload, "default_slope", 0.40);
            double[] edgeSlopes = GetDoubleArray(payload, "edge_slopes");

            Level lv = RevitHelpers.GetLevel(doc, lvName);
            if (lv == null) return new Dictionary<string, object> { { "ok", false }, { "error", "Level not found: " + lvName } };

            var allRt = new FilteredElementCollector(doc).OfClass(typeof(RoofType)).Cast<RoofType>().ToList();
            RoofType rt = !string.IsNullOrEmpty(rtName)
                ? (allRt.FirstOrDefault(x => x.Name == rtName) ?? allRt.FirstOrDefault(x => x.Name.IndexOf(rtName, StringComparison.OrdinalIgnoreCase) >= 0) ?? allRt.First())
                : (allRt.FirstOrDefault(x => x.FamilyName.Contains("基本") || x.FamilyName.Contains("Basic")) ?? allRt.First());

            BridgeFailurePreprocessor pre;
            ElementId newId = ElementId.InvalidElementId;
            double minZ = 0, maxZ = 0;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Create FootPrintRoof", out pre))
            {
                CurveArray ca = new CurveArray();
                for (int i = 0; i < pts.Count; i++)
                {
                    double[] a = pts[i], b = pts[(i + 1) % pts.Count];
                    if (Hypot2D(b[0] - a[0], b[1] - a[1]) < 5.0) continue;
                    ca.Append(Line.CreateBound(RevitHelpers.PT(a[0], a[1], 0), RevitHelpers.PT(b[0], b[1], 0)));
                }
                ModelCurveArray mca = new ModelCurveArray();
                FootPrintRoof roof = doc.Create.NewFootPrintRoof(ca, lv, rt, out mca);
                Parameter offP = roof.get_Parameter(BuiltInParameter.ROOF_LEVEL_OFFSET_PARAM);
                if (offP != null && !offP.IsReadOnly) offP.Set(RevitHelpers.MM(offsetMm));

                int idx = 0;
                foreach (ModelCurve mc in mca)
                {
                    double sl = (edgeSlopes.Length > idx) ? edgeSlopes[idx] : defSlope;
                    if (sl > 0.001)
                    {
                        roof.set_DefinesSlope(mc, true);
                        roof.set_SlopeAngle(mc, sl);
                    }
                    else
                    {
                        roof.set_DefinesSlope(mc, false);
                    }
                    idx++;
                }
                newId = roof.Id;
                TagBatch(doc, new[] { newId }, batchId);
                doc.Regenerate();
                BoundingBoxXYZ bb = roof.get_BoundingBox(null);
                if (bb != null) { minZ = RevitHelpers.ToMM(bb.Min.Z); maxZ = RevitHelpers.ToMM(bb.Max.Z); }
                tx.Commit();
            }

            return new Dictionary<string, object>
            {
                { "ok", pre.Errors.Count == 0 },
                { "batch_id", batchId },
                { "roof_id", newId.IntegerValue },
                { "roof_type", rt.Name },
                { "z_range_mm", new double[] { minZ, maxZ } },
                { "warnings", pre.Warnings },
                { "failure_errors", pre.Errors }
            };
        }

        private Dictionary<string, object> HandlePlaceOpenings(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };
            var items = GetDictList(payload, "openings");
            if (items.Count == 0) return new Dictionary<string, object> { { "ok", false }, { "error", "openings array is empty." } };

            string batchId = MakeBatchId(payload, "openings");
            string defLvName = GetString(payload, "level", "F1");
            var allSyms = new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>().ToList();
            var allWalls = new FilteredElementCollector(doc).OfClass(typeof(Wall)).Cast<Wall>().ToList();

            var createdIds = new List<ElementId>();
            var placed = new List<object>();

            BridgeFailurePreprocessor pre;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Place Openings Batch", out pre))
            {
                foreach (var it in items)
                {
                    int symIdInt = GetInt(it, "symbol_id", -1);
                    string symName = GetString(it, "symbol_name", null);
                    string famName = GetString(it, "family_name", null);
                    FamilySymbol sym = symIdInt > 0
                        ? doc.GetElement(new ElementId(symIdInt)) as FamilySymbol
                        : allSyms.FirstOrDefault(s =>
                            (string.IsNullOrEmpty(famName) || s.FamilyName.IndexOf(famName, StringComparison.OrdinalIgnoreCase) >= 0) &&
                            (string.IsNullOrEmpty(symName) || s.Name.IndexOf(symName, StringComparison.OrdinalIgnoreCase) >= 0));
                    if (sym == null) throw new Exception("Opening symbol not found: " + (famName ?? "") + "/" + (symName ?? symIdInt.ToString()));
                    if (!sym.IsActive) sym.Activate();

                    string lvName = GetString(it, "level", defLvName);
                    Level lv = RevitHelpers.GetLevel(doc, lvName);
                    if (lv == null) throw new Exception("Level not found: " + lvName);

                    int wallIdInt = GetInt(it, "wall_id", -1);
                    double xMm = GetDouble(it, "x_mm", 0.0);
                    double yMm = GetDouble(it, "y_mm", 0.0);
                    double? alongMm = GetNullableDouble(it, "offset_along_wall_mm");
                    double? sillMm = GetNullableDouble(it, "sill_height_mm");
                    bool flipFacing = GetBool(it, "flip_facing", false);
                    bool flipHand = GetBool(it, "flip_hand", false);

                    Wall hostWall = wallIdInt > 0 ? doc.GetElement(new ElementId(wallIdInt)) as Wall : null;
                    XYZ placePt = RevitHelpers.PT(xMm, yMm, 0);

                    if (hostWall != null && alongMm.HasValue)
                    {
                        LocationCurve lc = hostWall.Location as LocationCurve;
                        if (lc != null)
                        {
                            double len = lc.Curve.Length;
                            double norm = Math.Max(0.01, Math.Min(0.99, RevitHelpers.MM(alongMm.Value) / Math.Max(0.01, len)));
                            placePt = lc.Curve.Evaluate(norm, true);
                        }
                    }
                    else if (hostWall == null)
                    {
                        // Auto-match nearest wall on this level
                        double bestDist = 1e9;
                        foreach (Wall w in allWalls)
                        {
                            if (w.LevelId != lv.Id) continue;
                            LocationCurve lc = w.Location as LocationCurve;
                            if (lc == null) continue;
                            IntersectionResult ir = lc.Curve.Project(new XYZ(placePt.X, placePt.Y, lc.Curve.GetEndPoint(0).Z));
                            if (ir != null && ir.Distance < bestDist)
                            {
                                bestDist = ir.Distance;
                                hostWall = w;
                                placePt = ir.XYZPoint;
                            }
                        }
                    }
                    if (hostWall == null) throw new Exception(string.Format("No host wall found near ({0},{1}) on {2}", xMm, yMm, lvName));

                    XYZ ptAtLv = new XYZ(placePt.X, placePt.Y, lv.Elevation);
                    FamilyInstance fi = doc.Create.NewFamilyInstance(ptAtLv, sym, hostWall, lv, StructuralType.NonStructural);
                    if (sillMm.HasValue)
                    {
                        Parameter sp = fi.get_Parameter(BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM);
                        if (sp != null && !sp.IsReadOnly) sp.Set(RevitHelpers.MM(sillMm.Value));
                    }
                    if (flipFacing) try { fi.flipFacing(); } catch { }
                    if (flipHand) try { fi.flipHand(); } catch { }

                    createdIds.Add(fi.Id);
                    placed.Add(new Dictionary<string, object>
                    {
                        { "id", fi.Id.IntegerValue },
                        { "symbol", sym.FamilyName + " :: " + sym.Name },
                        { "host_wall_id", hostWall.Id.IntegerValue }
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
                { "placed_count", createdIds.Count },
                { "openings", placed },
                { "warnings", pre.Warnings },
                { "failure_errors", pre.Errors }
            };
        }

        private Dictionary<string, object> HandleCreateStair(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };
            string batchId = MakeBatchId(payload, "stair");
            string mode = GetString(payload, "mode", "straight");
            string baseLvName = GetString(payload, "base_level", "F1");
            string topLvName = GetString(payload, "top_level", "F2");
            double widthMm = GetDouble(payload, "width_mm", 1200.0);
            int risers = GetInt(payload, "risers", 20);

            Level lvBase = RevitHelpers.GetLevel(doc, baseLvName);
            Level lvTop = RevitHelpers.GetLevel(doc, topLvName);
            if (lvBase == null || lvTop == null)
                return new Dictionary<string, object> { { "ok", false }, { "error", "Base or top level not found." } };

            ElementId stairId = ElementId.InvalidElementId;
            var preStair = new BridgeFailurePreprocessor();

            // StairsEditScope manages its own internal transaction!
            using (StairsEditScope ses = new StairsEditScope(doc, "Create Stair"))
            {
                stairId = ses.Start(lvBase.Id, lvTop.Id);
                using (Transaction tx = new Transaction(doc, "Add Stair Run"))
                {
                    tx.Start();
                    Stairs st = doc.GetElement(stairId) as Stairs;
                    if (st != null && risers > 1)
                    {
                        Parameter rp = st.get_Parameter(BuiltInParameter.STAIRS_DESIRED_NUMBER_OF_RISERS);
                        if (rp != null && !rp.IsReadOnly) rp.Set(risers);
                    }
                    if (string.Equals(mode, "spiral", StringComparison.OrdinalIgnoreCase))
                    {
                        double[] c = GetDoubleArray(payload, "center_mm");
                        double cx = c.Length >= 2 ? c[0] : 0;
                        double cy = c.Length >= 2 ? c[1] : 0;
                        double radMm = GetDouble(payload, "radius_mm", 1200.0);
                        double startDeg = GetDouble(payload, "start_deg", 0.0);
                        double sweepDeg = GetDouble(payload, "sweep_deg", 180.0);
                        bool cw = GetBool(payload, "clockwise", false);
                        StairsRun run = StairsRun.CreateSpiralRun(doc, stairId,
                            new XYZ(RevitHelpers.MM(cx), RevitHelpers.MM(cy), lvBase.Elevation),
                            RevitHelpers.MM(radMm),
                            startDeg * Math.PI / 180.0,
                            sweepDeg * Math.PI / 180.0,
                            cw, StairsRunJustification.Center);
                        run.ActualRunWidth = RevitHelpers.MM(widthMm);
                    }
                    else
                    {
                        double[] p0 = GetDoubleArray(payload, "p0");
                        double[] p1 = GetDoubleArray(payload, "p1");
                        if (p0.Length < 2 || p1.Length < 2) throw new Exception("Straight stair requires p0 and p1 [x,y] in mm.");
                        Line path = Line.CreateBound(
                            new XYZ(RevitHelpers.MM(p0[0]), RevitHelpers.MM(p0[1]), lvBase.Elevation),
                            new XYZ(RevitHelpers.MM(p1[0]), RevitHelpers.MM(p1[1]), lvBase.Elevation));
                        StairsRun run = StairsRun.CreateStraightRun(doc, stairId, path, StairsRunJustification.Center);
                        run.ActualRunWidth = RevitHelpers.MM(widthMm);
                    }
                    tx.Commit();
                }
                ses.Commit(preStair);
            }

            BridgeFailurePreprocessor preTag;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Tag Stair Batch", out preTag))
            {
                TagBatch(doc, new[] { stairId }, batchId);
                tx.Commit();
            }

            return new Dictionary<string, object>
            {
                { "ok", preStair.Errors.Count == 0 },
                { "batch_id", batchId },
                { "stair_id", stairId.IntegerValue },
                { "mode", mode },
                { "warnings", preStair.Warnings },
                { "failure_errors", preStair.Errors }
            };
        }

        // =====================================================================
        // C. NATIVE PROMOTED v2.1 / v2.2 ENDPOINTS (Item 3 — zero dynamic compile!)
        // =====================================================================
        private Dictionary<string, object> HandleAuditModel(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };
            string rampKw = GetString(payload, "ramp_keyword", "坡道");

            var floors = new FilteredElementCollector(doc).OfClass(typeof(Floor)).Cast<Floor>().ToList();
            var roofs = new FilteredElementCollector(doc).OfClass(typeof(RoofBase)).Cast<RoofBase>().ToList();
            var walls = new FilteredElementCollector(doc).OfClass(typeof(Wall)).Cast<Wall>().ToList();

            double bMinX = 1e9, bMaxX = -1e9, bMinY = 1e9, bMaxY = -1e9;
            foreach (var w in walls)
            {
                if (w.WallType.Name.Contains("挡土")) continue;
                BoundingBoxXYZ bb = w.get_BoundingBox(null);
                if (bb == null) continue;
                bMinX = Math.Min(bMinX, RevitHelpers.ToMM(bb.Min.X)); bMaxX = Math.Max(bMaxX, RevitHelpers.ToMM(bb.Max.X));
                bMinY = Math.Min(bMinY, RevitHelpers.ToMM(bb.Min.Y)); bMaxY = Math.Max(bMaxY, RevitHelpers.ToMM(bb.Max.Y));
            }

            var floorBbs = new List<Tuple<Floor, BoundingBoxXYZ>>();
            foreach (var f in floors) { var bb = f.get_BoundingBox(null); if (bb != null) floorBbs.Add(Tuple.Create(f, bb)); }
            var roofBbs = new List<BoundingBoxXYZ>();
            foreach (var r in roofs) { var bb = r.get_BoundingBox(null); if (bb != null) roofBbs.Add(bb); }

            var floatingFurn = new List<string>();
            var unroofedIndoor = new List<string>();
            var colSlabClash = new List<string>();
            var flatRamps = new List<string>();
            var badElevs = new List<string>();
            var winWallIssues = new List<string>();

            var furns = new FilteredElementCollector(doc)
                .WherePasses(new ElementMulticategoryFilter(new BuiltInCategory[] { BuiltInCategory.OST_Furniture, BuiltInCategory.OST_PlumbingFixtures }))
                .WhereElementIsNotElementType().Cast<FamilyInstance>().ToList();
            foreach (var fi in furns)
            {
                BoundingBoxXYZ bb = fi.get_BoundingBox(null);
                if (bb == null) continue;
                double cx = 0.5 * RevitHelpers.ToMM(bb.Min.X + bb.Max.X);
                double cy = 0.5 * RevitHelpers.ToMM(bb.Min.Y + bb.Max.Y);
                double zBot = RevitHelpers.ToMM(bb.Min.Z), zTop = RevitHelpers.ToMM(bb.Max.Z);

                bool hasSupport = false, hasCover = false;
                foreach (var fb in floorBbs)
                {
                    double fx0 = RevitHelpers.ToMM(fb.Item2.Min.X), fx1 = RevitHelpers.ToMM(fb.Item2.Max.X);
                    double fy0 = RevitHelpers.ToMM(fb.Item2.Min.Y), fy1 = RevitHelpers.ToMM(fb.Item2.Max.Y);
                    double fzTop = RevitHelpers.ToMM(fb.Item2.Max.Z), fzBot = RevitHelpers.ToMM(fb.Item2.Min.Z);
                    if (cx >= fx0 - 150 && cx <= fx1 + 150 && cy >= fy0 - 150 && cy <= fy1 + 150)
                    {
                        if (Math.Abs(fzTop - zBot) <= 350) hasSupport = true;
                        if (fzBot >= zTop + 400 && !fb.Item1.FloorType.Name.StartsWith("场地_")) hasCover = true;
                    }
                }
                foreach (var rb in roofBbs)
                {
                    if (cx >= RevitHelpers.ToMM(rb.Min.X) && cx <= RevitHelpers.ToMM(rb.Max.X) &&
                        cy >= RevitHelpers.ToMM(rb.Min.Y) && cy <= RevitHelpers.ToMM(rb.Max.Y) &&
                        RevitHelpers.ToMM(rb.Max.Z) >= zTop + 400) hasCover = true;
                }
                string fname = fi.Symbol.FamilyName;
                if (!hasSupport)
                    floatingFurn.Add(string.Format("Id={0} {1} at ({2:F0},{3:F0},Z={4:F0}) has NO supporting floor", fi.Id.IntegerValue, fname, cx, cy, zBot));
                bool isIndoorOnly = fname.Contains("床") || fname.Contains("浴缸") || fname.Contains("坐便") || fname.Contains("马桶") || fname.Contains("沙发") || fname.IndexOf("Bed", StringComparison.OrdinalIgnoreCase) >= 0 || fname.IndexOf("Tub", StringComparison.OrdinalIgnoreCase) >= 0;
                if (isIndoorOnly && !hasCover)
                    unroofedIndoor.Add(string.Format("Id={0} {1} at ({2:F0},{3:F0},Z={4:F0}) has NO roof/slab cover above", fi.Id.IntegerValue, fname, cx, cy, zBot));
            }

            var colElems = new FilteredElementCollector(doc)
                .WherePasses(new ElementMulticategoryFilter(new BuiltInCategory[] { BuiltInCategory.OST_Columns, BuiltInCategory.OST_StructuralColumns, BuiltInCategory.OST_GenericModel }))
                .WhereElementIsNotElementType().Cast<FamilyInstance>()
                .Where(f => f.Category.Id.IntegerValue != (int)BuiltInCategory.OST_GenericModel || f.Symbol.FamilyName.Contains("柱") || f.Symbol.FamilyName.IndexOf("Column", StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            foreach (var col in colElems)
            {
                BoundingBoxXYZ cbb = col.get_BoundingBox(null);
                if (cbb == null) continue;
                double cx = 0.5 * RevitHelpers.ToMM(cbb.Min.X + cbb.Max.X);
                double cy = 0.5 * RevitHelpers.ToMM(cbb.Min.Y + cbb.Max.Y);
                double cz0 = RevitHelpers.ToMM(cbb.Min.Z), cz1 = RevitHelpers.ToMM(cbb.Max.Z);
                foreach (var fb in floorBbs)
                {
                    string ftn = fb.Item1.FloorType.Name;
                    if (ftn.StartsWith("场地_") || ftn.Contains("线脚")) continue;
                    double fx0 = RevitHelpers.ToMM(fb.Item2.Min.X), fx1 = RevitHelpers.ToMM(fb.Item2.Max.X);
                    double fy0 = RevitHelpers.ToMM(fb.Item2.Min.Y), fy1 = RevitHelpers.ToMM(fb.Item2.Max.Y);
                    double fz0 = RevitHelpers.ToMM(fb.Item2.Min.Z), fz1 = RevitHelpers.ToMM(fb.Item2.Max.Z);
                    if (fz1 > 1000 && cx > fx0 + 150 && cx < fx1 - 150 && cy > fy0 + 150 && cy < fy1 - 150 && cz0 < fz0 - 100 && cz1 > fz1 + 200)
                    {
                        colSlabClash.Add(string.Format("Col Id={0} ({1}) Z=[{2:F0}..{3:F0}] pierces Floor Id={4} Z=[{5:F0}..{6:F0}]",
                            col.Id.IntegerValue, col.Symbol.FamilyName, cz0, cz1, fb.Item1.Id.IntegerValue, fz0, fz1));
                    }
                }
            }

            double rampMinTop = 1e9, rampMaxTop = -1e9;
            int rampCnt = 0;
            foreach (var fb in floorBbs)
            {
                string ftn = fb.Item1.FloorType.Name;
                if (ftn.IndexOf(rampKw, StringComparison.OrdinalIgnoreCase) >= 0 || ftn.IndexOf("Ramp", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    rampCnt++;
                    double zTop = RevitHelpers.ToMM(fb.Item2.Max.Z);
                    rampMinTop = Math.Min(rampMinTop, zTop);
                    rampMaxTop = Math.Max(rampMaxTop, zTop);
                }
            }
            if (rampCnt > 0 && (rampMaxTop - rampMinTop) < 50.0)
                flatRamps.Add(string.Format("Found {0} ramp segments matching '{1}' but Z drop is only {2:F0}mm", rampCnt, rampKw, rampMaxTop - rampMinTop));

            foreach (View v in new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>())
            {
                if (v.IsTemplate || v.ViewType != ViewType.Elevation) continue;
                ViewSection vs = v as ViewSection;
                if (vs == null) continue;
                double ox = RevitHelpers.ToMM(vs.Origin.X), oy = RevitHelpers.ToMM(vs.Origin.Y);
                bool insideX = (Math.Abs(vs.ViewDirection.X) > 0.5) && (ox > bMinX - 100 && ox < bMaxX + 100);
                bool insideY = (Math.Abs(vs.ViewDirection.Y) > 0.5) && (oy > bMinY - 100 && oy < bMaxY + 100);
                if (insideX || insideY)
                    badElevs.Add(string.Format("Elevation '{0}' (Id={1}) Origin=({2:F0},{3:F0}) lies INSIDE building bounds", vs.Name, vs.Id.IntegerValue, ox, oy));
                Parameter fc = vs.get_Parameter(BuiltInParameter.VIEWER_BOUND_FAR_CLIPPING);
                if (fc != null && fc.AsInteger() != 0)
                    badElevs.Add(string.Format("Elevation '{0}' (Id={1}) has Far Clipping enabled", vs.Name, vs.Id.IntegerValue));
            }

            var openings = new FilteredElementCollector(doc)
                .WherePasses(new ElementMulticategoryFilter(new BuiltInCategory[] { BuiltInCategory.OST_Windows, BuiltInCategory.OST_Doors }))
                .WhereElementIsNotElementType().Cast<FamilyInstance>().ToList();
            foreach (var op in openings)
            {
                Wall hw = op.Host as Wall;
                if (hw == null) continue;
                BoundingBoxXYZ obb = op.get_BoundingBox(null), wbb = hw.get_BoundingBox(null);
                if (obb != null && wbb != null && RevitHelpers.ToMM(obb.Max.Z) > RevitHelpers.ToMM(wbb.Max.Z) + 150)
                    winWallIssues.Add(string.Format("{0} Id={1} topZ={2:F0}mm exceeds host Wall Id={3} topZ={4:F0}mm",
                        op.Symbol.FamilyName, op.Id.IntegerValue, RevitHelpers.ToMM(obb.Max.Z), hw.Id.IntegerValue, RevitHelpers.ToMM(wbb.Max.Z)));
            }

            int totalIssues = floatingFurn.Count + unroofedIndoor.Count + colSlabClash.Count + flatRamps.Count + badElevs.Count + winWallIssues.Count;
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "passed", totalIssues == 0 },
                { "total_issues", totalIssues },
                { "ramp_summary", rampCnt > 0 ? string.Format("{0} segments, topZ={1:F0}mm..{2:F0}mm (drop={3:F0}mm)", rampCnt, rampMinTop, rampMaxTop, rampMaxTop - rampMinTop) : "none" },
                { "floating_furniture", floatingFurn },
                { "unroofed_indoor_fixtures", unroofedIndoor },
                { "column_slab_penetrations", colSlabClash },
                { "flat_ramps", flatRamps },
                { "elevation_issues", badElevs },
                { "window_wall_issues", winWallIssues }
            };
        }

        private Dictionary<string, object> HandleFixElevations(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };
            double margin = GetDouble(payload, "margin_mm", 3000.0);
            bool hidePlant = GetBool(payload, "hide_planting", true);

            double minX = 1e9, maxX = -1e9, minY = 1e9, maxY = -1e9;
            foreach (Element e in new FilteredElementCollector(doc)
                .WherePasses(new ElementMulticategoryFilter(new BuiltInCategory[] { BuiltInCategory.OST_Walls, BuiltInCategory.OST_Floors }))
                .WhereElementIsNotElementType())
            {
                BoundingBoxXYZ bb = e.get_BoundingBox(null);
                if (bb == null) continue;
                minX = Math.Min(minX, RevitHelpers.ToMM(bb.Min.X)); maxX = Math.Max(maxX, RevitHelpers.ToMM(bb.Max.X));
                minY = Math.Min(minY, RevitHelpers.ToMM(bb.Min.Y)); maxY = Math.Max(maxY, RevitHelpers.ToMM(bb.Max.Y));
            }
            if (minX > maxX) { minX = -5000; maxX = 15000; minY = -5000; maxY = 15000; }
            double midX = 0.5 * (minX + maxX), midY = 0.5 * (minY + maxY);

            var recreated = new List<string>();
            BridgeFailurePreprocessor pre;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Fix Exterior Elevations", out pre))
            {
                ViewFamilyType elevVft = new FilteredElementCollector(doc).OfClass(typeof(ViewFamilyType))
                    .Cast<ViewFamilyType>().FirstOrDefault(v => v.ViewFamily == ViewFamily.Elevation);
                ViewPlan refPlan = new FilteredElementCollector(doc).OfClass(typeof(ViewPlan))
                    .Cast<ViewPlan>().FirstOrDefault(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan);
                ElementId plantCat = new ElementId(BuiltInCategory.OST_Planting);

                var elevViews = new FilteredElementCollector(doc).OfClass(typeof(ViewSection)).Cast<ViewSection>()
                    .Where(v => !v.IsTemplate && v.ViewType == ViewType.Elevation).ToList();

                foreach (ViewSection cur in elevViews)
                {
                    XYZ vd = cur.ViewDirection;
                    double ox = RevitHelpers.ToMM(cur.Origin.X), oy = RevitHelpers.ToMM(cur.Origin.Y);
                    bool needRecreate = false;
                    double txMm = midX, tyMm = midY, wantAng = 0;

                    if (vd.Y > 0.7) { wantAng = Math.PI / 2.0; tyMm = maxY + margin; if (oy < maxY) needRecreate = true; }
                    else if (vd.Y < -0.7) { wantAng = -Math.PI / 2.0; tyMm = minY - margin; if (oy > minY) needRecreate = true; }
                    else if (vd.X > 0.7) { wantAng = 0.0; txMm = maxX + margin; if (ox < maxX) needRecreate = true; }
                    else if (vd.X < -0.7) { wantAng = Math.PI; txMm = minX - margin; if (ox > minX) needRecreate = true; }

                    ViewSection targetView = cur;
                    if (needRecreate && elevVft != null && refPlan != null)
                    {
                        string origName = cur.Name;
                        ElementId oldId = cur.Id;
                        cur.Name = origName + "_old_tmp";
                        ElevationMarker em = ElevationMarker.CreateElevationMarker(doc, elevVft.Id, RevitHelpers.PT(txMm, tyMm, 0), 100);
                        ViewSection nv = em.CreateElevation(doc, refPlan.Id, 0);
                        double curAng = Math.Atan2(nv.ViewDirection.Y, nv.ViewDirection.X);
                        double rot = wantAng - curAng;
                        if (Math.Abs(rot) > 0.01)
                            ElementTransformUtils.RotateElement(doc, em.Id, Line.CreateBound(RevitHelpers.PT(txMm, tyMm, 0), RevitHelpers.PT(txMm, tyMm, 3000)), rot);
                        nv.Name = origName;
                        targetView = nv;
                        try { doc.Delete(oldId); } catch { }
                        recreated.Add(origName);
                    }
                    targetView.DetailLevel = ViewDetailLevel.Fine;
                    targetView.DisplayStyle = DisplayStyle.ShadingWithEdges;
                    Parameter fc = targetView.get_Parameter(BuiltInParameter.VIEWER_BOUND_FAR_CLIPPING);
                    if (fc != null && !fc.IsReadOnly) fc.Set(0);
                    try { targetView.CropBoxActive = false; targetView.CropBoxVisible = false; } catch { }
                    if (hidePlant) try { targetView.SetCategoryHidden(plantCat, true); } catch { }
                }
                doc.Regenerate();
                tx.Commit();
            }

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "bounds_mm", new double[] { minX, minY, maxX, maxY } },
                { "recreated", recreated },
                { "warnings", pre.Warnings }
            };
        }

        private Dictionary<string, object> HandleCreateSlopedRamp(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };
            var quads = GetDictList(payload, "quads_mm");
            if (quads.Count == 0) return new Dictionary<string, object> { { "ok", false }, { "error", "quads_mm is empty." } };

            string batchId = MakeBatchId(payload, "ramp");
            string lvName = GetString(payload, "level", "GL");
            string ftName = GetString(payload, "floor_type", "场地_车库坡道_250mm");
            bool replace = GetBool(payload, "replace_existing_type", false);

            Level lv = RevitHelpers.GetLevel(doc, lvName);
            if (lv == null) return new Dictionary<string, object> { { "ok", false }, { "error", "Level not found: " + lvName } };

            var allFt = new FilteredElementCollector(doc).OfClass(typeof(FloorType)).Cast<FloorType>()
                .Where(f => !f.IsFoundationSlab && f.GetCompoundStructure() != null).ToList();
            FloorType ft = allFt.FirstOrDefault(x => x.Name == ftName) ?? allFt.First();

            var createdIds = new List<ElementId>();
            double minTop = 1e9, maxTop = -1e9;

            BridgeFailurePreprocessor pre;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Create Sloped Ramp", out pre))
            {
                if (replace)
                {
                    var olds = new FilteredElementCollector(doc).OfClass(typeof(Floor)).Cast<Floor>()
                        .Where(f => f.FloorType.Name == ft.Name).Select(f => f.Id).ToList();
                    foreach (var oid in olds) doc.Delete(oid);
                    doc.Regenerate();
                }

                foreach (var q in quads)
                {
                    var pts = GetPoints2D(q, "pts");
                    double[] zs = GetDoubleArray(q, "z_offsets");
                    if (pts.Count != 4 || zs.Length != 4) continue;

                    CurveArray ca = new CurveArray();
                    for (int i = 0; i < 4; i++)
                    {
                        double[] a = pts[i], b = pts[(i + 1) % 4];
                        ca.Append(Line.CreateBound(RevitHelpers.PT(a[0], a[1], 0), RevitHelpers.PT(b[0], b[1], 0)));
                    }
                    Floor fl = doc.Create.NewFloor(ca, ft, lv, false);
                    Parameter op = fl.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM);
                    if (op != null && !op.IsReadOnly) op.Set(0.0);
                    doc.Regenerate();

                    SlabShapeEditor sse = fl.SlabShapeEditor;
                    sse.Enable();
                    doc.Regenerate(); // CRITICAL: populate SlabShapeVertices after Enable()!
                    foreach (SlabShapeVertex v in sse.SlabShapeVertices)
                    {
                        double vx = RevitHelpers.ToMM(v.Position.X), vy = RevitHelpers.ToMM(v.Position.Y);
                        int bi = 0; double bd = 1e12;
                        for (int k = 0; k < 4; k++)
                        {
                            double d = Hypot2D(vx - pts[k][0], vy - pts[k][1]);
                            if (d < bd) { bd = d; bi = k; }
                        }
                        sse.ModifySubElement(v, RevitHelpers.MM(zs[bi]));
                    }
                    doc.Regenerate();
                    BoundingBoxXYZ bb = fl.get_BoundingBox(null);
                    if (bb != null)
                    {
                        minTop = Math.Min(minTop, RevitHelpers.ToMM(bb.Max.Z));
                        maxTop = Math.Max(maxTop, RevitHelpers.ToMM(bb.Max.Z));
                    }
                    createdIds.Add(fl.Id);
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
                { "floor_ids", createdIds.Select(x => x.IntegerValue).ToList() },
                { "min_seg_top_z_mm", Math.Round(minTop, 1) },
                { "max_seg_top_z_mm", Math.Round(maxTop, 1) },
                { "verified_z_drop_mm", Math.Round(maxTop - minTop, 1) },
                { "warnings", pre.Warnings }
            };
        }

        private Dictionary<string, object> HandleLoadArchFamily(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };
            string rfaPath = GetString(payload, "rfa_path", null);
            if (string.IsNullOrEmpty(rfaPath) || !File.Exists(rfaPath))
                return new Dictionary<string, object> { { "ok", false }, { "error", "Family file not found: " + (rfaPath ?? "") } };

            string newType = GetString(payload, "new_type_name", null);
            double? wMm = GetNullableDouble(payload, "width_mm");
            double? hMm = GetNullableDouble(payload, "height_mm");

            FamilySymbol sym = null;
            string famName = "";
            BridgeFailurePreprocessor pre;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Load Arch Family", out pre))
            {
                Family fam = RevitHelpers.SafeLoadFamily(doc, rfaPath, null, false);
                if (fam == null) throw new Exception("Failed to load family: " + rfaPath);
                famName = fam.Name;
                foreach (ElementId sid in fam.GetFamilySymbolIds())
                {
                    sym = doc.GetElement(sid) as FamilySymbol;
                    if (sym != null) break;
                }
                if (sym == null) throw new Exception("No FamilySymbol found in " + famName);
                if (!string.IsNullOrEmpty(newType))
                {
                    FamilySymbol ex = new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>()
                        .FirstOrDefault(s => s.FamilyName == famName && s.Name == newType);
                    sym = ex ?? (sym.Duplicate(newType) as FamilySymbol);
                }
                if (wMm.HasValue)
                {
                    if (!RevitHelpers.SetMM(sym, "宽度", wMm.Value)) RevitHelpers.SetMM(sym, "Width", wMm.Value);
                }
                if (hMm.HasValue)
                {
                    if (!RevitHelpers.SetMM(sym, "高度", hMm.Value)) RevitHelpers.SetMM(sym, "Height", hMm.Value);
                }
                if (!sym.IsActive) sym.Activate();
                doc.Regenerate();
                tx.Commit();
            }

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "family_name", famName },
                { "symbol_name", sym.Name },
                { "symbol_id", sym.Id.IntegerValue },
                { "rfa_path", rfaPath },
                { "warnings", pre.Warnings }
            };
        }

        private Dictionary<string, object> HandleCreateAsymmetricWallType(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };
            string name = GetString(payload, "name", "地上外墙_200核心+100外保温");
            double coreMm = GetDouble(payload, "core_thickness_mm", 200.0);
            double extMm = GetDouble(payload, "exterior_finish_mm", 100.0);
            string coreMat = GetString(payload, "core_material", "加气混凝土砌块");
            string extMat = GetString(payload, "exterior_material", "米黄色涂料");
            double[] rgb = GetDoubleArray(payload, "exterior_rgb");
            byte r = rgb.Length >= 3 ? (byte)rgb[0] : (byte)235;
            byte g = rgb.Length >= 3 ? (byte)rgb[1] : (byte)220;
            byte b = rgb.Length >= 3 ? (byte)rgb[2] : (byte)185;

            WallType wt = null;
            BridgeFailurePreprocessor pre;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Create Asymmetric WallType", out pre))
            {
                Material mCore = GetOrCreateMaterial(doc, coreMat, 190, 190, 186);
                Material mExt = GetOrCreateMaterial(doc, extMat, r, g, b);
                wt = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>()
                    .FirstOrDefault(w => w.Name == name);
                if (wt == null)
                {
                    WallType baseWt = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>()
                        .First(w => w.Kind == WallKind.Basic && w.GetCompoundStructure() != null);
                    wt = baseWt.Duplicate(name) as WallType;
                }
                var layers = new List<CompoundStructureLayer>
                {
                    new CompoundStructureLayer(RevitHelpers.MM(extMm), MaterialFunctionAssignment.Finish1, mExt.Id),
                    new CompoundStructureLayer(RevitHelpers.MM(coreMm), MaterialFunctionAssignment.Structure, mCore.Id)
                };
                CompoundStructure cs = CompoundStructure.CreateSimpleCompoundStructure(layers);
                cs.SetNumberOfShellLayers(ShellLayerType.Exterior, 1);
                cs.SetNumberOfShellLayers(ShellLayerType.Interior, 0);
                wt.SetCompoundStructure(cs);
                doc.Regenerate();
                tx.Commit();
            }

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "wall_type_id", wt.Id.IntegerValue },
                { "name", wt.Name },
                { "total_width_mm", Math.Round(wt.Width * 304.8, 1) },
                { "core_mm", coreMm },
                { "exterior_finish_mm", extMm },
                { "warnings", pre.Warnings }
            };
        }

        private Dictionary<string, object> HandleAutoAnnotatePlan(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };
            string viewName = GetString(payload, "view_name", "F1");
            bool doDims = GetBool(payload, "add_grid_dimensions", true);
            bool doDoors = GetBool(payload, "tag_doors", true);
            bool doWins = GetBool(payload, "tag_windows", true);
            double offMm = GetDouble(payload, "dim_offset_mm", 1800.0);

            ViewPlan vp = new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
                .FirstOrDefault(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan && v.Name == viewName);
            if (vp == null) return new Dictionary<string, object> { { "ok", false }, { "error", "FloorPlan view not found: " + viewName } };

            int dimsCreated = 0, tagsCreated = 0;
            BridgeFailurePreprocessor pre;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Auto Annotate FloorPlan", out pre))
            {
                if (doDims)
                {
                    var grids = new FilteredElementCollector(doc).OfClass(typeof(Grid)).Cast<Grid>().ToList();
                    var vGrids = new List<Grid>();
                    var hGrids = new List<Grid>();
                    double minX = 1e9, maxX = -1e9, minY = 1e9, maxY = -1e9;
                    foreach (var g in grids)
                    {
                        Line ln = g.Curve as Line;
                        if (ln == null) continue;
                        XYZ d = ln.Direction, p0 = ln.GetEndPoint(0), p1 = ln.GetEndPoint(1);
                        minX = Math.Min(minX, Math.Min(p0.X, p1.X)); maxX = Math.Max(maxX, Math.Max(p0.X, p1.X));
                        minY = Math.Min(minY, Math.Min(p0.Y, p1.Y)); maxY = Math.Max(maxY, Math.Max(p0.Y, p1.Y));
                        if (Math.Abs(d.Y) > Math.Abs(d.X)) vGrids.Add(g); else hGrids.Add(g);
                    }
                    vGrids = vGrids.OrderBy(g => g.Curve.GetEndPoint(0).X).ToList();
                    hGrids = hGrids.OrderBy(g => g.Curve.GetEndPoint(0).Y).ToList();

                    Action<List<Grid>, Line> addDim = (gList, dimLn) =>
                    {
                        if (gList.Count < 2) return;
                        ReferenceArray ra = new ReferenceArray();
                        foreach (var g in gList) ra.Append(new Reference(g));
                        try { doc.Create.NewDimension(vp, dimLn, ra); dimsCreated++; } catch { }
                    };

                    double o1 = RevitHelpers.MM(offMm), o2 = RevitHelpers.MM(offMm + 900.0);
                    if (vGrids.Count >= 2)
                    {
                        addDim(vGrids, Line.CreateBound(new XYZ(minX, minY + o1, 0), new XYZ(maxX, minY + o1, 0)));
                        addDim(new List<Grid> { vGrids.First(), vGrids.Last() }, Line.CreateBound(new XYZ(minX, minY + o2 * 0.4, 0), new XYZ(maxX, minY + o2 * 0.4, 0)));
                        addDim(vGrids, Line.CreateBound(new XYZ(minX, maxY - o1, 0), new XYZ(maxX, maxY - o1, 0)));
                    }
                    if (hGrids.Count >= 2)
                    {
                        addDim(hGrids, Line.CreateBound(new XYZ(minX + o1, minY, 0), new XYZ(minX + o1, maxY, 0)));
                        addDim(new List<Grid> { hGrids.First(), hGrids.Last() }, Line.CreateBound(new XYZ(minX + o2 * 0.4, minY, 0), new XYZ(minX + o2 * 0.4, maxY, 0)));
                        addDim(hGrids, Line.CreateBound(new XYZ(maxX - o1, minY, 0), new XYZ(maxX - o1, maxY, 0)));
                    }
                }

                Action<BuiltInCategory> tagCat = (bic) =>
                {
                    foreach (var el in new FilteredElementCollector(doc, vp.Id).OfCategory(bic).WhereElementIsNotElementType())
                    {
                        LocationPoint lp = el.Location as LocationPoint;
                        if (lp == null) continue;
                        try
                        {
                            IndependentTag.Create(doc, vp.Id, new Reference(el), false, TagMode.TM_ADDBY_CATEGORY, TagOrientation.Horizontal, lp.Point);
                            tagsCreated++;
                        }
                        catch { }
                    }
                };
                if (doDoors) tagCat(BuiltInCategory.OST_Doors);
                if (doWins) tagCat(BuiltInCategory.OST_Windows);
                doc.Regenerate();
                tx.Commit();
            }

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "view", vp.Name },
                { "dimensions_created", dimsCreated },
                { "tags_created", tagsCreated },
                { "warnings", pre.Warnings }
            };
        }

        private Dictionary<string, object> HandleCreateTopographyAndPad(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };
            double[] b = GetDoubleArray(payload, "bounds_mm");
            if (b.Length != 4) return new Dictionary<string, object> { { "ok", false }, { "error", "bounds_mm must be [minX, minY, maxX, maxY]." } };

            string batchId = MakeBatchId(payload, "site");
            double elevMm = GetDouble(payload, "elevation_mm", -1200.0);
            string matName = GetString(payload, "material_name", "场地草坪");
            double[] rgb = GetDoubleArray(payload, "rgb");
            byte r = rgb.Length >= 3 ? (byte)rgb[0] : (byte)112;
            byte g = rgb.Length >= 3 ? (byte)rgb[1] : (byte)158;
            byte bv = rgb.Length >= 3 ? (byte)rgb[2] : (byte)86;
            string padLvName = GetString(payload, "pad_level", null);
            var padPoly = GetPoints2D(payload, "pad_polygon_mm");

            var createdIds = new List<ElementId>();
            int topoId = -1, padId = -1;
            BridgeFailurePreprocessor pre;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Create Topography and BuildingPad", out pre))
            {
                Material mat = GetOrCreateMaterial(doc, matName, r, g, bv);
                double z = RevitHelpers.MM(elevMm);
                var pts = new List<XYZ>
                {
                    new XYZ(RevitHelpers.MM(b[0]), RevitHelpers.MM(b[1]), z),
                    new XYZ(RevitHelpers.MM(b[2]), RevitHelpers.MM(b[1]), z),
                    new XYZ(RevitHelpers.MM(b[2]), RevitHelpers.MM(b[3]), z),
                    new XYZ(RevitHelpers.MM(b[0]), RevitHelpers.MM(b[3]), z)
                };
                TopographySurface topo = TopographySurface.Create(doc, pts);
                topo.MaterialId = mat.Id;
                topoId = topo.Id.IntegerValue;
                createdIds.Add(topo.Id);

                if (!string.IsNullOrEmpty(padLvName) && padPoly.Count >= 3)
                {
                    Level lvPad = RevitHelpers.GetLevel(doc, padLvName);
                    BuildingPadType padType = new FilteredElementCollector(doc).OfClass(typeof(BuildingPadType)).Cast<BuildingPadType>().FirstOrDefault();
                    if (lvPad != null && padType != null)
                    {
                        CurveLoop cl = new CurveLoop();
                        for (int i = 0; i < padPoly.Count; i++)
                        {
                            double[] p0 = padPoly[i], p1 = padPoly[(i + 1) % padPoly.Count];
                            cl.Append(Line.CreateBound(RevitHelpers.PT(p0[0], p0[1], 0), RevitHelpers.PT(p1[0], p1[1], 0)));
                        }
                        BuildingPad pad = BuildingPad.Create(doc, padType.Id, lvPad.Id, new List<CurveLoop> { cl });
                        padId = pad.Id.IntegerValue;
                        createdIds.Add(pad.Id);
                    }
                }
                TagBatch(doc, createdIds, batchId);
                doc.Regenerate();
                tx.Commit();
            }

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "batch_id", batchId },
                { "topography_id", topoId },
                { "building_pad_id", padId },
                { "elevation_mm", elevMm },
                { "warnings", pre.Warnings }
            };
        }

        private Dictionary<string, object> HandleInspectRvtReadonly(UIApplication uiapp, Dictionary<string, object> payload)
        {
            string path = GetString(payload, "path", null);
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return new Dictionary<string, object> { { "ok", false }, { "error", "File not found: " + (path ?? "") } };

            Document bg = uiapp.Application.OpenDocumentFile(path);
            try
            {
                var levels = new FilteredElementCollector(bg).OfClass(typeof(Level)).Cast<Level>()
                    .OrderBy(l => l.Elevation).Select(l => l.Name + "=" + Math.Round(RevitHelpers.ToMM(l.Elevation))).ToList();
                BuiltInCategory[] cats = new BuiltInCategory[]
                {
                    BuiltInCategory.OST_Walls, BuiltInCategory.OST_Floors, BuiltInCategory.OST_Roofs,
                    BuiltInCategory.OST_Doors, BuiltInCategory.OST_Windows, BuiltInCategory.OST_Stairs,
                    BuiltInCategory.OST_StairsRailing, BuiltInCategory.OST_Ramps, BuiltInCategory.OST_GenericModel,
                    BuiltInCategory.OST_Furniture, BuiltInCategory.OST_PlumbingFixtures, BuiltInCategory.OST_Planting,
                    BuiltInCategory.OST_Topography, BuiltInCategory.OST_BuildingPad, BuiltInCategory.OST_Dimensions, BuiltInCategory.OST_Sheets
                };
                var counts = new Dictionary<string, int>();
                foreach (var c in cats)
                {
                    int n = new FilteredElementCollector(bg).OfCategory(c).WhereElementIsNotElementType().GetElementCount();
                    if (n > 0) counts[c.ToString().Replace("OST_", "")] = n;
                }
                var fams = new FilteredElementCollector(bg).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>()
                    .Where(fi => fi.Category != null && fi.Category.CategoryType == CategoryType.Model)
                    .GroupBy(fi => fi.Category.Name + "::" + fi.Symbol.FamilyName)
                    .Select(g => g.Key + " x" + g.Count()).OrderBy(x => x).Take(50).ToList();
                return new Dictionary<string, object>
                {
                    { "ok", true },
                    { "title", bg.Title },
                    { "levels", levels },
                    { "counts", counts },
                    { "families", fams }
                };
            }
            finally
            {
                bg.Close(false);
            }
        }
    }
}

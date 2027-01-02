using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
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
        private static readonly List<string> _recentBatchOrder = new List<string>();

        private static string MakeBatchId(Dictionary<string, object> payload, string prefix)
        {
            string userBatch = GetString(payload, "batch_id", null);
            string bid;
            if (!string.IsNullOrEmpty(userBatch))
            {
                bid = userBatch.Trim().Replace("|", "_");
            }
            else
            {
                int seq;
                lock (_batchLock) { _batchSeq++; seq = _batchSeq; }
                bid = string.Format("{0}_{1:D3}_{2}", DateTime.Now.ToString("yyyyMMdd_HHmmss"), seq, prefix);
            }
            lock (_batchLock)
            {
                _recentBatchOrder.RemoveAll(x => string.Equals(x, bid, StringComparison.OrdinalIgnoreCase));
                _recentBatchOrder.Add(bid);
                if (_recentBatchOrder.Count > 256) _recentBatchOrder.RemoveAt(0);
            }
            return bid;
        }

        private static string ExtractMcpBatchId(string comment)
        {
            if (string.IsNullOrEmpty(comment)) return null;
            Match m = Regex.Match(comment, @"(?:^|\|\s*)MCP:([^\s|]+)");
            return m.Success ? m.Groups[1].Value.Trim() : null;
        }

        private static int TagBatch(Document doc, IEnumerable<ElementId> ids, string batchId)
        {
            if (string.IsNullOrEmpty(batchId) || ids == null) return 0;
            string marker = "MCP:" + batchId;
            int tagged = 0;
            foreach (ElementId id in ids)
            {
                if (id == null || id == ElementId.InvalidElementId) continue;
                Element el = doc.GetElement(id);
                if (el == null) continue;
                Parameter p = el.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS);
                if (p != null && !p.IsReadOnly && p.StorageType == StorageType.String)
                {
                    try
                    {
                        string existing = (p.AsString() ?? "").Trim();
                        string nextVal;
                        if (string.IsNullOrEmpty(existing))
                        {
                            nextVal = marker;
                        }
                        else if (Regex.IsMatch(existing, @"(?:^|\|\s*)MCP:[^\s|]+"))
                        {
                            nextVal = Regex.Replace(existing, @"MCP:[^\s|]+", marker);
                        }
                        else
                        {
                            nextVal = existing + " | " + marker;
                        }
                        if (p.Set(nextVal)) tagged++;
                    }
                    catch { }
                }
            }
            return tagged;
        }

        private static double Hypot2D(double dx, double dy) { return Math.Sqrt(dx * dx + dy * dy); }

        private static bool RayHitsSegment2D(double px, double py, double dx, double dy, double x0, double y0, double x1, double y1, double minT, double maxT)
        {
            double sx = x1 - x0, sy = y1 - y0;
            double denom = dx * sy - dy * sx;
            if (Math.Abs(denom) < 1e-9) return false;
            double qpx = x0 - px, qpy = y0 - py;
            double t = (qpx * sy - qpy * sx) / denom;
            double u = (qpx * dy - qpy * dx) / denom;
            return t >= minT && t <= maxT && u >= -0.001 && u <= 1.001;
        }

        private static bool TryGetWallExteriorNormal2D(Wall hostWall, double pxMm, double pyMm, List<Wall> allWalls, double bMidX, double bMidY, out double ox, out double oy, out bool isClearExterior)
        {
            ox = 0; oy = 0; isClearExterior = false;
            if (hostWall == null || hostWall.Orientation == null) return false;
            double nx = hostWall.Orientation.X, ny = hostWall.Orientation.Y;
            double nlen = Hypot2D(nx, ny);
            if (nlen < 1e-6) return false;
            nx /= nlen; ny /= nlen;

            BoundingBoxXYZ hbb = hostWall.get_BoundingBox(null);
            double hMidZ = hbb != null ? 0.5 * RevitHelpers.ToMM(hbb.Min.Z + hbb.Max.Z) : 1500.0;

            int plusHits = 0, minusHits = 0;
            foreach (Wall w in allWalls)
            {
                if (w.Id == hostWall.Id) continue;
                string wtn = w.WallType != null ? w.WallType.Name : "";
                if (wtn.Contains("挡土") || wtn.Contains("围墙")) continue;
                BoundingBoxXYZ wbb = w.get_BoundingBox(null);
                if (wbb != null)
                {
                    if (RevitHelpers.ToMM(wbb.Max.Z) < hMidZ - 500.0 || RevitHelpers.ToMM(wbb.Min.Z) > hMidZ + 500.0) continue;
                }
                LocationCurve lc = w.Location as LocationCurve;
                if (lc == null) continue;
                XYZ a = lc.Curve.GetEndPoint(0), b = lc.Curve.GetEndPoint(1);
                double ax = RevitHelpers.ToMM(a.X), ay = RevitHelpers.ToMM(a.Y);
                double bx = RevitHelpers.ToMM(b.X), by = RevitHelpers.ToMM(b.Y);
                if (RayHitsSegment2D(pxMm, pyMm, nx, ny, ax, ay, bx, by, 300.0, 30000.0)) plusHits++;
                if (RayHitsSegment2D(pxMm, pyMm, -nx, -ny, ax, ay, bx, by, 300.0, 30000.0)) minusHits++;
            }

            if (plusHits == 0 && minusHits > 0)
            {
                ox = nx; oy = ny; isClearExterior = true; return true;
            }
            if (minusHits == 0 && plusHits > 0)
            {
                ox = -nx; oy = -ny; isClearExterior = true; return true;
            }
            // Fallback: pick normal pointing away from building centroid
            double awayX = pxMm - bMidX, awayY = pyMm - bMidY;
            if (awayX * nx + awayY * ny >= 0) { ox = nx; oy = ny; }
            else { ox = -nx; oy = -ny; }
            return true;
        }

        private static bool PointInsideFloorTopFace(Floor fl, double xMm, double yMm, double zMm)
        {
            if (fl == null) return false;
            var opt = new Options { DetailLevel = ViewDetailLevel.Coarse };
            GeometryElement ge = fl.get_Geometry(opt);
            if (ge == null) return false;
            XYZ testPt = RevitHelpers.PT(xMm, yMm, zMm);
            var stack = new Stack<GeometryElement>();
            stack.Push(ge);
            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                if (cur == null) continue;
                foreach (GeometryObject obj in cur)
                {
                    Solid s = obj as Solid;
                    if (s != null && s.Volume > 1e-6)
                    {
                        foreach (Face f in s.Faces)
                        {
                            PlanarFace pf = f as PlanarFace;
                            if (pf != null && pf.FaceNormal.Z > 0.85)
                            {
                                IntersectionResult ir = pf.Project(testPt);
                                if (ir != null) return true;
                            }
                        }
                    }
                    else
                    {
                        GeometryInstance gi = obj as GeometryInstance;
                        if (gi != null) stack.Push(gi.GetInstanceGeometry());
                    }
                }
            }
            return false;
        }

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
                string bid = ExtractMcpBatchId(p.AsString());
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
            foreach (var kv in map.OrderBy(k => k.Value.Max(e => e.Id.IntegerValue)))
            {
                var catCounts = kv.Value.Where(e => e.Category != null)
                    .GroupBy(e => e.Category.Name)
                    .ToDictionary(g => g.Key, g => g.Count());
                batches.Add(new Dictionary<string, object>
                {
                    { "batch_id", kv.Key },
                    { "element_count", kv.Value.Count },
                    { "max_element_id", kv.Value.Max(e => e.Id.IntegerValue) },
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
            bool dryRun = GetBool(payload, "dry_run", false);
            var byBatch = new Dictionary<string, List<ElementId>>();
            foreach (Element el in new FilteredElementCollector(doc).WhereElementIsNotElementType())
            {
                Parameter p = el.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS);
                if (p == null) continue;
                string bid = ExtractMcpBatchId(p.AsString());
                if (string.IsNullOrEmpty(bid)) continue;
                List<ElementId> ids;
                if (!byBatch.TryGetValue(bid, out ids)) { ids = new List<ElementId>(); byBatch[bid] = ids; }
                ids.Add(el.Id);
            }
            if (byBatch.Count == 0)
                return new Dictionary<string, object> { { "ok", false }, { "error", "No MCP-tagged batches exist in this document." } };

            if (string.Equals(target, "latest", StringComparison.OrdinalIgnoreCase))
            {
                string picked = null;
                lock (_batchLock)
                {
                    for (int i = _recentBatchOrder.Count - 1; i >= 0; i--)
                    {
                        if (byBatch.ContainsKey(_recentBatchOrder[i]))
                        {
                            picked = _recentBatchOrder[i];
                            break;
                        }
                    }
                }
                // Cross-restart / custom-name fallback: batch with highest monotonic Revit ElementId
                if (string.IsNullOrEmpty(picked))
                    picked = byBatch.OrderBy(kv => kv.Value.Max(id => id.IntegerValue)).Last().Key;
                target = picked;
            }
            List<ElementId> toDelete;
            if (!byBatch.TryGetValue(target, out toDelete) || toDelete.Count == 0)
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "error", "Batch not found: " + target },
                    { "available_batches", byBatch.OrderBy(kv => kv.Value.Max(id => id.IntegerValue)).Select(kv => kv.Key).ToList() }
                };
            }

            if (dryRun)
            {
                var catCounts = new Dictionary<string, int>();
                var sampleIds = new List<int>();
                foreach (ElementId id in toDelete)
                {
                    Element el = doc.GetElement(id);
                    if (el == null) continue;
                    string cn = (el.Category != null && !string.IsNullOrEmpty(el.Category.Name)) ? el.Category.Name : el.GetType().Name;
                    catCounts[cn] = catCounts.ContainsKey(cn) ? (catCounts[cn] + 1) : 1;
                    if (sampleIds.Count < 20) sampleIds.Add(id.IntegerValue);
                }
                return new Dictionary<string, object>
                {
                    { "ok", true },
                    { "dry_run", true },
                    { "target_batch", target },
                    { "would_delete_count", toDelete.Count },
                    { "by_category", catCounts },
                    { "sample_ids", sampleIds },
                    { "hint", "预览模式未删除任何构件。确认无误后请传 dry_run=false 执行撤回。" }
                };
            }

            BridgeFailurePreprocessor pre;
            var allDeleted = new HashSet<int>();
            var failed = new List<string>();
            TransactionStatus txStatus = TransactionStatus.Uninitialized;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Rollback MCP Batch " + target, out pre))
            {
                foreach (ElementId id in toDelete)
                {
                    if (doc.GetElement(id) == null) continue;
                    try
                    {
                        ICollection<ElementId> removed = doc.Delete(id);
                        if (removed != null && removed.Count > 0)
                        {
                            foreach (ElementId rid in removed) allDeleted.Add(rid.IntegerValue);
                        }
                        else
                        {
                            failed.Add("#" + id.IntegerValue + ": doc.Delete returned 0 elements");
                        }
                    }
                    catch (Exception ex) { failed.Add("#" + id.IntegerValue + ": " + ex.Message); }
                }
                doc.Regenerate();
                txStatus = tx.Commit();
            }
            bool committed = (txStatus == TransactionStatus.Committed);
            if (!committed) allDeleted.Clear();
            return new Dictionary<string, object>
            {
                { "ok", committed && pre.Errors.Count == 0 && failed.Count == 0 && allDeleted.Count > 0 },
                { "tx_status", txStatus.ToString() },
                { "rolled_back_batch", target },
                { "deleted_count", allDeleted.Count },
                { "failed", failed },
                { "warnings", pre.Warnings },
                { "failure_errors", pre.Errors }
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
        private Dictionary<string, object> HandleCreateLevelsGrids(UIDocument uidoc, Document doc, Dictionary<string, object> payload)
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
            bool cleanupDefault = GetBool(payload, "cleanup_default_levels", false);
            var cleanedDefaults = new List<string>();
            var reqLevelNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rl in reqLevels)
            {
                string rn = GetString(rl, "name", null);
                if (!string.IsNullOrEmpty(rn)) reqLevelNames.Add(rn);
            }

            BridgeFailurePreprocessor pre;
            TransactionStatus txStatus = TransactionStatus.Uninitialized;
            var createdGridIds = new HashSet<int>();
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
                    double? prevElevMm = null;
                    bool updatedElev = false;
                    if (lv == null)
                    {
                        lv = Level.Create(doc, RevitHelpers.MM(elevMm));
                        lv.Name = name;
                        createdIds.Add(lv.Id);
                        isNew = true;
                    }
                    else
                    {
                        prevElevMm = Math.Round(RevitHelpers.ToMM(lv.Elevation), 2);
                        if (Math.Abs(prevElevMm.Value - elevMm) > 0.1)
                        {
                            lv.Elevation = RevitHelpers.MM(elevMm);
                            updatedElev = true;
                        }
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
                    var lvEntry = new Dictionary<string, object> { { "id", lv.Id.IntegerValue }, { "name", lv.Name }, { "elevation_mm", elevMm }, { "created", isNew } };
                    if (updatedElev) { lvEntry["updated_elevation"] = true; lvEntry["previous_elevation_mm"] = prevElevMm; }
                    lvOut.Add(lvEntry);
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
                    createdGridIds.Add(g.Id.IntegerValue);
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
                    createdGridIds.Add(g.Id.IntegerValue);
                    gridOut.Add(new Dictionary<string, object> { { "id", g.Id.IntegerValue }, { "name", g.Name }, { "axis", "Y" }, { "pos_mm", yMm } });
                }

                // Auto-stretch Grids vertically: always stretch newly created grids; stretch existing grids only when levels were added/updated
                var allDocLevels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().ToList();
                if (allDocLevels.Count > 0 && (createdGridIds.Count > 0 || reqLevels.Count > 0))
                {
                    double minElevFt = allDocLevels.Min(l => l.Elevation) - RevitHelpers.MM(3000.0);
                    double maxElevFt = allDocLevels.Max(l => l.Elevation) + RevitHelpers.MM(5000.0);
                    if (maxElevFt > minElevFt + RevitHelpers.MM(500.0))
                    {
                        foreach (Grid g in new FilteredElementCollector(doc).OfClass(typeof(Grid)).Cast<Grid>())
                        {
                            if (reqLevels.Count == 0 && !createdGridIds.Contains(g.Id.IntegerValue)) continue;
                            try { g.SetVerticalExtents(minElevFt, maxElevFt); } catch { }
                        }
                    }
                }

                // Auto-stretch Level datum curves in existing Elevations/Sections outside large grid spans
                if (reqXGrids.Count > 0 || reqYGrids.Count > 0)
                {
                    var elevViews = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>()
                        .Where(v => !v.IsTemplate && (v.ViewType == ViewType.Elevation || v.ViewType == ViewType.Section)).ToList();
                    foreach (View ev in elevViews)
                    {
                        bool isXSpan = Math.Abs(ev.RightDirection.X) > Math.Abs(ev.RightDirection.Y);
                        double c0 = RevitHelpers.MM((isXSpan ? minX : minY) - extMm - 1500.0);
                        double c1 = RevitHelpers.MM((isXSpan ? maxX : maxY) + extMm + 1500.0);
                        foreach (Level lv in allDocLevels)
                        {
                            try
                            {
                                var crvs = lv.GetCurvesInView(DatumExtentType.ViewSpecific, ev);
                                if (crvs == null || crvs.Count == 0) continue;
                                Line oldLn = crvs[0] as Line;
                                if (oldLn == null) continue;
                                XYZ ep0 = oldLn.GetEndPoint(0), ep1 = oldLn.GetEndPoint(1);
                                XYZ dir = (ep1 - ep0).Normalize();
                                XYZ np0, np1;
                                if (Math.Abs(dir.X) > Math.Abs(dir.Y))
                                {
                                    np0 = dir.X > 0 ? new XYZ(c0, ep0.Y, lv.Elevation) : new XYZ(c1, ep0.Y, lv.Elevation);
                                    np1 = dir.X > 0 ? new XYZ(c1, ep0.Y, lv.Elevation) : new XYZ(c0, ep0.Y, lv.Elevation);
                                }
                                else
                                {
                                    np0 = dir.Y > 0 ? new XYZ(ep0.X, c0, lv.Elevation) : new XYZ(ep0.X, c1, lv.Elevation);
                                    np1 = dir.Y > 0 ? new XYZ(ep0.X, c1, lv.Elevation) : new XYZ(ep0.X, c0, lv.Elevation);
                                }
                                lv.SetCurveInView(DatumExtentType.ViewSpecific, ev, Line.CreateBound(np0, np1));
                            }
                            catch { }
                        }
                    }
                }

                TagBatch(doc, createdIds, batchId);
                doc.Regenerate();
                txStatus = tx.Commit();
            }

            // Clean up unused template default levels AFTER switching active view off '标高 1' (outside open tx!)
            if (txStatus == TransactionStatus.Committed && cleanupDefault && reqLevelNames.Count > 0)
            {
                var defaultNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "标高 1", "标高 2", "Level 1", "Level 2" };
                try
                {
                    if (uidoc != null && uidoc.ActiveView != null && uidoc.ActiveView.GenLevel != null &&
                        defaultNames.Contains(uidoc.ActiveView.GenLevel.Name) && !reqLevelNames.Contains(uidoc.ActiveView.GenLevel.Name))
                    {
                        var candidatePlans = new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
                            .Where(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan && v.GenLevel != null && reqLevelNames.Contains(v.GenLevel.Name))
                            .OrderBy(v => Math.Abs(v.GenLevel.Elevation)).ToList();
                        if (candidatePlans.Count > 0)
                            uidoc.ActiveView = candidatePlans[0];
                    }
                }
                catch { }

                BridgeFailurePreprocessor cleanPre;
                var pendingClean = new List<Tuple<ElementId, string>>();
                TransactionStatus cleanTxStatus = TransactionStatus.Uninitialized;
                using (var txClean = RevitHelpers.StartSafeTx(doc, "Cleanup Default Template Levels", out cleanPre))
                {
                    // Collect ALL level references (including wall top/base constraints, stairs, rooms, columns, roofs, and views on sheets!)
                    var usedLevelIds = new HashSet<int>();
                    BuiltInParameter[] lvRefParams = new BuiltInParameter[]
                    {
                        BuiltInParameter.WALL_BASE_CONSTRAINT,
                        BuiltInParameter.WALL_HEIGHT_TYPE,
                        BuiltInParameter.FAMILY_BASE_LEVEL_PARAM,
                        BuiltInParameter.FAMILY_TOP_LEVEL_PARAM,
                        BuiltInParameter.FAMILY_LEVEL_PARAM,
                        BuiltInParameter.INSTANCE_REFERENCE_LEVEL_PARAM,
                        BuiltInParameter.STAIRS_BASE_LEVEL_PARAM,
                        BuiltInParameter.STAIRS_TOP_LEVEL_PARAM,
                        BuiltInParameter.ROOF_BASE_LEVEL_PARAM,
                        BuiltInParameter.LEVEL_PARAM,
                        BuiltInParameter.SCHEDULE_LEVEL_PARAM
                    };
                    var viewsOnSheets = new HashSet<int>(
                        new FilteredElementCollector(doc).OfClass(typeof(Viewport)).Cast<Viewport>()
                            .Where(vp => vp.ViewId != null).Select(vp => vp.ViewId.IntegerValue));

                    foreach (Element el in new FilteredElementCollector(doc).WhereElementIsNotElementType())
                    {
                        if (el is Level || el is Grid) continue;
                        View vEl = el as View;
                        if (vEl != null)
                        {
                            // Protect levels referenced by views placed on sheets, active view, or non-default views
                            if (vEl.GenLevel != null && (viewsOnSheets.Contains(vEl.Id.IntegerValue)
                                || (uidoc != null && uidoc.ActiveView != null && uidoc.ActiveView.Id == vEl.Id)
                                || !defaultNames.Contains(vEl.Name)))
                            {
                                usedLevelIds.Add(vEl.GenLevel.Id.IntegerValue);
                            }
                            continue;
                        }
                        if (el.LevelId != null && el.LevelId.IntegerValue > 0) usedLevelIds.Add(el.LevelId.IntegerValue);
                        for (int pi = 0; pi < lvRefParams.Length; pi++)
                        {
                            Parameter rp = el.get_Parameter(lvRefParams[pi]);
                            if (rp != null && rp.StorageType == StorageType.ElementId)
                            {
                                ElementId refId = rp.AsElementId();
                                if (refId != null && refId.IntegerValue > 0) usedLevelIds.Add(refId.IntegerValue);
                            }
                        }
                    }

                    var allLvs = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().ToList();
                    foreach (Level dlv in allLvs)
                    {
                        if (defaultNames.Contains(dlv.Name) && !reqLevelNames.Contains(dlv.Name) && !usedLevelIds.Contains(dlv.Id.IntegerValue))
                        {
                            string dname = dlv.Name;
                            ElementId did = dlv.Id;
                            try
                            {
                                ICollection<ElementId> delRes = doc.Delete(did);
                                if (delRes != null && delRes.Count > 0) pendingClean.Add(Tuple.Create(did, dname));
                            }
                            catch { }
                        }
                    }
                    doc.Regenerate();
                    cleanTxStatus = txClean.Commit();
                }
                // Only record cleaned_default_levels AFTER transaction actually commits and level is gone!
                if (cleanTxStatus == TransactionStatus.Committed)
                {
                    foreach (var pc in pendingClean)
                    {
                        if (doc.GetElement(pc.Item1) == null) cleanedDefaults.Add(pc.Item2);
                    }
                }
            }

            return new Dictionary<string, object>
            {
                { "ok", txStatus == TransactionStatus.Committed && pre.Errors.Count == 0 },
                { "tx_status", txStatus.ToString() },
                { "batch_id", batchId },
                { "levels", lvOut },
                { "cleaned_default_levels", cleanedDefaults },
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
                .Where(wt => wt.Kind == WallKind.Basic || wt.Kind == WallKind.Curtain).ToList();
            WallType fallbackWt = allWallTypes.FirstOrDefault(wt => wt.Kind == WallKind.Basic) ?? allWallTypes.FirstOrDefault();
            if (fallbackWt == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No Basic or Curtain WallType found." } };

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
            int replaceFloorId = GetInt(payload, "replace_floor_id", -1);
            Floor oldFloor = replaceFloorId > 0 ? doc.GetElement(new ElementId(replaceFloorId)) as Floor : null;
            if (replaceFloorId > 0 && oldFloor == null)
                return new Dictionary<string, object> { { "ok", false }, { "error", "replace_floor_id not found: " + replaceFloorId } };

            string lvName = GetString(payload, "level", null);
            string ftName = GetString(payload, "floor_type", null);
            double? offsetOpt = GetNullableDouble(payload, "offset_mm");
            double? thicknessOpt = GetNullableDouble(payload, "thickness_mm");
            bool structural = GetBool(payload, "structural", false);

            Level lv = !string.IsNullOrEmpty(lvName) ? RevitHelpers.GetLevel(doc, lvName)
                : (oldFloor != null ? doc.GetElement(oldFloor.LevelId) as Level : RevitHelpers.GetLevel(doc, "1F") ?? RevitHelpers.GetLevel(doc, "F1"));
            if (lv == null) return new Dictionary<string, object> { { "ok", false }, { "error", "Level not found: " + (lvName ?? "1F/F1") } };

            var allFt = new FilteredElementCollector(doc).OfClass(typeof(FloorType)).Cast<FloorType>()
                .Where(f => !f.IsFoundationSlab && f.GetCompoundStructure() != null).ToList();
            if (allFt.Count == 0)
                return new Dictionary<string, object> { { "ok", false }, { "error", "No valid FloorType with CompoundStructure found in document." } };

            if (thicknessOpt.HasValue && thicknessOpt.Value <= 10.0)
                return new Dictionary<string, object> { { "ok", false }, { "error", "thickness_mm must be > 10mm (received " + thicknessOpt.Value + ")." } };

            FloorType ft = null;
            if (!string.IsNullOrEmpty(ftName))
            {
                ft = allFt.FirstOrDefault(x => string.Equals(x.Name, ftName, StringComparison.OrdinalIgnoreCase))
                    ?? allFt.FirstOrDefault(x => x.Name.IndexOf(ftName, StringComparison.OrdinalIgnoreCase) >= 0);
                if (ft == null)
                {
                    return new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "error", "FloorType not found: " + ftName },
                        { "available_floor_types", allFt.Select(x => x.Name).ToList() }
                    };
                }
            }
            else
            {
                ft = (oldFloor != null && oldFloor.FloorType != null) ? oldFloor.FloorType : allFt.First();
            }

            double offsetMm = 0.0;
            if (offsetOpt.HasValue) offsetMm = offsetOpt.Value;
            else if (oldFloor != null)
            {
                Parameter oldOp = oldFloor.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM);
                if (oldOp != null) offsetMm = RevitHelpers.ToMM(oldOp.AsDouble());
            }

            BridgeFailurePreprocessor pre;
            ElementId newId = ElementId.InvalidElementId;
            var openingIds = new List<int>();
            TransactionStatus txStatus = TransactionStatus.Uninitialized;
            string thickErr = null;
            using (var tx = RevitHelpers.StartSafeTx(doc, replaceFloorId > 0 ? "Replace Floor" : "Create Floor", out pre))
            {
                // Native thickness_mm via CompoundStructure: verify width, never reuse mismatched type, never collide on rounding!
                if (thicknessOpt.HasValue)
                {
                    double curWidthMm = RevitHelpers.ToMM(ft.GetCompoundStructure().GetWidth());
                    if (Math.Abs(curWidthMm - thicknessOpt.Value) > 0.5)
                    {
                        string baseStem = !string.IsNullOrEmpty(ftName) ? ft.Name : "楼板";
                        baseStem = Regex.Replace(baseStem, @"_\d+(?:\.\d+)?mm$", "", RegexOptions.IgnoreCase);
                        string wantName = string.Format("{0}_{1:0.##}mm", baseStem, thicknessOpt.Value);
                        FloorType matchingExisting = allFt.FirstOrDefault(x =>
                            string.Equals(x.Name, wantName, StringComparison.OrdinalIgnoreCase) &&
                            Math.Abs(RevitHelpers.ToMM(x.GetCompoundStructure().GetWidth()) - thicknessOpt.Value) <= 0.5);
                        if (matchingExisting != null)
                        {
                            ft = matchingExisting;
                        }
                        else
                        {
                            string uniqueName = wantName;
                            int sfx = 2;
                            while (allFt.Any(x => string.Equals(x.Name, uniqueName, StringComparison.OrdinalIgnoreCase)))
                            {
                                uniqueName = wantName + "_" + sfx;
                                sfx++;
                            }
                            FloorType dup = ft.Duplicate(uniqueName) as FloorType;
                            if (dup == null || !RevitHelpers.SetFloorTypeThicknessMM(dup, thicknessOpt.Value))
                            {
                                thickErr = "Failed to set CompoundStructure thickness_mm=" + thicknessOpt.Value + " on duplicated FloorType '" + uniqueName + "'.";
                                tx.RollBack();
                            }
                            else
                            {
                                ft = dup;
                            }
                        }
                    }
                }

                if (string.IsNullOrEmpty(thickErr))
                {
                    if (oldFloor != null)
                    {
                        doc.Delete(oldFloor.Id);
                        doc.Regenerate();
                    }

                    // Place curve loop at lv.Elevation (not Z=0) so upper-story slabs never drop to Z=0!
                    double lvElevMm = RevitHelpers.ToMM(lv.Elevation);
                    CurveArray ca = new CurveArray();
                    for (int i = 0; i < pts.Count; i++)
                    {
                        double[] a = pts[i], b = pts[(i + 1) % pts.Count];
                        if (Hypot2D(b[0] - a[0], b[1] - a[1]) < 5.0) continue;
                        ca.Append(Line.CreateBound(RevitHelpers.PT(a[0], a[1], lvElevMm), RevitHelpers.PT(b[0], b[1], lvElevMm)));
                    }
                    Floor fl = doc.Create.NewFloor(ca, ft, lv, structural);
                    Parameter lvP = fl.get_Parameter(BuiltInParameter.LEVEL_PARAM);
                    if (lvP != null && !lvP.IsReadOnly && lvP.AsElementId().IntegerValue != lv.Id.IntegerValue)
                        lvP.Set(lv.Id);
                    Parameter op = fl.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM);
                    if (op != null && !op.IsReadOnly) op.Set(RevitHelpers.MM(offsetMm));
                    newId = fl.Id;
                    TagBatch(doc, new[] { newId }, batchId);
                    doc.Regenerate();

                    // Optional inline openings_mm: cut stairwell / shaft openings in the same atomic transaction
                    if (payload.ContainsKey("openings_mm") && payload["openings_mm"] is IEnumerable)
                    {
                        double zMm = RevitHelpers.ToMM(lv.Elevation) + offsetMm;
                        foreach (object oItem in (IEnumerable)payload["openings_mm"])
                        {
                            var oPts = new List<double[]>();
                            var oDict = oItem as Dictionary<string, object>;
                            if (oDict != null)
                            {
                                double x0 = GetDouble(oDict, "min_x_mm", 0), x1 = GetDouble(oDict, "max_x_mm", 0);
                                double y0 = GetDouble(oDict, "min_y_mm", 0), y1 = GetDouble(oDict, "max_y_mm", 0);
                                if (x1 > x0 + 50 && y1 > y0 + 50)
                                {
                                    oPts.Add(new double[] { x0, y0 });
                                    oPts.Add(new double[] { x1, y0 });
                                    oPts.Add(new double[] { x1, y1 });
                                    oPts.Add(new double[] { x0, y1 });
                                }
                            }
                            else if (oItem is IEnumerable)
                            {
                                foreach (object ptObj in (IEnumerable)oItem)
                                {
                                    var arr = ptObj as IEnumerable;
                                    if (arr == null) continue;
                                    var vals = new List<double>();
                                    foreach (object v in arr)
                                    {
                                        double dv;
                                        if (v != null && double.TryParse(v.ToString(), out dv)) vals.Add(dv);
                                    }
                                    if (vals.Count >= 2) oPts.Add(new double[] { vals[0], vals[1] });
                                }
                            }
                            if (oPts.Count >= 3)
                            {
                                CurveArray oca = new CurveArray();
                                for (int i = 0; i < oPts.Count; i++)
                                {
                                    double[] a = oPts[i], b = oPts[(i + 1) % oPts.Count];
                                    if (Hypot2D(b[0] - a[0], b[1] - a[1]) < 5.0) continue;
                                    oca.Append(Line.CreateBound(RevitHelpers.PT(a[0], a[1], zMm), RevitHelpers.PT(b[0], b[1], zMm)));
                                }
                                Opening cutOp = doc.Create.NewOpening(fl, oca, true);
                                if (cutOp != null) openingIds.Add(cutOp.Id.IntegerValue);
                            }
                        }
                        doc.Regenerate();
                    }

                    txStatus = tx.Commit();
                }
            }

            if (!string.IsNullOrEmpty(thickErr))
                return new Dictionary<string, object> { { "ok", false }, { "error", thickErr }, { "warnings", pre.Warnings } };

            double[] zRangeMm = null;
            double areaM2 = 0.0;
            double actualThickMm = 0.0;
            Floor flOut = (txStatus == TransactionStatus.Committed && newId != ElementId.InvalidElementId) ? doc.GetElement(newId) as Floor : null;
            if (flOut != null)
            {
                BoundingBoxXYZ fbb = flOut.get_BoundingBox(null);
                if (fbb != null) zRangeMm = new double[] { RevitHelpers.ToMM(fbb.Min.Z), RevitHelpers.ToMM(fbb.Max.Z) };
                Parameter pa = flOut.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED);
                if (pa != null) areaM2 = Math.Round(pa.AsDouble() * 0.092903, 3);
                CompoundStructure fcs = flOut.FloorType != null ? flOut.FloorType.GetCompoundStructure() : null;
                if (fcs != null) actualThickMm = Math.Round(RevitHelpers.ToMM(fcs.GetWidth()), 2);
            }
            bool thickVerified = !thicknessOpt.HasValue || Math.Abs(actualThickMm - thicknessOpt.Value) <= 2.0;

            return new Dictionary<string, object>
            {
                { "ok", txStatus == TransactionStatus.Committed && pre.Errors.Count == 0 && flOut != null && thickVerified },
                { "tx_status", txStatus.ToString() },
                { "batch_id", batchId },
                { "floor_id", flOut != null ? newId.IntegerValue : -1 },
                { "replaced_floor_id", replaceFloorId > 0 ? (object)replaceFloorId : null },
                { "opening_ids", openingIds },
                { "floor_type", flOut != null && flOut.FloorType != null ? flOut.FloorType.Name : ft.Name },
                { "actual_thickness_mm", actualThickMm },
                { "level", lv.Name },
                { "z_range_mm", zRangeMm },
                { "area_m2", areaM2 },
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
            if (allRt.Count == 0) return new Dictionary<string, object> { { "ok", false }, { "error", "No RoofType found in document." } };
            RoofType rt;
            if (!string.IsNullOrEmpty(rtName))
            {
                rt = allRt.FirstOrDefault(x => string.Equals(x.Name, rtName, StringComparison.OrdinalIgnoreCase))
                    ?? allRt.FirstOrDefault(x => x.Name.IndexOf(rtName, StringComparison.OrdinalIgnoreCase) >= 0);
                if (rt == null)
                {
                    return new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "error", "RoofType not found: " + rtName },
                        { "available_roof_types", allRt.Select(x => x.Name).ToList() }
                    };
                }
            }
            else
            {
                rt = allRt.FirstOrDefault(x => x.FamilyName.Contains("基本") || x.FamilyName.Contains("Basic")) ?? allRt.First();
            }

            BridgeFailurePreprocessor pre;
            ElementId newId = ElementId.InvalidElementId;
            double minZ = 0, maxZ = 0;
            TransactionStatus txStatus = TransactionStatus.Uninitialized;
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
                txStatus = tx.Commit();
            }

            bool exists = (txStatus == TransactionStatus.Committed && newId != ElementId.InvalidElementId && doc.GetElement(newId) != null);
            return new Dictionary<string, object>
            {
                { "ok", exists && pre.Errors.Count == 0 },
                { "tx_status", txStatus.ToString() },
                { "batch_id", batchId },
                { "roof_id", exists ? newId.IntegerValue : -1 },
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
            bool hasTopAutoOrient = payload.ContainsKey("auto_orient_exterior");
            bool topAutoOrient = GetBool(payload, "auto_orient_exterior", true);
            var allSyms = new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>().ToList();
            var allWalls = new FilteredElementCollector(doc).OfClass(typeof(Wall)).Cast<Wall>().ToList();

            // Precompute building wall centroid for exterior orientation tie-breaking
            double bMinX = 1e9, bMaxX = -1e9, bMinY = 1e9, bMaxY = -1e9;
            foreach (Wall w in allWalls)
            {
                if (w.WallType != null && (w.WallType.Name.Contains("挡土") || w.WallType.Name.Contains("围墙"))) continue;
                BoundingBoxXYZ wbb = w.get_BoundingBox(null);
                if (wbb == null) continue;
                bMinX = Math.Min(bMinX, RevitHelpers.ToMM(wbb.Min.X)); bMaxX = Math.Max(bMaxX, RevitHelpers.ToMM(wbb.Max.X));
                bMinY = Math.Min(bMinY, RevitHelpers.ToMM(wbb.Min.Y)); bMaxY = Math.Max(bMaxY, RevitHelpers.ToMM(wbb.Max.Y));
            }
            double bMidX = bMinX < bMaxX ? 0.5 * (bMinX + bMaxX) : 0.0;
            double bMidY = bMinY < bMaxY ? 0.5 * (bMinY + bMaxY) : 0.0;

            var createdIds = new List<ElementId>();
            var placed = new List<object>();

            BridgeFailurePreprocessor pre;
            TransactionStatus txStatusOp = TransactionStatus.Uninitialized;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Place Openings Batch", out pre))
            {
                foreach (var it in items)
                {
                    int symIdInt = GetInt(it, "symbol_id", -1);
                    string symName = GetString(it, "symbol_name", null);
                    string famName = GetString(it, "family_name", null);
                    FamilySymbol sym = null;
                    if (symIdInt > 0)
                    {
                        sym = doc.GetElement(new ElementId(symIdInt)) as FamilySymbol;
                    }
                    else
                    {
                        // Exact match first (prevents "C1" matching "C10"), then case-insensitive substring fallback
                        sym = allSyms.FirstOrDefault(s =>
                            (string.IsNullOrEmpty(famName) || string.Equals(s.FamilyName, famName, StringComparison.OrdinalIgnoreCase)) &&
                            (string.IsNullOrEmpty(symName) || string.Equals(s.Name, symName, StringComparison.OrdinalIgnoreCase)));
                        if (sym == null)
                        {
                            sym = allSyms.FirstOrDefault(s =>
                                (string.IsNullOrEmpty(famName) || s.FamilyName.IndexOf(famName, StringComparison.OrdinalIgnoreCase) >= 0) &&
                                (string.IsNullOrEmpty(symName) || s.Name.IndexOf(symName, StringComparison.OrdinalIgnoreCase) >= 0));
                        }
                    }
                    if (sym == null) throw new Exception("Opening symbol not found: " + (famName ?? "") + "/" + (symName ?? symIdInt.ToString()));
                    string typeMark = GetString(it, "type_mark", null);
                    string instMark = GetString(it, "mark", null);
                    if (!string.IsNullOrEmpty(typeMark))
                    {
                        Parameter tmP = sym.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK);
                        string curTm = tmP != null ? (tmP.AsString() ?? "") : "";
                        if (!string.IsNullOrEmpty(curTm) && !string.Equals(curTm, typeMark, StringComparison.OrdinalIgnoreCase))
                        {
                            string dupName = sym.Name + "_" + typeMark;
                            sym = RevitHelpers.DupOrGet(doc, sym.Id.IntegerValue, dupName) ?? sym;
                            tmP = sym.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK);
                        }
                        if (tmP != null && !tmP.IsReadOnly) try { tmP.Set(typeMark); } catch { }
                    }
                    if (!sym.IsActive)
                    {
                        sym.Activate();
                        doc.Regenerate();
                    }

                    string lvName = GetString(it, "level", defLvName);
                    Level lv = RevitHelpers.GetLevel(doc, lvName);
                    if (lv == null) throw new Exception("Level not found: " + lvName);

                    int wallIdInt = GetInt(it, "wall_id", -1);
                    bool hasXY = it.ContainsKey("x_mm") && it["x_mm"] != null && it.ContainsKey("y_mm") && it["y_mm"] != null;
                    double xMm = GetDouble(it, "x_mm", 0.0);
                    double yMm = GetDouble(it, "y_mm", 0.0);
                    double? alongMm = GetNullableDouble(it, "offset_along_wall_mm");
                    double? sillMm = GetNullableDouble(it, "sill_height_mm");
                    bool flipFacing = GetBool(it, "flip_facing", false);
                    bool flipHand = GetBool(it, "flip_hand", false);
                    double[] extDir = GetDoubleArray(it, "exterior_dir");
                    bool isWindow = sym.Category != null && sym.Category.Id.IntegerValue == (int)BuiltInCategory.OST_Windows;
                    bool hasItemAuto = it.ContainsKey("auto_orient_exterior");
                    bool autoOrient = hasItemAuto ? GetBool(it, "auto_orient_exterior", true)
                        : (extDir.Length >= 2 ? true : (!flipFacing && (hasTopAutoOrient ? topAutoOrient : isWindow)));

                    Wall hostWall = wallIdInt > 0 ? doc.GetElement(new ElementId(wallIdInt)) as Wall : null;
                    XYZ placePt = RevitHelpers.PT(xMm, yMm, 0);

                    if (hostWall != null)
                    {
                        LocationCurve lc = hostWall.Location as LocationCurve;
                        if (lc != null)
                        {
                            if (alongMm.HasValue)
                            {
                                double len = lc.Curve.Length;
                                double norm = Math.Max(0.01, Math.Min(0.99, RevitHelpers.MM(alongMm.Value) / Math.Max(0.01, len)));
                                placePt = lc.Curve.Evaluate(norm, true);
                            }
                            else if (hasXY)
                            {
                                IntersectionResult ir = lc.Curve.Project(new XYZ(placePt.X, placePt.Y, lc.Curve.GetEndPoint(0).Z));
                                if (ir != null) placePt = ir.XYZPoint;
                            }
                            else
                            {
                                placePt = lc.Curve.Evaluate(0.5, true);
                            }
                        }
                    }
                    else
                    {
                        // v5.0.1 Fix #1: NEVER mutate queryPt inside loop; skip Curtain Walls & prefer full-height Basic Walls (>=1500mm)!
                        XYZ queryPt = placePt;
                        XYZ bestPt = placePt;
                        double bestDist = 1e9;
                        Wall fallbackWall = null;
                        XYZ fallbackPt = placePt;
                        double fallbackDist = 1e9;
                        foreach (Wall w in allWalls)
                        {
                            if (w.LevelId != lv.Id) continue;
                            if (w.WallType == null || w.WallType.Kind == WallKind.Curtain) continue;
                            LocationCurve lc = w.Location as LocationCurve;
                            if (lc == null) continue;
                            IntersectionResult ir = lc.Curve.Project(new XYZ(queryPt.X, queryPt.Y, lc.Curve.GetEndPoint(0).Z));
                            if (ir == null) continue;
                            BoundingBoxXYZ wbb = w.get_BoundingBox(null);
                            double wH = (wbb != null) ? RevitHelpers.ToMM(wbb.Max.Z - wbb.Min.Z) : 3000.0;
                            if (wH >= 1500.0)
                            {
                                if (ir.Distance < bestDist)
                                {
                                    bestDist = ir.Distance;
                                    hostWall = w;
                                    bestPt = ir.XYZPoint;
                                }
                            }
                            else if (ir.Distance < fallbackDist)
                            {
                                fallbackDist = ir.Distance;
                                fallbackWall = w;
                                fallbackPt = ir.XYZPoint;
                            }
                        }
                        if (hostWall != null) placePt = bestPt;
                        else if (fallbackWall != null) { hostWall = fallbackWall; placePt = fallbackPt; }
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

                    // v3.2 Automatic 3D Protrusion & Exterior Orientation Guardrail (fixes inverted C5 bay windows!)
                    bool autoFlipped = false;
                    double protrusionOutMm = 0.0;
                    if (autoOrient)
                    {
                        doc.Regenerate();
                        double ox = 0, oy = 0;
                        bool clearExt = false;
                        bool haveOut = false;
                        if (extDir.Length >= 2)
                        {
                            double elen = Hypot2D(extDir[0], extDir[1]);
                            if (elen > 1e-6) { ox = extDir[0] / elen; oy = extDir[1] / elen; clearExt = true; haveOut = true; }
                        }
                        else
                        {
                            haveOut = TryGetWallExteriorNormal2D(hostWall, RevitHelpers.ToMM(placePt.X), RevitHelpers.ToMM(placePt.Y), allWalls, bMidX, bMidY, out ox, out oy, out clearExt);
                        }
                        if (haveOut && (clearExt || extDir.Length >= 2))
                        {
                            double wx = RevitHelpers.ToMM(placePt.X), wy = RevitHelpers.ToMM(placePt.Y);
                            LocationCurve hlc = hostWall.Location as LocationCurve;
                            if (hlc != null)
                            {
                                IntersectionResult hir = hlc.Curve.Project(new XYZ(placePt.X, placePt.Y, hlc.Curve.GetEndPoint(0).Z));
                                if (hir != null) { wx = RevitHelpers.ToMM(hir.XYZPoint.X); wy = RevitHelpers.ToMM(hir.XYZPoint.Y); }
                            }
                            var sbb = RevitHelpers.SolidBBoxMM(fi);
                            bool flippedBySolid = false;
                            if (sbb != null && sbb.ContainsKey("min") && sbb.ContainsKey("max"))
                            {
                                double[] mn = (double[])sbb["min"];
                                double[] mx = (double[])sbb["max"];
                                double smx = 0.5 * (mn[0] + mx[0]), smy = 0.5 * (mn[1] + mx[1]);
                                protrusionOutMm = (smx - wx) * ox + (smy - wy) * oy;
                                if (protrusionOutMm < -35.0)
                                {
                                    try { fi.flipFacing(); doc.Regenerate(); autoFlipped = true; flippedBySolid = true; } catch { }
                                    var sbb2 = RevitHelpers.SolidBBoxMM(fi);
                                    if (sbb2 != null && sbb2.ContainsKey("min") && sbb2.ContainsKey("max"))
                                    {
                                        double[] mn2 = (double[])sbb2["min"];
                                        double[] mx2 = (double[])sbb2["max"];
                                        protrusionOutMm = (0.5 * (mn2[0] + mx2[0]) - wx) * ox + (0.5 * (mn2[1] + mx2[1]) - wy) * oy;
                                    }
                                }
                            }
                            if (!flippedBySolid && Math.Abs(protrusionOutMm) <= 35.0 && fi.FacingOrientation != null)
                            {
                                if (fi.FacingOrientation.X * ox + fi.FacingOrientation.Y * oy < -0.1)
                                {
                                    try { fi.flipFacing(); doc.Regenerate(); autoFlipped = true; } catch { }
                                }
                            }
                        }
                    }

                    if (!string.IsNullOrEmpty(instMark))
                    {
                        Parameter mkP = fi.get_Parameter(BuiltInParameter.ALL_MODEL_MARK);
                        if (mkP != null && !mkP.IsReadOnly) try { mkP.Set(instMark); } catch { }
                    }

                    createdIds.Add(fi.Id);
                    placed.Add(new Dictionary<string, object>
                    {
                        { "id", fi.Id.IntegerValue },
                        { "symbol", sym.FamilyName + " :: " + sym.Name },
                        { "type_mark", typeMark },
                        { "host_wall_id", hostWall.Id.IntegerValue },
                        { "auto_flipped_exterior", autoFlipped },
                        { "protrusion_outward_mm", Math.Round(protrusionOutMm, 1) },
                        { "facing", fi.FacingOrientation != null ? new double[] { Math.Round(fi.FacingOrientation.X, 2), Math.Round(fi.FacingOrientation.Y, 2) } : null }
                    });
                }

                TagBatch(doc, createdIds, batchId);
                doc.Regenerate();
                txStatusOp = tx.Commit();
            }

            bool committedOp = (txStatusOp == TransactionStatus.Committed);
            var aliveIds = committedOp ? createdIds.Where(id => doc.GetElement(id) != null).ToList() : new List<ElementId>();
            return new Dictionary<string, object>
            {
                { "ok", committedOp && pre.Errors.Count == 0 && aliveIds.Count == createdIds.Count && aliveIds.Count > 0 },
                { "tx_status", txStatusOp.ToString() },
                { "batch_id", batchId },
                { "placed_count", aliveIds.Count },
                { "openings", placed },
                { "warnings", pre.Warnings },
                { "failure_errors", pre.Errors }
            };
        }

        private Dictionary<string, object> HandleCreateStair(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };
            string batchId = MakeBatchId(payload, "stair");
            string mode = (GetString(payload, "mode", "straight") ?? "straight").Trim().ToLowerInvariant();
            string baseLvName = GetString(payload, "base_level", "F1");
            string topLvName = GetString(payload, "top_level", "F2");
            double widthMm = GetDouble(payload, "width_mm", 1200.0);
            int risers = GetInt(payload, "risers", 20);
            double treadMm = GetDouble(payload, "tread_mm", 280.0);

            if (widthMm < 500.0 || widthMm > 10000.0)
                return new Dictionary<string, object> { { "ok", false }, { "error", "width_mm must be between 500 and 10000mm." } };
            if (risers < 2 || risers > 200)
                return new Dictionary<string, object> { { "ok", false }, { "error", "risers must be between 2 and 200." } };
            if (treadMm < 150.0 || treadMm > 1000.0)
                return new Dictionary<string, object> { { "ok", false }, { "error", "tread_mm must be between 150 and 1000mm." } };
            bool isTwoFlight = (mode == "u_shaped" || mode == "l_shaped");
            if (isTwoFlight && risers < 4)
                return new Dictionary<string, object> { { "ok", false }, { "error", string.Format("mode='{0}' requires risers >= 4 (at least 2 risers per flight); use mode='straight' for fewer risers.", mode) } };

            Level lvBase = RevitHelpers.GetLevel(doc, baseLvName);
            Level lvTop = RevitHelpers.GetLevel(doc, topLvName);
            if (lvBase == null || lvTop == null)
                return new Dictionary<string, object> { { "ok", false }, { "error", "Base or top level not found." } };
            if (lvTop.Elevation <= lvBase.Elevation + RevitHelpers.MM(200.0))
                return new Dictionary<string, object> { { "ok", false }, { "error", string.Format("top_level '{0}' ({1:F0}mm) must be higher than base_level '{2}' ({3:F0}mm).", lvTop.Name, RevitHelpers.ToMM(lvTop.Elevation), lvBase.Name, RevitHelpers.ToMM(lvBase.Elevation)) } };

            ElementId stairId = ElementId.InvalidElementId;
            var preStair = new BridgeFailurePreprocessor();
            var landingErrors = new List<string>();
            TransactionStatus runTxStatus = TransactionStatus.Uninitialized;
            bool sesCommitted = false;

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
                    if (mode == "spiral")
                    {
                        double[] c = GetDoubleArray(payload, "center_mm");
                        if (c.Length < 2) throw new Exception("Spiral stair requires center_mm=[cx,cy] in mm.");
                        double radMm = GetDouble(payload, "radius_mm", 1200.0);
                        double startDeg = GetDouble(payload, "start_deg", 0.0);
                        double sweepDeg = GetDouble(payload, "sweep_deg", 180.0);
                        bool cw = GetBool(payload, "clockwise", false);
                        if (radMm <= widthMm * 0.5) throw new Exception("Spiral radius_mm must exceed width_mm/2.");
                        StairsRun run = StairsRun.CreateSpiralRun(doc, stairId,
                            new XYZ(RevitHelpers.MM(c[0]), RevitHelpers.MM(c[1]), lvBase.Elevation),
                            RevitHelpers.MM(radMm),
                            startDeg * Math.PI / 180.0,
                            sweepDeg * Math.PI / 180.0,
                            cw, StairsRunJustification.Center);
                        run.ActualRunWidth = RevitHelpers.MM(widthMm);
                    }
                    else if (isTwoFlight)
                    {
                        // Native two-flight U-shaped (180°) or L-shaped (90°) staircase with verified landing depth!
                        double[] p0 = GetDoubleArray(payload, "p0");
                        if (p0.Length < 2) throw new Exception("u_shaped / l_shaped stair requires p0=[x,y] in mm.");
                        double[] dir = GetDoubleArray(payload, "direction");
                        double dx = dir.Length >= 2 ? dir[0] : 1.0, dy = dir.Length >= 2 ? dir[1] : 0.0;
                        double dLen = Math.Sqrt(dx * dx + dy * dy);
                        if (dLen < 1e-6) { dx = 1.0; dy = 0.0; dLen = 1.0; }
                        dx /= dLen; dy /= dLen;
                        string turn = (GetString(payload, "turn", "left") ?? "left").Trim().ToLowerInvariant();
                        double sign = turn.StartsWith("r") ? -1.0 : 1.0;
                        double px = -dy * sign, py = dx * sign; // perpendicular turn direction

                        double gapMm = Math.Max(50.0, GetDouble(payload, "flight_gap_mm", 200.0));
                        double landDepthMm = Math.Max(widthMm, GetDouble(payload, "landing_depth_mm", Math.Max(widthMm, 1200.0)));
                        int r1 = risers / 2;
                        int r2 = risers - r1; // r1 + r2 == risers, both >= 2
                        double len1Mm = Math.Max(600.0, (r1 - 1) * treadMm);
                        double len2Mm = Math.Max(600.0, (r2 - 1) * treadMm);
                        double midElevFt = lvBase.Elevation + (lvTop.Elevation - lvBase.Elevation) * ((double)r1 / risers);

                        XYZ f1Start = new XYZ(RevitHelpers.MM(p0[0]), RevitHelpers.MM(p0[1]), lvBase.Elevation);
                        XYZ f1End = new XYZ(RevitHelpers.MM(p0[0] + dx * len1Mm), RevitHelpers.MM(p0[1] + dy * len1Mm), lvBase.Elevation);
                        StairsRun run1 = StairsRun.CreateStraightRun(doc, stairId, Line.CreateBound(f1Start, f1End), StairsRunJustification.Center);
                        run1.ActualRunWidth = RevitHelpers.MM(widthMm);

                        XYZ f2Start, f2End;
                        CurveLoop landLoop = new CurveLoop();
                        if (mode == "u_shaped")
                        {
                            double latShiftMm = widthMm + gapMm;
                            // Reserve full landDepthMm beyond f1End along +dir; flight 2 returns from the same landing edge
                            double s2x = p0[0] + dx * len1Mm + px * latShiftMm;
                            double s2y = p0[1] + dy * len1Mm + py * latShiftMm;
                            f2Start = new XYZ(RevitHelpers.MM(s2x), RevitHelpers.MM(s2y), midElevFt);
                            f2End = new XYZ(RevitHelpers.MM(s2x - dx * len2Mm), RevitHelpers.MM(s2y - dy * len2Mm), midElevFt);

                            double halfW = widthMm * 0.5;
                            XYZ c0 = RevitHelpers.PT(p0[0] + dx * len1Mm - px * halfW, p0[1] + dy * len1Mm - py * halfW, 0);
                            XYZ c1 = RevitHelpers.PT(p0[0] + dx * (len1Mm + landDepthMm) - px * halfW, p0[1] + dy * (len1Mm + landDepthMm) - py * halfW, 0);
                            XYZ c2 = RevitHelpers.PT(p0[0] + dx * (len1Mm + landDepthMm) + px * (latShiftMm + halfW), p0[1] + dy * (len1Mm + landDepthMm) + py * (latShiftMm + halfW), 0);
                            XYZ c3 = RevitHelpers.PT(p0[0] + dx * len1Mm + px * (latShiftMm + halfW), p0[1] + dy * len1Mm + py * (latShiftMm + halfW), 0);
                            landLoop.Append(Line.CreateBound(c0, c1));
                            landLoop.Append(Line.CreateBound(c1, c2));
                            landLoop.Append(Line.CreateBound(c2, c3));
                            landLoop.Append(Line.CreateBound(c3, c0));
                        }
                        else
                        {
                            // L-shaped: square/rectangular corner landing [len1 .. len1+landDepth] x [-width/2 .. +width/2];
                            // Flight 2 starts flush on the perpendicular landing edge at perp = +width/2 (zero arbitrary gap!)
                            double halfW = widthMm * 0.5;
                            double s2x = p0[0] + dx * (len1Mm + 0.5 * landDepthMm) + px * halfW;
                            double s2y = p0[1] + dy * (len1Mm + 0.5 * landDepthMm) + py * halfW;
                            f2Start = new XYZ(RevitHelpers.MM(s2x), RevitHelpers.MM(s2y), midElevFt);
                            f2End = new XYZ(RevitHelpers.MM(s2x + px * len2Mm), RevitHelpers.MM(s2y + py * len2Mm), midElevFt);

                            XYZ c0 = RevitHelpers.PT(p0[0] + dx * len1Mm - px * halfW, p0[1] + dy * len1Mm - py * halfW, 0);
                            XYZ c1 = RevitHelpers.PT(p0[0] + dx * (len1Mm + landDepthMm) - px * halfW, p0[1] + dy * (len1Mm + landDepthMm) - py * halfW, 0);
                            XYZ c2 = RevitHelpers.PT(p0[0] + dx * (len1Mm + landDepthMm) + px * halfW, p0[1] + dy * (len1Mm + landDepthMm) + py * halfW, 0);
                            XYZ c3 = RevitHelpers.PT(p0[0] + dx * len1Mm + px * halfW, p0[1] + dy * len1Mm + py * halfW, 0);
                            landLoop.Append(Line.CreateBound(c0, c1));
                            landLoop.Append(Line.CreateBound(c1, c2));
                            landLoop.Append(Line.CreateBound(c2, c3));
                            landLoop.Append(Line.CreateBound(c3, c0));
                        }
                        StairsRun run2 = StairsRun.CreateStraightRun(doc, stairId, Line.CreateBound(f2Start, f2End), StairsRunJustification.Center);
                        run2.ActualRunWidth = RevitHelpers.MM(widthMm);
                        run2.BaseElevation = midElevFt;

                        // Create sketched landing honoring landing_depth_mm; fall back to CreateAutomaticLanding and surface errors!
                        bool landingCreated = false;
                        try
                        {
                            StairsLanding sl = StairsLanding.CreateSketchedLanding(doc, stairId, landLoop, midElevFt);
                            if (sl != null) landingCreated = true;
                        }
                        catch (Exception exSk)
                        {
                            landingErrors.Add("CreateSketchedLanding failed: " + exSk.Message);
                        }
                        if (!landingCreated)
                        {
                            try
                            {
                                IList<ElementId> autoLands = StairsLanding.CreateAutomaticLanding(doc, run1.Id, run2.Id);
                                if (autoLands != null && autoLands.Count > 0) landingCreated = true;
                                else landingErrors.Add("CreateAutomaticLanding returned 0 landings.");
                            }
                            catch (Exception exAuto)
                            {
                                landingErrors.Add("CreateAutomaticLanding failed: " + exAuto.Message);
                            }
                        }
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
                    runTxStatus = tx.Commit();
                }
                if (runTxStatus == TransactionStatus.Committed)
                {
                    ses.Commit(preStair);
                    sesCommitted = (stairId != null && stairId != ElementId.InvalidElementId && doc.GetElement(stairId) is Stairs);
                }
                else
                {
                    ses.Cancel();
                }
            }

            if (sesCommitted && stairId != ElementId.InvalidElementId)
            {
                BridgeFailurePreprocessor preTag;
                using (var tx = RevitHelpers.StartSafeTx(doc, "Tag Stair Batch", out preTag))
                {
                    TagBatch(doc, new[] { stairId }, batchId);
                    doc.Regenerate();
                    tx.Commit();
                }
            }

            Dictionary<string, object> bboxOut = null;
            int actualRisers = 0;
            int actualRuns = 0;
            int actualLandings = 0;
            Stairs stFinal = (sesCommitted && stairId != ElementId.InvalidElementId) ? doc.GetElement(stairId) as Stairs : null;
            if (stFinal != null)
            {
                actualRisers = stFinal.ActualRisersNumber;
                actualRuns = stFinal.GetStairsRuns() != null ? stFinal.GetStairsRuns().Count : 0;
                actualLandings = stFinal.GetStairsLandings() != null ? stFinal.GetStairsLandings().Count : 0;
                BoundingBoxXYZ sbb = stFinal.get_BoundingBox(null);
                if (sbb != null)
                {
                    bboxOut = new Dictionary<string, object>
                    {
                        { "min_mm", new double[] { RevitHelpers.ToMM(sbb.Min.X), RevitHelpers.ToMM(sbb.Min.Y), RevitHelpers.ToMM(sbb.Min.Z) } },
                        { "max_mm", new double[] { RevitHelpers.ToMM(sbb.Max.X), RevitHelpers.ToMM(sbb.Max.Y), RevitHelpers.ToMM(sbb.Max.Z) } },
                        { "size_mm", new double[] { RevitHelpers.ToMM(sbb.Max.X - sbb.Min.X), RevitHelpers.ToMM(sbb.Max.Y - sbb.Min.Y), RevitHelpers.ToMM(sbb.Max.Z - sbb.Min.Z) } }
                    };
                }
            }

            bool landingOk = !isTwoFlight || (actualLandings >= 1 && actualRuns >= 2);
            var allErrors = new List<string>(preStair.Errors);
            if (!landingOk) allErrors.AddRange(landingErrors);
            if (stFinal == null) allErrors.Add("Stair element was not committed to document.");
            else if (actualRisers <= 0) allErrors.Add("Committed stair has 0 actual risers.");

            return new Dictionary<string, object>
            {
                { "ok", sesCommitted && runTxStatus == TransactionStatus.Committed && stFinal != null && actualRisers > 0 && landingOk && allErrors.Count == 0 },
                { "batch_id", batchId },
                { "stair_id", stFinal != null ? stairId.IntegerValue : -1 },
                { "mode", mode },
                { "requested_risers", risers },
                { "actual_risers", actualRisers },
                { "actual_runs", actualRuns },
                { "actual_landings", actualLandings },
                { "bbox_mm", bboxOut },
                { "warnings", preStair.Warnings },
                { "failure_errors", allErrors }
            };
        }

        // =====================================================================
        // B2. v3.1 ANTI-FOOL SITE & ENTRANCE BUILDING BLOCKS
        //     (Solid Grounded Steps + Real OST_Planting 3D Trees)
        // =====================================================================
        private Dictionary<string, object> HandleCreateSteps(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };
            double[] orig = GetDoubleArray(payload, "origin_mm");
            if (orig.Length < 2) return new Dictionary<string, object> { { "ok", false }, { "error", "origin_mm [x, y] is required (center of top edge against doorway/porch)." } };

            string batchId = MakeBatchId(payload, "steps");
            double[] dir = GetDoubleArray(payload, "direction");
            double dx = dir.Length >= 2 ? dir[0] : 0.0;
            double dy = dir.Length >= 2 ? dir[1] : -1.0;
            double dlen = Hypot2D(dx, dy);
            if (dlen < 1e-6) { dx = 0.0; dy = -1.0; dlen = 1.0; }
            double ux = dx / dlen, uy = dy / dlen;
            double rx = -uy, ry = ux;

            double widthMm = GetDouble(payload, "width_mm", 1800.0);
            double topZ = GetDouble(payload, "top_z_mm", 0.0);
            double botZ = GetDouble(payload, "bottom_z_mm", -450.0);
            int stepCount = Math.Max(1, GetInt(payload, "step_count", 3));
            double treadMm = Math.Max(150.0, GetDouble(payload, "tread_mm", 300.0));
            double topLandingMm = GetDouble(payload, "top_landing_mm", treadMm);
            if (topLandingMm < 150.0) topLandingMm = treadMm;
            string lvName = GetString(payload, "level", "1F");
            string matName = GetString(payload, "material_name", "室外台阶石材");
            double[] rgb = GetDoubleArray(payload, "rgb");
            byte r = rgb.Length >= 3 ? (byte)rgb[0] : (byte)176;
            byte g = rgb.Length >= 3 ? (byte)rgb[1] : (byte)173;
            byte b = rgb.Length >= 3 ? (byte)rgb[2] : (byte)166;

            if (topZ <= botZ + 20.0)
                return new Dictionary<string, object> { { "ok", false }, { "error", "top_z_mm must be greater than bottom_z_mm by at least 20mm." } };

            Level lv = RevitHelpers.GetLevel(doc, lvName)
                ?? new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => Math.Abs(RevitHelpers.ToMM(l.Elevation) - topZ)).FirstOrDefault();
            if (lv == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No Level found in document." } };
            double lvElevMm = RevitHelpers.ToMM(lv.Elevation);

            var allFt = new FilteredElementCollector(doc).OfClass(typeof(FloorType)).Cast<FloorType>()
                .Where(f => !f.IsFoundationSlab && f.GetCompoundStructure() != null).ToList();
            FloorType baseFt = allFt.FirstOrDefault();
            if (baseFt == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No compound FloorType available." } };

            double stepH = (topZ - botZ) / stepCount;
            double halfW = widthMm * 0.5;
            var createdIds = new List<ElementId>();
            var tiersOut = new List<object>();

            BridgeFailurePreprocessor pre;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Create Solid Grounded Entrance Steps", out pre))
            {
                Material mat = GetOrCreateMaterial(doc, matName, r, g, b);
                double curD = 0.0;
                for (int i = 0; i < stepCount; i++)
                {
                    double depth = (i == 0) ? topLandingMm : treadMm;
                    double d0 = curD;
                    double d1 = curD + depth;
                    curD = d1;

                    double tierTop = topZ - i * stepH;
                    double tierThick = Math.Max(50.0, tierTop - botZ); // Grounded ALL THE WAY down to bottom_z_mm!
                    string ftName = string.Format("室外踏步_{0}mm", Math.Round(tierThick));

                    FloorType tierFt = new FilteredElementCollector(doc).OfClass(typeof(FloorType)).Cast<FloorType>()
                        .FirstOrDefault(x => x.Name == ftName);
                    if (tierFt == null)
                    {
                        tierFt = baseFt.Duplicate(ftName) as FloorType;
                        // v5.0.1 Fix #3: Edit duplicated FloorType's CompoundStructure in-place (avoids EndCapCondition mismatch on fresh templates!)
                        CompoundStructure cs = tierFt.GetCompoundStructure();
                        if (cs != null && cs.LayerCount > 0)
                        {
                            cs.SetLayerWidth(0, RevitHelpers.MM(tierThick));
                            cs.SetMaterialId(0, mat.Id);
                            for (int li = cs.LayerCount - 1; li >= 1; li--) cs.DeleteLayer(li);
                            tierFt.SetCompoundStructure(cs);
                        }
                    }

                    double[,] corners = new double[4, 2]
                    {
                        { orig[0] + d0 * ux - halfW * rx, orig[1] + d0 * uy - halfW * ry },
                        { orig[0] + d1 * ux - halfW * rx, orig[1] + d1 * uy - halfW * ry },
                        { orig[0] + d1 * ux + halfW * rx, orig[1] + d1 * uy + halfW * ry },
                        { orig[0] + d0 * ux + halfW * rx, orig[1] + d0 * uy + halfW * ry }
                    };
                    CurveArray ca = new CurveArray();
                    for (int k = 0; k < 4; k++)
                    {
                        int nk = (k + 1) % 4;
                        ca.Append(Line.CreateBound(RevitHelpers.PT(corners[k, 0], corners[k, 1], 0), RevitHelpers.PT(corners[nk, 0], corners[nk, 1], 0)));
                    }
                    Floor fl = doc.Create.NewFloor(ca, tierFt, lv, false);
                    Parameter op = fl.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM);
                    if (op != null && !op.IsReadOnly) op.Set(RevitHelpers.MM(tierTop - lvElevMm));
                    createdIds.Add(fl.Id);
                    tiersOut.Add(new Dictionary<string, object>
                    {
                        { "id", fl.Id.IntegerValue },
                        { "tier", i + 1 },
                        { "top_z_mm", Math.Round(tierTop, 1) },
                        { "bottom_z_mm", Math.Round(botZ, 1) },
                        { "solid_thickness_mm", Math.Round(tierThick, 1) }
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
                { "step_count", createdIds.Count },
                { "riser_height_mm", Math.Round(stepH, 1) },
                { "grounded_to_z_mm", botZ },
                { "tiers", tiersOut },
                { "warnings", pre.Warnings },
                { "failure_errors", pre.Errors }
            };
        }

        private static string EnsureSculptedTreeRfa(UIApplication uiapp, string rftPath, double heightMm, double crownRadiusMm)
        {
            if (string.IsNullOrEmpty(rftPath) || !File.Exists(rftPath)) return null;
            string outDir = Path.Combine(Path.GetTempPath(), "Revit2018Bridge_Trees");
            Directory.CreateDirectory(outDir);
            string famBase = string.Format("园林乔木_3D_H{0}_R{1}", Math.Round(heightMm), Math.Round(crownRadiusMm));
            string rfaPath = Path.Combine(outDir, famBase + ".rfa");
            if (File.Exists(rfaPath)) return rfaPath;

            Document fdoc = uiapp.Application.NewFamilyDocument(rftPath);
            try
            {
                using (Transaction tx = new Transaction(fdoc, "Build 3D Sculpted Tree Family"))
                {
                    tx.Start();
                    Material matTrunk = GetOrCreateMaterial(fdoc, "乔木树干", 112, 78, 52);
                    Material matLeaf = GetOrCreateMaterial(fdoc, "乔木绿叶", 74, 140, 62);
                    SketchPlane sp = SketchPlane.Create(fdoc, Plane.CreateByNormalAndOrigin(XYZ.BasisY, XYZ.Zero));
                    Line axis = Line.CreateBound(new XYZ(0, 0, 0), new XYZ(0, 0, RevitHelpers.MM(heightMm)));

                    double trunkR = Math.Max(90.0, crownRadiusMm * 0.11);
                    double trunkH = heightMm * 0.42;
                    CurveArrArray trunkProf = new CurveArrArray();
                    CurveArray tLoop = new CurveArray();
                    XYZ t0 = RevitHelpers.PT(0, 0, 0);
                    XYZ t1 = RevitHelpers.PT(trunkR, 0, 0);
                    XYZ t2 = RevitHelpers.PT(trunkR * 0.85, 0, trunkH);
                    XYZ t3 = RevitHelpers.PT(0, 0, trunkH);
                    tLoop.Append(Line.CreateBound(t0, t1));
                    tLoop.Append(Line.CreateBound(t1, t2));
                    tLoop.Append(Line.CreateBound(t2, t3));
                    tLoop.Append(Line.CreateBound(t3, t0));
                    trunkProf.Append(tLoop);
                    Revolution revTrunk = fdoc.FamilyCreate.NewRevolution(true, trunkProf, sp, axis, 0.0, 2.0 * Math.PI);
                    Parameter mp1 = revTrunk.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM);
                    if (mp1 != null && !mp1.IsReadOnly) mp1.Set(matTrunk.Id);

                    double zBase = heightMm * 0.30;
                    double cH = heightMm - zBase;
                    XYZ[] cPts = new XYZ[]
                    {
                        RevitHelpers.PT(0, 0, zBase),
                        RevitHelpers.PT(crownRadiusMm * 0.88, 0, zBase + cH * 0.08),
                        RevitHelpers.PT(crownRadiusMm * 1.00, 0, zBase + cH * 0.25),
                        RevitHelpers.PT(crownRadiusMm * 0.72, 0, zBase + cH * 0.42),
                        RevitHelpers.PT(crownRadiusMm * 0.84, 0, zBase + cH * 0.56),
                        RevitHelpers.PT(crownRadiusMm * 0.55, 0, zBase + cH * 0.74),
                        RevitHelpers.PT(crownRadiusMm * 0.45, 0, zBase + cH * 0.86),
                        RevitHelpers.PT(0, 0, heightMm)
                    };
                    CurveArrArray canopyProf = new CurveArrArray();
                    CurveArray cLoop = new CurveArray();
                    for (int i = 0; i < cPts.Length; i++)
                    {
                        cLoop.Append(Line.CreateBound(cPts[i], cPts[(i + 1) % cPts.Length]));
                    }
                    canopyProf.Append(cLoop);
                    Revolution revCanopy = fdoc.FamilyCreate.NewRevolution(true, canopyProf, sp, axis, 0.0, 2.0 * Math.PI);
                    Parameter mp2 = revCanopy.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM);
                    if (mp2 != null && !mp2.IsReadOnly) mp2.Set(matLeaf.Id);

                    tx.Commit();
                }
                SaveAsOptions sao = new SaveAsOptions();
                sao.OverwriteExistingFile = true;
                fdoc.SaveAs(rfaPath, sao);
            }
            finally
            {
                fdoc.Close(false);
            }
            return rfaPath;
        }

        private Dictionary<string, object> HandlePlaceTrees(UIApplication uiapp, Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };
            var items = GetDictList(payload, "trees");
            if (items.Count == 0) return new Dictionary<string, object> { { "ok", false }, { "error", "trees array is empty." } };

            string batchId = MakeBatchId(payload, "trees");
            string style = GetString(payload, "style", "sculpted_3d");
            string rfaPath = GetString(payload, "rfa_path", null);
            string rftPath = GetString(payload, "rft_path", null);
            string lvName = GetString(payload, "level", null);
            double heightMm = GetDouble(payload, "height_mm", 4500.0);
            double crownMm = GetDouble(payload, "crown_radius_mm", 1400.0);
            double? defaultZMm = GetNullableDouble(payload, "z_mm");

            string loadPath = null;
            if (!string.IsNullOrEmpty(rfaPath) && File.Exists(rfaPath) && string.Equals(style, "rpc", StringComparison.OrdinalIgnoreCase))
            {
                loadPath = rfaPath;
            }
            else if (!string.IsNullOrEmpty(rftPath) && File.Exists(rftPath) && !string.Equals(style, "rpc", StringComparison.OrdinalIgnoreCase))
            {
                try { loadPath = EnsureSculptedTreeRfa(uiapp, rftPath, heightMm, crownMm); } catch { loadPath = null; }
            }
            if (string.IsNullOrEmpty(loadPath) && !string.IsNullOrEmpty(rfaPath) && File.Exists(rfaPath))
            {
                loadPath = rfaPath;
            }

            Level lv = !string.IsNullOrEmpty(lvName) ? RevitHelpers.GetLevel(doc, lvName) : null;
            if (lv == null)
            {
                lv = RevitHelpers.GetLevel(doc, "GL") ?? RevitHelpers.GetLevel(doc, "场地")
                    ?? RevitHelpers.GetLevel(doc, "室外地坪") ?? RevitHelpers.GetLevel(doc, "1F") ?? RevitHelpers.GetLevel(doc, "F1")
                    ?? new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.Elevation).FirstOrDefault();
            }
            if (lv == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No Level found in document." } };

            // Determine default ground Z from topography if present and z_mm not specified
            double fallbackZ = RevitHelpers.ToMM(lv.Elevation);
            if (defaultZMm.HasValue)
            {
                fallbackZ = defaultZMm.Value;
            }
            else
            {
                TopographySurface topo = new FilteredElementCollector(doc).OfClass(typeof(TopographySurface)).Cast<TopographySurface>().FirstOrDefault();
                if (topo != null)
                {
                    BoundingBoxXYZ tbb = topo.get_BoundingBox(null);
                    if (tbb != null) fallbackZ = RevitHelpers.ToMM(tbb.Max.Z);
                }
            }

            FamilySymbol sym = null;
            var createdIds = new List<ElementId>();
            BridgeFailurePreprocessor pre;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Place Real OST_Planting Trees", out pre))
            {
                if (!string.IsNullOrEmpty(loadPath))
                {
                    Family fam = RevitHelpers.SafeLoadFamily(doc, loadPath, null, false);
                    if (fam != null)
                    {
                        foreach (ElementId sid in fam.GetFamilySymbolIds())
                        {
                            sym = doc.GetElement(sid) as FamilySymbol;
                            if (sym != null) break;
                        }
                    }
                }
                if (sym == null)
                {
                    sym = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Planting).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>().FirstOrDefault();
                }
                if (sym == null)
                    return new Dictionary<string, object> { { "ok", false }, { "error", "No OST_Planting tree family found or generated. Pass a valid rfa_path to a Revit tree .rfa (NEVER fake trees with DirectShape GenericModel!)." } };

                if (!sym.IsActive) sym.Activate();

                int idx = 0;
                foreach (var it in items)
                {
                    double xMm = GetDouble(it, "x_mm", 0.0);
                    double yMm = GetDouble(it, "y_mm", 0.0);
                    double? zItem = GetNullableDouble(it, "z_mm");
                    double zMm = zItem.HasValue ? zItem.Value : fallbackZ;
                    double rotDeg = GetDouble(it, "rotate_deg", (idx * 47) % 360);

                    XYZ pt = new XYZ(RevitHelpers.MM(xMm), RevitHelpers.MM(yMm), RevitHelpers.MM(zMm));
                    FamilyInstance fi = doc.Create.NewFamilyInstance(pt, sym, lv, StructuralType.NonStructural);
                    double offMm = zMm - RevitHelpers.ToMM(lv.Elevation);
                    if (Math.Abs(offMm) > 1.0)
                    {
                        Parameter ep = fi.get_Parameter(BuiltInParameter.INSTANCE_ELEVATION_PARAM)
                            ?? fi.get_Parameter(BuiltInParameter.INSTANCE_FREE_HOST_OFFSET_PARAM);
                        if (ep != null && !ep.IsReadOnly) try { ep.Set(RevitHelpers.MM(offMm)); } catch { }
                    }
                    if (Math.Abs(rotDeg) > 0.5) RevitHelpers.RotateDeg(doc, fi, rotDeg);
                    createdIds.Add(fi.Id);
                    idx++;
                }

                TagBatch(doc, createdIds, batchId);
                doc.Regenerate();
                tx.Commit();
            }

            return new Dictionary<string, object>
            {
                { "ok", pre.Errors.Count == 0 },
                { "batch_id", batchId },
                { "family_name", sym.FamilyName },
                { "symbol_name", sym.Name },
                { "placed_count", createdIds.Count },
                { "tree_ids", createdIds.Select(x => x.IntegerValue).ToList() },
                { "ground_z_mm", Math.Round(fallbackZ, 1) },
                { "warnings", pre.Warnings },
                { "failure_errors", pre.Errors }
            };
        }

        // =====================================================================
        // B3. v3.2 EXACT 3D SOLID BOUNDING-BOX ALIGNMENT FOR EXISTING ELEMENTS
        //     (Fixes off-center loadable porches, gates, canopies, bay windows!)
        // =====================================================================
        private Dictionary<string, object> HandleAlignElement(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };
            int elemId = GetInt(payload, "element_id", -1);
            Element el = elemId > 0 ? doc.GetElement(new ElementId(elemId)) : null;
            if (el == null) return new Dictionary<string, object> { { "ok", false }, { "error", "Element not found: " + elemId } };

            var beforeSolid = RevitHelpers.SolidBBoxMM(el);
            FamilyInstance fi = el as FamilyInstance;
            double[] facing = GetDoubleArray(payload, "facing");
            double rotateDeg = GetDouble(payload, "rotate_deg", 0.0);
            bool flipFacing = GetBool(payload, "flip_facing", false);
            bool flipHand = GetBool(payload, "flip_hand", false);
            double dxMm = GetDouble(payload, "dx_mm", 0.0);
            double dyMm = GetDouble(payload, "dy_mm", 0.0);
            double dzMm = GetDouble(payload, "dz_mm", 0.0);

            BridgeFailurePreprocessor pre;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Align Element 3D", out pre))
            {
                if (fi != null)
                {
                    if (flipFacing) try { fi.flipFacing(); doc.Regenerate(); } catch { }
                    if (flipHand) try { fi.flipHand(); doc.Regenerate(); } catch { }
                    if (facing.Length >= 2 && fi.Host == null)
                        RevitHelpers.RotateToFacing(doc, fi, facing[0], facing[1]);
                }
                if (Math.Abs(rotateDeg) > 0.01 && (fi == null || fi.Host == null))
                    RevitHelpers.RotateDeg(doc, el, rotateDeg);

                if (Math.Abs(dxMm) > 0.1 || Math.Abs(dyMm) > 0.1)
                {
                    ElementTransformUtils.MoveElement(doc, el.Id, new XYZ(RevitHelpers.MM(dxMm), RevitHelpers.MM(dyMm), 0));
                    doc.Regenerate();
                }
                if (Math.Abs(dzMm) > 0.1)
                {
                    bool zDone = false;
                    if (fi != null)
                    {
                        Parameter ep = fi.get_Parameter(BuiltInParameter.INSTANCE_ELEVATION_PARAM)
                            ?? fi.get_Parameter(BuiltInParameter.INSTANCE_FREE_HOST_OFFSET_PARAM);
                        if (ep != null && !ep.IsReadOnly && ep.StorageType == StorageType.Double)
                        {
                            try { ep.Set(ep.AsDouble() + RevitHelpers.MM(dzMm)); zDone = true; } catch { }
                        }
                    }
                    if (!zDone) try { ElementTransformUtils.MoveElement(doc, el.Id, new XYZ(0, 0, RevitHelpers.MM(dzMm))); } catch { }
                    doc.Regenerate();
                }

                if (payload.ContainsKey("snap") && payload["snap"] is Dictionary<string, object>)
                {
                    var sn = (Dictionary<string, object>)payload["snap"];
                    RevitHelpers.SnapBox3D(doc, el,
                        GetNullableDouble(sn, "min_x") ?? GetNullableDouble(sn, "min_x_mm"),
                        GetNullableDouble(sn, "max_x") ?? GetNullableDouble(sn, "max_x_mm"),
                        GetNullableDouble(sn, "cx") ?? GetNullableDouble(sn, "cx_mm"),
                        GetNullableDouble(sn, "min_y") ?? GetNullableDouble(sn, "min_y_mm"),
                        GetNullableDouble(sn, "max_y") ?? GetNullableDouble(sn, "max_y_mm"),
                        GetNullableDouble(sn, "cy") ?? GetNullableDouble(sn, "cy_mm"),
                        GetNullableDouble(sn, "min_z") ?? GetNullableDouble(sn, "min_z_mm"),
                        GetNullableDouble(sn, "max_z") ?? GetNullableDouble(sn, "max_z_mm"));
                }

                doc.Regenerate();
                tx.Commit();
            }

            var afterSolid = RevitHelpers.SolidBBoxMM(el);
            var afterBb = el.get_BoundingBox(null);
            return new Dictionary<string, object>
            {
                { "ok", pre.Errors.Count == 0 },
                { "element_id", el.Id.IntegerValue },
                { "facing", fi != null && fi.FacingOrientation != null ? new double[] { Math.Round(fi.FacingOrientation.X, 2), Math.Round(fi.FacingOrientation.Y, 2) } : null },
                { "before_solid_bbox_mm", beforeSolid },
                { "after_solid_bbox_mm", afterSolid },
                { "after_bbox_min_mm", afterBb != null ? new double[] { RevitHelpers.ToMM(afterBb.Min.X), RevitHelpers.ToMM(afterBb.Min.Y), RevitHelpers.ToMM(afterBb.Min.Z) } : null },
                { "after_bbox_max_mm", afterBb != null ? new double[] { RevitHelpers.ToMM(afterBb.Max.X), RevitHelpers.ToMM(afterBb.Max.Y), RevitHelpers.ToMM(afterBb.Max.Z) } : null },
                { "warnings", pre.Warnings },
                { "failure_errors", pre.Errors }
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
            var unroofedTopWalls = new List<string>();
            var genericModelAbuses = new List<string>();
            var floatingSlabsOrSteps = new List<string>();
            var colSlabClash = new List<string>();
            var flatRamps = new List<string>();
            var badElevs = new List<string>();
            var winWallIssues = new List<string>();
            var missingOpeningMarks = new List<string>();
            var unannotatedPlans = new List<string>();
            var stairFloorClashes = new List<string>();
            var invertedProtrudingOpenings = new List<string>();
            var incompleteIssues = new List<string>();

            var furns = new FilteredElementCollector(doc)
                .WherePasses(new ElementMulticategoryFilter(new BuiltInCategory[] { BuiltInCategory.OST_Furniture, BuiltInCategory.OST_PlumbingFixtures }))
                .WhereElementIsNotElementType().Cast<FamilyInstance>().ToList();
            var furnBbs = new List<Tuple<ElementId, BoundingBoxXYZ>>();
            foreach (var fi in furns)
            {
                if (fi.SuperComponent != null) continue;
                var fbb0 = fi.get_BoundingBox(null);
                if (fbb0 != null) furnBbs.Add(Tuple.Create(fi.Id, fbb0));
            }
            string[] elevatedFixKws = new string[] { "洗手盆", "洗脸盆", "台盆", "台下", "水槽", "龙头", "水嘴", "花洒", "挂", "壁", "吊", "镜", "空调", "投影", "黑板", "电视", "灯", "Sink", "Basin", "Faucet", "Vanity", "Mirror", "TV", "Light" };
            foreach (var fi in furns)
            {
                // v5.2.0: Skip nested sub-components (e.g. sink inside 厨房-中 cabinet) and wall-hosted fixtures!
                if (fi.SuperComponent != null) continue;
                BoundingBoxXYZ bb = fi.get_BoundingBox(null);
                if (bb == null) continue;
                double cx = 0.5 * RevitHelpers.ToMM(bb.Min.X + bb.Max.X);
                double cy = 0.5 * RevitHelpers.ToMM(bb.Min.Y + bb.Max.Y);
                double zBot = RevitHelpers.ToMM(bb.Min.Z), zTop = RevitHelpers.ToMM(bb.Max.Z);
                string fname = fi.Symbol.FamilyName;
                string fullFn = fname + " " + fi.Symbol.Name;
                bool isCounterOrWallFixture = (fi.Host is Wall) || elevatedFixKws.Any(k => fullFn.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0);

                bool hasSupport = (fi.Host is Wall), hasCover = false;
                foreach (var fb in floorBbs)
                {
                    double fx0 = RevitHelpers.ToMM(fb.Item2.Min.X), fx1 = RevitHelpers.ToMM(fb.Item2.Max.X);
                    double fy0 = RevitHelpers.ToMM(fb.Item2.Min.Y), fy1 = RevitHelpers.ToMM(fb.Item2.Max.Y);
                    double fzTop = RevitHelpers.ToMM(fb.Item2.Max.Z), fzBot = RevitHelpers.ToMM(fb.Item2.Min.Z);
                    if (cx >= fx0 - 150 && cx <= fx1 + 150 && cy >= fy0 - 150 && cy <= fy1 + 150)
                    {
                        if (Math.Abs(fzTop - zBot) <= 350) hasSupport = true;
                        else if (isCounterOrWallFixture && zBot >= fzTop + 200 && zBot <= fzTop + 1700) hasSupport = true;
                        if (fzBot >= zTop + 400 && !fb.Item1.FloorType.Name.StartsWith("场地_")) hasCover = true;
                    }
                }
                if (!hasSupport)
                {
                    // Check if resting on a cabinet/counter/furniture element underneath
                    foreach (var ob in furnBbs)
                    {
                        if (ob.Item1.IntegerValue == fi.Id.IntegerValue) continue;
                        if (cx >= RevitHelpers.ToMM(ob.Item2.Min.X) - 100 && cx <= RevitHelpers.ToMM(ob.Item2.Max.X) + 100 &&
                            cy >= RevitHelpers.ToMM(ob.Item2.Min.Y) - 100 && cy <= RevitHelpers.ToMM(ob.Item2.Max.Y) + 100 &&
                            Math.Abs(RevitHelpers.ToMM(ob.Item2.Max.Z) - zBot) <= 350)
                        {
                            hasSupport = true;
                            break;
                        }
                    }
                }
                foreach (var rb in roofBbs)
                {
                    if (cx >= RevitHelpers.ToMM(rb.Min.X) && cx <= RevitHelpers.ToMM(rb.Max.X) &&
                        cy >= RevitHelpers.ToMM(rb.Min.Y) && cy <= RevitHelpers.ToMM(rb.Max.Y) &&
                        RevitHelpers.ToMM(rb.Max.Z) >= zTop + 400) hasCover = true;
                }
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

            // --- v3.1 Audit #1: Roof coverage of top-story walls ---
            double maxStoryTopZ = -1e9;
            var tallWalls = new List<Tuple<Wall, BoundingBoxXYZ>>();
            foreach (var w in walls)
            {
                string wtn = w.WallType.Name;
                if (wtn.Contains("挡土") || wtn.Contains("女儿墙") || wtn.Contains("栏板") || wtn.Contains("围墙")) continue;
                BoundingBoxXYZ wbb = w.get_BoundingBox(null);
                if (wbb == null) continue;
                double wH = RevitHelpers.ToMM(wbb.Max.Z - wbb.Min.Z);
                if (wH < 1800.0) continue;
                tallWalls.Add(Tuple.Create(w, wbb));
                double topZ = RevitHelpers.ToMM(wbb.Max.Z);
                if (topZ > maxStoryTopZ) maxStoryTopZ = topZ;
            }
            // v5.0.1 Fix #7c: Accept flat RC roof slabs covering top-story walls as valid flat roofs!
            var flatRoofBbs = new List<BoundingBoxXYZ>(roofBbs);
            if (maxStoryTopZ > 1500.0)
            {
                foreach (var fb in floorBbs)
                {
                    if (RevitHelpers.ToMM(fb.Item2.Max.Z) >= maxStoryTopZ - 600.0)
                        flatRoofBbs.Add(fb.Item2);
                }
            }
            if (flatRoofBbs.Count == 0 && tallWalls.Count >= 4)
            {
                unroofedTopWalls.Add("Model has NO Roof element at all! Create roof(s) via revit_create_roof covering all top-story rooms.");
            }
            else if (flatRoofBbs.Count > 0 && tallWalls.Count > 0)
            {
                foreach (var tw in tallWalls)
                {
                    double topZ = RevitHelpers.ToMM(tw.Item2.Max.Z);
                    if (topZ < maxStoryTopZ - 600.0) continue;
                    LocationCurve lc = tw.Item1.Location as LocationCurve;
                    XYZ mid = lc != null ? lc.Curve.Evaluate(0.5, true) : 0.5 * (tw.Item2.Min + tw.Item2.Max);
                    double mx = RevitHelpers.ToMM(mid.X), my = RevitHelpers.ToMM(mid.Y);
                    bool covered = false;
                    foreach (var rb in flatRoofBbs)
                    {
                        if (mx >= RevitHelpers.ToMM(rb.Min.X) - 350.0 && mx <= RevitHelpers.ToMM(rb.Max.X) + 350.0 &&
                            my >= RevitHelpers.ToMM(rb.Min.Y) - 350.0 && my <= RevitHelpers.ToMM(rb.Max.Y) + 350.0 &&
                            RevitHelpers.ToMM(rb.Max.Z) >= topZ - 350.0)
                        {
                            covered = true;
                            break;
                        }
                    }
                    if (!covered && unroofedTopWalls.Count < 15)
                    {
                        unroofedTopWalls.Add(string.Format("Top-story Wall Id={0} mid=({1:F0},{2:F0}) topZ={3:F0}mm has NO roof covering it — extend or add roof via revit_create_roof",
                            tw.Item1.Id.IntegerValue, mx, my, topZ));
                    }
                }
            }

            // --- v3.1 Audit #2: DirectShape / crude GenericModel placeholder abuse ---
            var dsGroups = new Dictionary<string, int>();
            foreach (DirectShape ds in new FilteredElementCollector(doc).OfClass(typeof(DirectShape)).Cast<DirectShape>())
            {
                string cat = ds.Category != null ? ds.Category.Name : "DirectShape";
                string key = cat + ": " + (string.IsNullOrEmpty(ds.Name) ? "(unnamed)" : ds.Name);
                int cnt;
                dsGroups.TryGetValue(key, out cnt);
                dsGroups[key] = cnt + 1;
            }
            foreach (var kv in dsGroups)
            {
                genericModelAbuses.Add(string.Format("DirectShape '{0}' x{1} — DO NOT fake trees/columns/steps/doors with DirectShape; use revit_place_trees, revit_create_steps, or load real .rfa families!", kv.Key, kv.Value));
            }
            var gmFakeGroups = new Dictionary<string, int>();
            string[] fakeKws = new string[] { "乔木", "灌木", "树", "植物", "Tree", "踏步", "台阶", "门廊柱", "窗", "飘窗", "Window", "推拉门", "平开门", "木门", "防盗门", "入户门", "Door", "楼梯", "Stair", "栏杆", "Railing", "柱", "Column" };
            string[] allowedGmKws = new string[] { "门头", "门廊", "雨棚", "门套", "装饰线", "线条", "压顶", "女儿墙帽" };
            foreach (FamilyInstance gm in new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_GenericModel).WhereElementIsNotElementType().Cast<FamilyInstance>())
            {
                string fn = gm.Symbol.FamilyName + " :: " + gm.Symbol.Name;
                bool isAllowed = allowedGmKws.Any(k => fn.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0);
                bool matchesCodeRegex = Regex.IsMatch(gm.Symbol.FamilyName, @"(?:^|[_\-\s])(?:BIM_)?[CMW]\d+(?:$|[_\-\s])", RegexOptions.IgnoreCase);
                if (!isAllowed && (matchesCodeRegex || fakeKws.Any(k => fn.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0)))
                {
                    int cnt;
                    gmFakeGroups.TryGetValue(fn, out cnt);
                    gmFakeGroups[fn] = cnt + 1;
                }
                // v5.2.0: Flag 304.8x foot-unit mistake (oversized > 50,000 mm family instance)
                BoundingBoxXYZ gbb = gm.get_BoundingBox(null);
                if (gbb != null)
                {
                    double sx = RevitHelpers.ToMM(gbb.Max.X - gbb.Min.X);
                    double sy = RevitHelpers.ToMM(gbb.Max.Y - gbb.Min.Y);
                    double sz = RevitHelpers.ToMM(gbb.Max.Z - gbb.Min.Z);
                    if (sx > 50000.0 || sy > 50000.0 || sz > 50000.0)
                        genericModelAbuses.Add(string.Format("Oversized GenericModel Id={0} '{1}' size=({2:F0}x{3:F0}x{4:F0}mm) — likely forgot MM() foot-unit conversion (304.8x too large)!", gm.Id.IntegerValue, fn, sx, sy, sz));
                }
            }
            foreach (var kv in gmFakeGroups)
            {
                genericModelAbuses.Add(string.Format("GenericModel fake '{0}' x{1} — replace with native Revit category (revit_resolve_arch_family / revit_create_custom_window_rfa / revit_create_columns / revit_create_railing / revit_place_trees)!", kv.Key, kv.Value));
            }

            // --- v3.1 Audit #3: Floating outdoor steps / ungrounded thin slabs ---
            double groundZ = 0.0;
            bool hasGround = false;
            TopographySurface firstTopo = new FilteredElementCollector(doc).OfClass(typeof(TopographySurface)).Cast<TopographySurface>().FirstOrDefault();
            if (firstTopo != null)
            {
                BoundingBoxXYZ tbb = firstTopo.get_BoundingBox(null);
                if (tbb != null) { groundZ = RevitHelpers.ToMM(tbb.Max.Z); hasGround = true; }
            }
            if (!hasGround)
            {
                var lvs = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.Elevation).ToList();
                if (lvs.Count > 0)
                {
                    Level gl = lvs.FirstOrDefault(l => l.Name.Equals("GL", StringComparison.OrdinalIgnoreCase) || l.Name.Contains("场地") || l.Name.Contains("室外"))
                        ?? lvs.FirstOrDefault(l => RevitHelpers.ToMM(l.Elevation) <= 10.0) ?? lvs[0];
                    groundZ = RevitHelpers.ToMM(gl.Elevation);
                    hasGround = true;
                }
            }
            if (hasGround)
            {
                foreach (var fb in floorBbs)
                {
                    Floor fl = fb.Item1;
                    BoundingBoxXYZ bb = fb.Item2;
                    Parameter pa = fl.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED);
                    double areaM2 = pa != null ? pa.AsDouble() * 0.092903 : 99.0;
                    double fzBot = RevitHelpers.ToMM(bb.Min.Z), fzTop = RevitHelpers.ToMM(bb.Max.Z);
                    if (areaM2 > 12.0 || fzTop > 1200.0 || fzBot <= groundZ + 80.0) continue;
                    // Small low slab hovering above outdoor ground — check if supported underneath
                    double cx = 0.5 * RevitHelpers.ToMM(bb.Min.X + bb.Max.X);
                    double cy = 0.5 * RevitHelpers.ToMM(bb.Min.Y + bb.Max.Y);
                    bool supported = false;
                    foreach (var other in floorBbs)
                    {
                        if (other.Item1.Id == fl.Id) continue;
                        BoundingBoxXYZ obb = other.Item2;
                        if (cx >= RevitHelpers.ToMM(obb.Min.X) - 100 && cx <= RevitHelpers.ToMM(obb.Max.X) + 100 &&
                            cy >= RevitHelpers.ToMM(obb.Min.Y) - 100 && cy <= RevitHelpers.ToMM(obb.Max.Y) + 100)
                        {
                            double ozTop = RevitHelpers.ToMM(obb.Max.Z), ozBot = RevitHelpers.ToMM(obb.Min.Z);
                            if (ozTop >= fzBot - 60.0 && ozBot < fzBot - 15.0) { supported = true; break; }
                        }
                    }
                    if (!supported)
                    {
                        foreach (var w in walls)
                        {
                            BoundingBoxXYZ wbb = w.get_BoundingBox(null);
                            if (wbb == null) continue;
                            if (cx >= RevitHelpers.ToMM(wbb.Min.X) - 150 && cx <= RevitHelpers.ToMM(wbb.Max.X) + 150 &&
                                cy >= RevitHelpers.ToMM(wbb.Min.Y) - 150 && cy <= RevitHelpers.ToMM(wbb.Max.Y) + 150 &&
                                RevitHelpers.ToMM(wbb.Max.Z) >= fzBot - 60.0 && RevitHelpers.ToMM(wbb.Min.Z) <= fzBot - 15.0)
                            {
                                supported = true;
                                break;
                            }
                        }
                    }
                    if (!supported)
                    {
                        // v5.2.0: Don't false-positive indoor ground-floor rooms (e.g. 10m2 kitchen slab sitting inside building walls or adjacent to main slab)!
                        bool insideBuilding = (bMinX < bMaxX) && cx >= bMinX + 200 && cx <= bMaxX - 200 && cy >= bMinY + 200 && cy <= bMaxY - 200;
                        bool adjacentSlab = false;
                        foreach (var other in floorBbs)
                        {
                            if (other.Item1.Id == fl.Id) continue;
                            BoundingBoxXYZ obb = other.Item2;
                            if (Math.Abs(RevitHelpers.ToMM(obb.Max.Z) - fzTop) <= 500.0 &&
                                RevitHelpers.ToMM(bb.Max.X) >= RevitHelpers.ToMM(obb.Min.X) - 250 && RevitHelpers.ToMM(bb.Min.X) <= RevitHelpers.ToMM(obb.Max.X) + 250 &&
                                RevitHelpers.ToMM(bb.Max.Y) >= RevitHelpers.ToMM(obb.Min.Y) - 250 && RevitHelpers.ToMM(bb.Min.Y) <= RevitHelpers.ToMM(obb.Max.Y) + 250)
                            {
                                adjacentSlab = true;
                                break;
                            }
                        }
                        if (insideBuilding || adjacentSlab) supported = true;
                    }
                    if (!supported)
                    {
                        floatingSlabsOrSteps.Add(string.Format("Floating outdoor slab/step Floor Id={0} ('{1}', area={2:F1}m2) Z=[{3:F0}..{4:F0}]mm hovers above ground Z={5:F0}mm — use revit_create_steps for solid grounded steps!",
                            fl.Id.IntegerValue, fl.FloorType.Name, areaM2, fzBot, fzTop, groundZ));
                    }
                }
            }

            // --- v3.1 Audit #4: Missing Door/Window Marks & Unannotated FloorPlans ---
            int untaggedOpenings = 0;
            var untaggedSamples = new List<string>();
            foreach (var op in openings)
            {
                Parameter tm = op.Symbol.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK);
                Parameter mk = op.get_Parameter(BuiltInParameter.ALL_MODEL_MARK);
                bool hasTm = tm != null && !string.IsNullOrWhiteSpace(tm.AsString());
                bool hasMk = mk != null && !string.IsNullOrWhiteSpace(mk.AsString());
                if (!hasTm && !hasMk)
                {
                    untaggedOpenings++;
                    if (untaggedSamples.Count < 5)
                    {
                        string sample = op.Symbol.FamilyName + "::" + op.Symbol.Name;
                        if (!untaggedSamples.Contains(sample)) untaggedSamples.Add(sample);
                    }
                }
            }
            if (untaggedOpenings > 0)
            {
                missingOpeningMarks.Add(string.Format("{0} of {1} doors/windows have NO Type Mark (类型标记) or Mark (e.g. {2}) — pass type_mark='M1'/'C1'/'C5' in revit_place_openings or revit_resolve_arch_family!",
                    untaggedOpenings, openings.Count, string.Join(", ", untaggedSamples.ToArray())));
            }

            int gridCount = new FilteredElementCollector(doc).OfClass(typeof(Grid)).GetElementCount();
            if (openings.Count >= 4)
            {
                foreach (ViewPlan vp in new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
                    .Where(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan))
                {
                    if (vp.Name.Contains("场地") || vp.Name.IndexOf("Site", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        vp.Name.Contains("地坪") || vp.Name.Equals("GL", StringComparison.OrdinalIgnoreCase) ||
                        vp.Name.Contains("屋顶") || vp.Name.IndexOf("Roof", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        vp.Name.StartsWith("RF", StringComparison.OrdinalIgnoreCase) ||
                        vp.Name.StartsWith("标高 ") || vp.Name.StartsWith("Level ")) continue;
                    int visWalls = new FilteredElementCollector(doc, vp.Id).OfClass(typeof(Wall)).GetElementCount();
                    if (visWalls < 4) continue;
                    int visOpenings = new FilteredElementCollector(doc, vp.Id)
                        .WherePasses(new ElementMulticategoryFilter(new BuiltInCategory[] { BuiltInCategory.OST_Doors, BuiltInCategory.OST_Windows }))
                        .WhereElementIsNotElementType().GetElementCount();
                    int visTags = new FilteredElementCollector(doc, vp.Id).OfClass(typeof(IndependentTag)).GetElementCount();
                    int visDims = new FilteredElementCollector(doc, vp.Id).OfClass(typeof(Dimension)).GetElementCount();
                    if (visOpenings > 0 && visTags == 0)
                        unannotatedPlans.Add(string.Format("FloorPlan '{0}' has {1} doors/windows but 0 tags — call revit_auto_annotate_plan(view_name='{0}')", vp.Name, visOpenings));
                    if (gridCount >= 2 && visDims == 0)
                        unannotatedPlans.Add(string.Format("FloorPlan '{0}' has 0 grid dimensions — call revit_auto_annotate_plan(view_name='{0}')", vp.Name));
                }
            }

            // --- v3.2 Audit #12: Stairwell-vs-Upper-Floor Clash (Uncut Stair Opening — native & loadable stairs!) ---
            var stairsList = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Stairs)
                .WhereElementIsNotElementType()
                .Where(e => e is Stairs || e is FamilyInstance).ToList();
            foreach (Element st in stairsList)
            {
                BoundingBoxXYZ sbb = st.get_BoundingBox(null);
                if (sbb == null) continue;
                double sMinX = RevitHelpers.ToMM(sbb.Min.X), sMaxX = RevitHelpers.ToMM(sbb.Max.X);
                double sMinY = RevitHelpers.ToMM(sbb.Min.Y), sMaxY = RevitHelpers.ToMM(sbb.Max.Y);
                double sMinZ = RevitHelpers.ToMM(sbb.Min.Z), sMaxZ = RevitHelpers.ToMM(sbb.Max.Z);
                if (sMaxZ - sMinZ < 1500.0) continue;
                double[,] samples = new double[3, 2]
                {
                    { 0.5 * (sMinX + sMaxX), 0.5 * (sMinY + sMaxY) },
                    { sMinX + 0.3 * (sMaxX - sMinX), sMinY + 0.3 * (sMaxY - sMinY) },
                    { sMinX + 0.7 * (sMaxX - sMinX), sMinY + 0.7 * (sMaxY - sMinY) }
                };
                foreach (var fb in floorBbs)
                {
                    Floor fl = fb.Item1;
                    BoundingBoxXYZ fbb = fb.Item2;
                    if (fl.FloorType.Name.StartsWith("场地_") || fl.FloorType.Name.StartsWith("室外踏步_")) continue;
                    double fTopZ = RevitHelpers.ToMM(fbb.Max.Z), fBotZ = RevitHelpers.ToMM(fbb.Min.Z);
                    if (fTopZ < sMinZ + 1200.0 || fBotZ > sMaxZ + 350.0) continue;
                    if (sMaxX < RevitHelpers.ToMM(fbb.Min.X) || sMinX > RevitHelpers.ToMM(fbb.Max.X) ||
                        sMaxY < RevitHelpers.ToMM(fbb.Min.Y) || sMinY > RevitHelpers.ToMM(fbb.Max.Y)) continue;

                    bool blocked = false;
                    for (int k = 0; k < 3; k++)
                    {
                        if (PointInsideFloorTopFace(fl, samples[k, 0], samples[k, 1], fTopZ))
                        {
                            blocked = true;
                            break;
                        }
                    }
                    if (blocked)
                    {
                        stairFloorClashes.Add(string.Format(
                            "Stair Id={0} XY=[{1:F0}..{2:F0}, {3:F0}..{4:F0}] Z=[{5:F0}..{6:F0}]mm is BLOCKED by upper Floor Id={7} ('{8}') at Z={9:F0}mm — call revit_cut_floor_opening(floor_id={7}, min_x_mm={1:F0}, max_x_mm={2:F0}, min_y_mm={3:F0}, max_y_mm={4:F0})!",
                            st.Id.IntegerValue, sMinX, sMaxX, sMinY, sMaxY, sMinZ, sMaxZ, fl.Id.IntegerValue, fl.FloorType.Name, fTopZ));
                    }
                }
            }

            // --- v3.2 Audit #13: Inverted Protruding Windows/Doors (e.g. Bay Window C5 sticking INSIDE!) ---
            double bMidX = bMinX < bMaxX ? 0.5 * (bMinX + bMaxX) : 0.0;
            double bMidY = bMinY < bMaxY ? 0.5 * (bMinY + bMaxY) : 0.0;
            foreach (var op in openings)
            {
                Wall hw = op.Host as Wall;
                if (hw == null) continue;
                LocationPoint lp = op.Location as LocationPoint;
                if (lp == null) continue;
                double px = RevitHelpers.ToMM(lp.Point.X), py = RevitHelpers.ToMM(lp.Point.Y);
                double ox, oy;
                bool clearExt;
                if (!TryGetWallExteriorNormal2D(hw, px, py, walls, bMidX, bMidY, out ox, out oy, out clearExt) || !clearExt) continue;
                LocationCurve hlc = hw.Location as LocationCurve;
                double wx = px, wy = py;
                if (hlc != null)
                {
                    IntersectionResult hir = hlc.Curve.Project(new XYZ(lp.Point.X, lp.Point.Y, hlc.Curve.GetEndPoint(0).Z));
                    if (hir != null) { wx = RevitHelpers.ToMM(hir.XYZPoint.X); wy = RevitHelpers.ToMM(hir.XYZPoint.Y); }
                }
                var sbb = RevitHelpers.SolidBBoxMM(op);
                if (sbb != null && sbb.ContainsKey("min") && sbb.ContainsKey("max"))
                {
                    double[] mn = (double[])sbb["min"];
                    double[] mx = (double[])sbb["max"];
                    double smx = 0.5 * (mn[0] + mx[0]), smy = 0.5 * (mn[1] + mx[1]);
                    double protMm = (smx - wx) * ox + (smy - wy) * oy;
                    if (protMm < -80.0)
                    {
                        invertedProtrudingOpenings.Add(string.Format(
                            "Opening Id={0} ({1}::{2}) at ({3:F0},{4:F0}) protrudes {5:F0}mm INWARD into building instead of outward — call revit_align_element(element_id={0}, flip_facing=true)!",
                            op.Id.IntegerValue, op.Symbol.FamilyName, op.Symbol.Name, wx, wy, -protMm));
                    }
                }
            }

            // --- v5.2.0 Anti-Lazy Completeness Gate ---
            if (walls.Count >= 6 && openings.Count == 0)
                incompleteIssues.Add(string.Format("Model has {0} walls but 0 native Doors/Windows (OST_Doors/OST_Windows)! Load real families via revit_resolve_arch_family / revit_create_custom_window_rfa and place via revit_place_openings.", walls.Count));
            if (walls.Count >= 6 && floors.Count == 0)
                incompleteIssues.Add(string.Format("Model has {0} walls but 0 Floors! Create floor slabs via revit_create_floor.", walls.Count));
            bool hasCustomStairGm = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_GenericModel).WhereElementIsNotElementType()
                .Cast<FamilyInstance>().Any(g => g.Symbol.FamilyName.Contains("楼梯") || g.Symbol.FamilyName.IndexOf("Stair", StringComparison.OrdinalIgnoreCase) >= 0);
            if (maxStoryTopZ > 5200.0 && stairsList.Count == 0 && !hasCustomStairGm)
                incompleteIssues.Add("Multi-story building (height > 5.2m) has 0 Stairs! Create stairs via revit_create_stair (supports straight/spiral/u_shaped/l_shaped).");

            int totalIssues = floatingFurn.Count + unroofedIndoor.Count + unroofedTopWalls.Count + genericModelAbuses.Count
                + floatingSlabsOrSteps.Count + colSlabClash.Count + flatRamps.Count + badElevs.Count
                + winWallIssues.Count + missingOpeningMarks.Count + unannotatedPlans.Count
                + stairFloorClashes.Count + invertedProtrudingOpenings.Count + incompleteIssues.Count;
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "passed", totalIssues == 0 },
                { "total_issues", totalIssues },
                { "ramp_summary", rampCnt > 0 ? string.Format("{0} segments, topZ={1:F0}mm..{2:F0}mm (drop={3:F0}mm)", rampCnt, rampMinTop, rampMaxTop, rampMaxTop - rampMinTop) : "none" },
                { "incomplete_model_issues", incompleteIssues },
                { "stair_floor_clashes", stairFloorClashes },
                { "inverted_protruding_openings", invertedProtrudingOpenings },
                { "unroofed_top_walls", unroofedTopWalls },
                { "generic_model_abuses", genericModelAbuses },
                { "floating_slabs_or_steps", floatingSlabsOrSteps },
                { "missing_opening_marks", missingOpeningMarks },
                { "unannotated_plans", unannotatedPlans },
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
            TransactionStatus txStatus = TransactionStatus.Uninitialized;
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
                    // Revit API convention (verified via Right x Up = ViewDirection):
                    // View.ViewDirection points TOWARDS THE VIEWER (OUT of screen, opposite sight ray)!
                    // Thus North Elevation has ViewDirection=+Y (viewer at maxY+margin looking -Y),
                    // South has -Y (viewer at minY-margin looking +Y), East has +X, West has -X.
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
                        while (rot > Math.PI) rot -= 2.0 * Math.PI;
                        while (rot < -Math.PI) rot += 2.0 * Math.PI;
                        if (Math.Abs(rot) > 0.01)
                            ElementTransformUtils.RotateElement(doc, em.Id, Line.CreateBound(RevitHelpers.PT(txMm, tyMm, 0), RevitHelpers.PT(txMm, tyMm, 3000)), rot);
                        doc.Regenerate();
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
                foreach (ElevationMarker oldEm in new FilteredElementCollector(doc).OfClass(typeof(ElevationMarker)).Cast<ElevationMarker>().ToList())
                {
                    if (oldEm.CurrentViewCount == 0)
                        try { doc.Delete(oldEm.Id); } catch { }
                }
                doc.Regenerate();
                txStatus = tx.Commit();
            }

            return new Dictionary<string, object>
            {
                { "ok", txStatus == TransactionStatus.Committed && pre.Errors.Count == 0 },
                { "tx_status", txStatus.ToString() },
                { "bounds_mm", new double[] { minX, minY, maxX, maxY } },
                { "recreated", recreated },
                { "warnings", pre.Warnings },
                { "failure_errors", pre.Errors }
            };
        }

        private Dictionary<string, object> HandleCreateSlopedRamp(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };
            var quads = GetDictList(payload, "quads_mm");
            if (quads.Count == 0) return new Dictionary<string, object> { { "ok", false }, { "error", "quads_mm is empty." } };

            string batchId = MakeBatchId(payload, "ramp");
            string lvName = GetString(payload, "level", "GL");
            bool userSpecFt = payload.ContainsKey("floor_type") && !string.IsNullOrWhiteSpace(GetString(payload, "floor_type", null));
            string ftName = GetString(payload, "floor_type", "场地_车库坡道_250mm");
            bool replace = GetBool(payload, "replace_existing_type", false);

            Level lv = RevitHelpers.GetLevel(doc, lvName);
            if (lv == null) return new Dictionary<string, object> { { "ok", false }, { "error", "Level not found: " + lvName } };

            var allFt = new FilteredElementCollector(doc).OfClass(typeof(FloorType)).Cast<FloorType>()
                .Where(f => !f.IsFoundationSlab && f.GetCompoundStructure() != null).ToList();
            if (allFt.Count == 0) return new Dictionary<string, object> { { "ok", false }, { "error", "No FloorType found in document." } };
            FloorType ft = allFt.FirstOrDefault(x => string.Equals(x.Name, ftName, StringComparison.OrdinalIgnoreCase));
            if (ft == null && userSpecFt)
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "error", "FloorType not found for ramp: " + ftName + " (refusing to fall back to unrelated FloorType)." },
                    { "available_floor_types", allFt.Select(x => x.Name).ToList() }
                };
            }

            var createdIds = new List<ElementId>();
            double minTop = 1e9, maxTop = -1e9;

            BridgeFailurePreprocessor pre;
            TransactionStatus txStatus = TransactionStatus.Uninitialized;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Create Sloped Ramp", out pre))
            {
                if (ft == null)
                {
                    ft = (allFt.First().Duplicate(ftName) as FloorType) ?? allFt.First();
                    RevitHelpers.SetFloorTypeThicknessMM(ft, 250.0);
                }
                if (replace)
                {
                    var olds = new FilteredElementCollector(doc).OfClass(typeof(Floor)).Cast<Floor>()
                        .Where(f => f.FloorType != null && string.Equals(f.FloorType.Name, ft.Name, StringComparison.OrdinalIgnoreCase))
                        .Select(f => f.Id).ToList();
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
                    double lvElevMm = RevitHelpers.ToMM(lv.Elevation);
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
                        double vz = lvElevMm + zs[bi];
                        minTop = Math.Min(minTop, vz);
                        maxTop = Math.Max(maxTop, vz);
                    }
                    doc.Regenerate();
                    createdIds.Add(fl.Id);
                }

                TagBatch(doc, createdIds, batchId);
                doc.Regenerate();
                txStatus = tx.Commit();
            }

            bool committedRamp = (txStatus == TransactionStatus.Committed);
            var aliveRamp = committedRamp ? createdIds.Where(id => doc.GetElement(id) != null).ToList() : new List<ElementId>();
            return new Dictionary<string, object>
            {
                { "ok", committedRamp && pre.Errors.Count == 0 && aliveRamp.Count > 0 },
                { "tx_status", txStatus.ToString() },
                { "batch_id", batchId },
                { "floor_type", ft.Name },
                { "created_count", aliveRamp.Count },
                { "floor_ids", aliveRamp.Select(x => x.IntegerValue).ToList() },
                { "min_seg_top_z_mm", aliveRamp.Count > 0 ? Math.Round(minTop, 1) : 0.0 },
                { "max_seg_top_z_mm", aliveRamp.Count > 0 ? Math.Round(maxTop, 1) : 0.0 },
                { "verified_z_drop_mm", aliveRamp.Count > 0 ? Math.Round(maxTop - minTop, 1) : 0.0 },
                { "warnings", pre.Warnings },
                { "failure_errors", pre.Errors }
            };
        }

        private Dictionary<string, object> HandleLoadArchFamily(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };
            string rfaPath = GetString(payload, "rfa_path", null);
            if (string.IsNullOrEmpty(rfaPath) || !File.Exists(rfaPath))
                return new Dictionary<string, object> { { "ok", false }, { "error", "Family file not found: " + (rfaPath ?? "") } };

            string newType = GetString(payload, "new_type_name", null);
            string typeMark = GetString(payload, "type_mark", null);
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
                if (!string.IsNullOrEmpty(typeMark))
                {
                    Parameter tmP = sym.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK);
                    if (tmP != null && !tmP.IsReadOnly) try { tmP.Set(typeMark); } catch { }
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
                { "type_mark", typeMark },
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
            string doorTagRfa = GetString(payload, "door_tag_rfa", null);
            string winTagRfa = GetString(payload, "window_tag_rfa", null);

            ViewPlan vp = new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
                .FirstOrDefault(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan && v.Name == viewName);
            if (vp == null) return new Dictionary<string, object> { { "ok", false }, { "error", "FloorPlan view not found: " + viewName } };

            int dimsCreated = 0, tagsCreated = 0;
            BridgeFailurePreprocessor pre;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Auto Annotate FloorPlan", out pre))
            {
                if (doDoors && !string.IsNullOrEmpty(doorTagRfa) && File.Exists(doorTagRfa))
                {
                    bool hasDoorTag = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_DoorTags).OfClass(typeof(FamilySymbol)).GetElementCount() > 0;
                    if (!hasDoorTag) RevitHelpers.SafeLoadFamily(doc, doorTagRfa, null, false);
                }
                if (doWins && !string.IsNullOrEmpty(winTagRfa) && File.Exists(winTagRfa))
                {
                    bool hasWinTag = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_WindowTags).OfClass(typeof(FamilySymbol)).GetElementCount() > 0;
                    if (!hasWinTag) RevitHelpers.SafeLoadFamily(doc, winTagRfa, null, false);
                }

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

                var alreadyTagged = new HashSet<int>();
                foreach (IndependentTag t in new FilteredElementCollector(doc, vp.Id).OfClass(typeof(IndependentTag)).Cast<IndependentTag>())
                {
                    if (t.TaggedLocalElementId != null && t.TaggedLocalElementId != ElementId.InvalidElementId)
                        alreadyTagged.Add(t.TaggedLocalElementId.IntegerValue);
                }

                Action<BuiltInCategory> tagCat = (bic) =>
                {
                    foreach (var el in new FilteredElementCollector(doc, vp.Id).OfCategory(bic).WhereElementIsNotElementType())
                    {
                        if (alreadyTagged.Contains(el.Id.IntegerValue)) continue;
                        LocationPoint lp = el.Location as LocationPoint;
                        if (lp == null) continue;
                        try
                        {
                            IndependentTag.Create(doc, vp.Id, new Reference(el), false, TagMode.TM_ADDBY_CATEGORY, TagOrientation.Horizontal, lp.Point);
                            alreadyTagged.Add(el.Id.IntegerValue);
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
                    // v5.0.1 Fix #4: DefaultCHSCHS.rte lacks a preloaded BuildingPadType — auto-create default!
                    if (padType == null)
                        try { padType = BuildingPadType.CreateDefault(doc); } catch { }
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

            string fullTarget = Path.GetFullPath(path);
            Document bg = null;
            bool openedByUs = false;
            // Never close an already-open user document! Reuse it read-only if already loaded in Revit.
            foreach (Document openDoc in uiapp.Application.Documents)
            {
                if (openDoc != null && !string.IsNullOrEmpty(openDoc.PathName))
                {
                    try
                    {
                        if (string.Equals(Path.GetFullPath(openDoc.PathName), fullTarget, StringComparison.OrdinalIgnoreCase))
                        {
                            bg = openDoc;
                            break;
                        }
                    }
                    catch { }
                }
            }
            if (bg == null)
            {
                bg = uiapp.Application.OpenDocumentFile(path);
                openedByUs = true;
            }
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
                    { "already_open", !openedByUs },
                    { "levels", levels },
                    { "counts", counts },
                    { "families", fams }
                };
            }
            finally
            {
                if (openedByUs && bg != null) bg.Close(false);
            }
        }

        // =========================================================================
        // v5.2 Native Parametric Custom Window RFA Builder (True OST_Windows!)
        // =========================================================================
        private static Extrusion AddWindowPolyExtrusion(Document fdoc, List<double[]> polyXYMm, double z0Mm, double z1Mm, ElementId matId)
        {
            if (polyXYMm == null || polyXYMm.Count < 3 || z1Mm <= z0Mm + 1.0) return null;
            var cleaned = new List<double[]>();
            for (int i = 0; i < polyXYMm.Count; i++)
            {
                double[] p = polyXYMm[i];
                if (cleaned.Count > 0)
                {
                    double[] prev = cleaned[cleaned.Count - 1];
                    if (Hypot2D(p[0] - prev[0], p[1] - prev[1]) < 1.0) continue;
                }
                cleaned.Add(p);
            }
            if (cleaned.Count >= 2)
            {
                double[] first = cleaned[0], last = cleaned[cleaned.Count - 1];
                if (Hypot2D(first[0] - last[0], first[1] - last[1]) < 1.0) cleaned.RemoveAt(cleaned.Count - 1);
            }
            if (cleaned.Count < 3) return null;

            double z0Ft = RevitHelpers.MM(z0Mm);
            SketchPlane sp = SketchPlane.Create(fdoc, Plane.CreateByNormalAndOrigin(XYZ.BasisZ, new XYZ(0, 0, z0Ft)));
            CurveArray loop = new CurveArray();
            for (int i = 0; i < cleaned.Count; i++)
            {
                double[] a = cleaned[i];
                double[] b = cleaned[(i + 1) % cleaned.Count];
                XYZ pa = new XYZ(RevitHelpers.MM(a[0]), RevitHelpers.MM(a[1]), z0Ft);
                XYZ pb = new XYZ(RevitHelpers.MM(b[0]), RevitHelpers.MM(b[1]), z0Ft);
                if (pa.DistanceTo(pb) > 0.003) loop.Append(Line.CreateBound(pa, pb));
            }
            if (loop.Size < 3) return null;
            CurveArrArray prof = new CurveArrArray();
            prof.Append(loop);
            Extrusion ext = fdoc.FamilyCreate.NewExtrusion(true, prof, sp, RevitHelpers.MM(z1Mm - z0Mm));
            if (ext != null && matId != null && matId != ElementId.InvalidElementId)
            {
                Parameter mp = ext.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM);
                if (mp != null && !mp.IsReadOnly) mp.Set(matId);
            }
            return ext;
        }

        private static Extrusion AddWindowPanelBetween(
            Document fdoc, double ax, double ay, double bx, double by,
            double thickMm, double z0Mm, double z1Mm, ElementId matId)
        {
            double dx = bx - ax, dy = by - ay;
            double len = Hypot2D(dx, dy);
            if (len < 2.0 || thickMm < 2.0 || z1Mm <= z0Mm + 1.0) return null;
            double nx = (-dy / len) * (thickMm * 0.5);
            double ny = (dx / len) * (thickMm * 0.5);
            var poly = new List<double[]>
            {
                new double[] { ax - nx, ay - ny },
                new double[] { bx - nx, by - ny },
                new double[] { bx + nx, by + ny },
                new double[] { ax + nx, ay + ny }
            };
            return AddWindowPolyExtrusion(fdoc, poly, z0Mm, z1Mm, matId);
        }

        private static void BuildWindowFaceSash(
            Document fdoc, double ax, double ay, double bx, double by,
            double zBotMm, double zTopMm, double frameWMm, double frameThickMm,
            int panelCols, int panelRows, ElementId frameMatId, ElementId glassMatId,
            ref int solidCount)
        {
            double dx = bx - ax, dy = by - ay;
            double len = Hypot2D(dx, dy);
            if (len < frameWMm * 2.2 || zTopMm <= zBotMm + frameWMm * 2.2) return;
            double ux = dx / len, uy = dy / len;

            // Top and bottom rails
            if (AddWindowPanelBetween(fdoc, ax, ay, bx, by, frameThickMm, zBotMm, zBotMm + frameWMm, frameMatId) != null) solidCount++;
            if (AddWindowPanelBetween(fdoc, ax, ay, bx, by, frameThickMm, zTopMm - frameWMm, zTopMm, frameMatId) != null) solidCount++;

            // Left and right stiles
            double zIn0 = zBotMm + frameWMm;
            double zIn1 = zTopMm - frameWMm;
            if (AddWindowPanelBetween(fdoc, ax, ay, ax + ux * frameWMm, ay + uy * frameWMm, frameThickMm, zIn0, zIn1, frameMatId) != null) solidCount++;
            if (AddWindowPanelBetween(fdoc, bx - ux * frameWMm, by - uy * frameWMm, bx, by, frameThickMm, zIn0, zIn1, frameMatId) != null) solidCount++;

            // Internal vertical mullions
            int cols = Math.Max(1, Math.Min(8, panelCols));
            double mullionW = Math.Max(30.0, frameWMm * 0.72);
            double mullionT = Math.Max(40.0, frameThickMm * 0.80);
            for (int c = 1; c < cols; c++)
            {
                double t = (double)c / cols;
                double mx = ax + dx * t;
                double my = ay + dy * t;
                if (AddWindowPanelBetween(fdoc, mx - ux * (mullionW * 0.5), my - uy * (mullionW * 0.5),
                    mx + ux * (mullionW * 0.5), my + uy * (mullionW * 0.5), mullionT, zIn0, zIn1, frameMatId) != null) solidCount++;
            }

            // Internal horizontal transoms
            int rows = Math.Max(1, Math.Min(6, panelRows));
            for (int r = 1; r < rows; r++)
            {
                double zM = zIn0 + (zIn1 - zIn0) * ((double)r / rows);
                if (AddWindowPanelBetween(fdoc, ax + ux * frameWMm, ay + uy * frameWMm,
                    bx - ux * frameWMm, by - uy * frameWMm, mullionT, zM - mullionW * 0.5, zM + mullionW * 0.5, frameMatId) != null) solidCount++;
            }

            // Continuous double-glazing pane centered in sash
            if (AddWindowPanelBetween(fdoc, ax + ux * frameWMm, ay + uy * frameWMm,
                bx - ux * frameWMm, by - uy * frameWMm, 16.0, zIn0, zIn1, glassMatId) != null) solidCount++;
        }

        private static bool SetFamilyParamMM(FamilyManager fm, string[] names, double mm)
        {
            if (fm == null || names == null) return false;
            foreach (FamilyParameter fp in fm.Parameters)
            {
                if (fp == null || fp.Definition == null || fp.IsReadOnly) continue;
                string dn = fp.Definition.Name ?? "";
                foreach (string target in names)
                {
                    if (string.Equals(dn, target, StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            fm.Set(fp, RevitHelpers.MM(mm));
                            return true;
                        }
                        catch { }
                    }
                }
            }
            return false;
        }

        private static string SanitizeFileName(string raw, string fallback)
        {
            string s = string.IsNullOrWhiteSpace(raw) ? fallback : raw.Trim();
            foreach (char c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
            s = s.Replace("..", "_").Trim();
            return string.IsNullOrEmpty(s) ? fallback : s;
        }

        private Dictionary<string, object> HandleCreateCustomWindowRfa(UIApplication uiapp, Document doc, Dictionary<string, object> payload)
        {
            string tplPath = GetString(payload, "template_path", null);
            if (string.IsNullOrEmpty(tplPath) || !File.Exists(tplPath))
                tplPath = RevitHelpers.FindFamilyTemplate("window");
            if (string.IsNullOrEmpty(tplPath) || !File.Exists(tplPath))
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "error", "Window family template (公制窗.rft / Metric Window.rft) not found on this machine." },
                    { "hint", "请确认 Revit 2018 族样板目录存在 C:\\ProgramData\\Autodesk\\RVT 2018\\Family Templates\\Chinese\\公制窗.rft，或显式传入 template_path。" }
                };
            }

            string style = (GetString(payload, "style", "bay_3sided") ?? "bay_3sided").Trim().ToLowerInvariant();
            double widthMm = Math.Max(400.0, Math.Min(12000.0, GetDouble(payload, "width_mm", 2400.0)));
            double heightMm = Math.Max(400.0, Math.Min(8000.0, GetDouble(payload, "height_mm", 1800.0)));
            double sillMm = Math.Max(0.0, Math.Min(4000.0, GetDouble(payload, "sill_height_mm", 900.0)));
            double protrusionMm = Math.Max(150.0, Math.Min(2000.0, GetDouble(payload, "protrusion_mm", 600.0)));
            double frameWMm = Math.Max(30.0, Math.Min(150.0, GetDouble(payload, "frame_width_mm", 60.0)));
            int cols = Math.Max(1, Math.Min(8, GetInt(payload, "cols", 3)));
            int rows = Math.Max(1, Math.Min(6, GetInt(payload, "rows", 2)));
            string typeMark = GetString(payload, "type_mark", null);
            bool loadIntoProject = GetBool(payload, "load_into_project", true);

            string defaultFamName = string.Format("自定义窗_{0}_{1}x{2}", style, Math.Round(widthMm), Math.Round(heightMm));
            string familyName = SanitizeFileName(GetString(payload, "family_name", defaultFamName), defaultFamName);
            string outPath = GetString(payload, "out_path", null);
            if (string.IsNullOrEmpty(outPath))
            {
                string baseDir = null;
                if (doc != null && !string.IsNullOrEmpty(doc.PathName))
                    baseDir = Path.Combine(Path.GetDirectoryName(doc.PathName), "custom_families");
                if (string.IsNullOrEmpty(baseDir))
                    baseDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Revit2018Bridge", "custom_families");
                Directory.CreateDirectory(baseDir);
                outPath = Path.Combine(baseDir, familyName + ".rfa");
            }
            else
            {
                string dir = Path.GetDirectoryName(outPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                if (!outPath.EndsWith(".rfa", StringComparison.OrdinalIgnoreCase)) outPath += ".rfa";
            }

            int fR = 62, fG = 66, fB = 72;
            double[] rgbList = GetDoubleArray(payload, "frame_rgb");
            if (rgbList != null && rgbList.Length >= 3)
            {
                fR = (int)rgbList[0]; fG = (int)rgbList[1]; fB = (int)rgbList[2];
            }

            var warnings = new List<string>();
            var errors = new List<string>();
            int solidCount = 0;
            bool openedArched = false;
            TransactionStatus famTxStatus = TransactionStatus.Uninitialized;
            double? actualWidthMm = null, actualHeightMm = null, actualSillMm = null;

            Document fdoc = uiapp.Application.NewFamilyDocument(tplPath);
            try
            {
                // Verify template is genuinely OST_Windows (never silently build a GenericModel window!)
                if (fdoc.OwnerFamily == null || fdoc.OwnerFamily.FamilyCategory == null
                    || fdoc.OwnerFamily.FamilyCategory.Id.IntegerValue != (int)BuiltInCategory.OST_Windows)
                {
                    string gotCat = (fdoc.OwnerFamily != null && fdoc.OwnerFamily.FamilyCategory != null)
                        ? fdoc.OwnerFamily.FamilyCategory.Name : "(unknown)";
                    return new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "error", "Template '" + Path.GetFileName(tplPath) + "' has category '" + gotCat + "', not OST_Windows. Pass a genuine Metric Window / 公制窗 .rft template." }
                    };
                }

                BridgeFailurePreprocessor pre;
                using (var tx = RevitHelpers.StartSafeTx(fdoc, "Build Native OST_Windows Custom Family", out pre))
                {
                    FamilyManager fm = fdoc.FamilyManager;
                    if (fm.CurrentType == null)
                    {
                        fm.NewType(string.Format("{0}x{1}", Math.Round(widthMm), Math.Round(heightMm)));
                    }

                    // 1. Resize native host-wall Opening via FamilyManager and verify read-back!
                    bool wSet = SetFamilyParamMM(fm, new[] { "宽度", "Width", "粗略宽度", "Rough Width" }, widthMm);
                    bool hSet = SetFamilyParamMM(fm, new[] { "高度", "Height", "粗略高度", "Rough Height" }, heightMm);
                    bool sSet = SetFamilyParamMM(fm, new[] { "默认窗台高度", "Default Sill Height", "窗台高度", "Sill Height" }, sillMm);
                    if (!wSet) errors.Add("Failed to set family opening Width parameter on template.");
                    if (!hSet) errors.Add("Failed to set family opening Height parameter on template.");
                    if (!sSet) warnings.Add("Template has no writable Default Sill Height parameter; sill offset applied on geometry.");
                    fdoc.Regenerate();

                    // Read back actual FamilyManager parameter values in mm
                    FamilyType curFt = fm.CurrentType;
                    if (curFt != null)
                    {
                        foreach (FamilyParameter fp in fm.Parameters)
                        {
                            if (fp == null || fp.Definition == null || fp.StorageType != StorageType.Double) continue;
                            double? vFt = curFt.AsDouble(fp);
                            if (!vFt.HasValue) continue;
                            string dn = fp.Definition.Name ?? "";
                            if (!actualWidthMm.HasValue && (string.Equals(dn, "宽度", StringComparison.OrdinalIgnoreCase) || string.Equals(dn, "Width", StringComparison.OrdinalIgnoreCase)))
                                actualWidthMm = Math.Round(RevitHelpers.ToMM(vFt.Value), 1);
                            else if (!actualHeightMm.HasValue && (string.Equals(dn, "高度", StringComparison.OrdinalIgnoreCase) || string.Equals(dn, "Height", StringComparison.OrdinalIgnoreCase)))
                                actualHeightMm = Math.Round(RevitHelpers.ToMM(vFt.Value), 1);
                            else if (!actualSillMm.HasValue && (string.Equals(dn, "默认窗台高度", StringComparison.OrdinalIgnoreCase) || string.Equals(dn, "Default Sill Height", StringComparison.OrdinalIgnoreCase)))
                                actualSillMm = Math.Round(RevitHelpers.ToMM(vFt.Value), 1);
                        }
                    }
                    if (actualWidthMm.HasValue && Math.Abs(actualWidthMm.Value - widthMm) > 2.0)
                        errors.Add(string.Format("Family opening width readback mismatch: requested {0}mm, actual {1}mm.", widthMm, actualWidthMm.Value));
                    if (actualHeightMm.HasValue && Math.Abs(actualHeightMm.Value - heightMm) > 2.0)
                        errors.Add(string.Format("Family opening height readback mismatch: requested {0}mm, actual {1}mm.", heightMm, actualHeightMm.Value));

                    if (errors.Count > 0)
                    {
                        tx.RollBack();
                        return new Dictionary<string, object>
                        {
                            { "ok", false },
                            { "error", string.Join("; ", errors) },
                            { "actual_width_mm", actualWidthMm },
                            { "actual_height_mm", actualHeightMm },
                            { "warnings", warnings }
                        };
                    }

                    // 2. Detect host wall thickness & exterior Y direction dynamically from template RefPlanes
                    Wall hostWall = new FilteredElementCollector(fdoc).OfClass(typeof(Wall)).Cast<Wall>().FirstOrDefault();
                    double wallThickMm = (hostWall != null) ? RevitHelpers.ToMM(hostWall.Width) : 200.0;
                    double extSign = 1.0;
                    foreach (ReferencePlane rp in new FilteredElementCollector(fdoc).OfClass(typeof(ReferencePlane)).Cast<ReferencePlane>())
                    {
                        string rpn = (rp.Name ?? "").Trim();
                        if (rpn.IndexOf("外部", StringComparison.OrdinalIgnoreCase) >= 0
                            || rpn.IndexOf("室外", StringComparison.OrdinalIgnoreCase) >= 0
                            || rpn.IndexOf("Exterior", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            if (Math.Abs(rp.BubbleEnd.Y) > 1e-4)
                            {
                                extSign = rp.BubbleEnd.Y > 0 ? 1.0 : -1.0;
                                break;
                            }
                        }
                    }

                    // 3. Create materials inside family
                    ElementId frameMatId = RevitHelpers.CreateFamilyMaterial(fdoc, "自定义窗框型材", fR, fG, fB, 0);
                    ElementId glassMatId = RevitHelpers.CreateFamilyMaterial(fdoc, "自定义窗中空玻璃", 168, 212, 232, 68);
                    ElementId slabMatId = RevitHelpers.CreateFamilyMaterial(fdoc, "自定义飘窗台板", 230, 226, 218, 0);

                    double halfW = widthMm * 0.5;
                    double z0 = sillMm;
                    double z1 = sillMm + heightMm;
                    double yExt = extSign * (wallThickMm * 0.5);
                    double yInt = -yExt;

                    if (style == "bay_3sided" || style == "bay_rect")
                    {
                        double splayX = (style == "bay_3sided") ? Math.Min(widthMm * 0.24, protrusionMm * 0.85) : 0.0;
                        double yOut = yExt + extSign * protrusionMm;
                        double slabT = 100.0;
                        double slabOut = yOut + extSign * 45.0;
                        double wingOverlap = 30.0;

                        // Bottom sill slab & top roof slab spanning from interior wall face to protruding bay nose
                        var slabPoly = new List<double[]>
                        {
                            new double[] { -halfW - wingOverlap, yInt },
                            new double[] {  halfW + wingOverlap, yInt },
                            new double[] {  halfW + wingOverlap, yExt },
                            new double[] {  halfW - splayX + (splayX > 1 ? 20.0 : wingOverlap), slabOut },
                            new double[] { -halfW + splayX - (splayX > 1 ? 20.0 : wingOverlap), slabOut },
                            new double[] { -halfW - wingOverlap, yExt }
                        };
                        if (AddWindowPolyExtrusion(fdoc, slabPoly, Math.Max(0.0, z0 - slabT), z0, slabMatId) != null) solidCount++;
                        if (AddWindowPolyExtrusion(fdoc, slabPoly, z1, z1 + slabT, slabMatId) != null) solidCount++;

                        // 3 window sash faces: left wing, front center, right wing
                        double p0x = -halfW, p0y = yExt;
                        double p1x = -halfW + splayX, p1y = yOut;
                        double p2x = halfW - splayX, p2y = yOut;
                        double p3x = halfW, p3y = yExt;

                        int frontCols = (cols >= 3) ? Math.Max(1, cols - 2) : Math.Max(1, cols);
                        BuildWindowFaceSash(fdoc, p0x, p0y, p1x, p1y, z0, z1, frameWMm, 75.0, 1, rows, frameMatId, glassMatId, ref solidCount);
                        BuildWindowFaceSash(fdoc, p1x, p1y, p2x, p2y, z0, z1, frameWMm, 75.0, frontCols, rows, frameMatId, glassMatId, ref solidCount);
                        BuildWindowFaceSash(fdoc, p2x, p2y, p3x, p3y, z0, z1, frameWMm, 75.0, 1, rows, frameMatId, glassMatId, ref solidCount);

                        // Corner structural posts at P1 and P2 for crisp mitered bay corners
                        double postR = frameWMm * 0.65;
                        var post1 = new List<double[]>
                        {
                            new double[] { p1x - postR, p1y - postR }, new double[] { p1x + postR, p1y - postR },
                            new double[] { p1x + postR, p1y + postR }, new double[] { p1x - postR, p1y + postR }
                        };
                        var post2 = new List<double[]>
                        {
                            new double[] { p2x - postR, p2y - postR }, new double[] { p2x + postR, p2y - postR },
                            new double[] { p2x + postR, p2y + postR }, new double[] { p2x - postR, p2y + postR }
                        };
                        if (AddWindowPolyExtrusion(fdoc, post1, z0, z1, frameMatId) != null) solidCount++;
                        if (AddWindowPolyExtrusion(fdoc, post2, z0, z1, frameMatId) != null) solidCount++;
                    }
                    else if (style == "arched")
                    {
                        double archR = Math.Min(halfW * 0.96, heightMm * 0.40);
                        double zSpring = z1 - archR;

                        // Try upgrading the template's wall opening to a true arched opening inside a SubTransaction
                        if (hostWall != null && archR > 60.0)
                        {
                            using (SubTransaction st = new SubTransaction(fdoc))
                            {
                                st.Start();
                                try
                                {
                                    var oldOpenings = new FilteredElementCollector(fdoc).OfClass(typeof(Opening)).ToElementIds();
                                    if (oldOpenings.Count > 0) fdoc.Delete(oldOpenings);
                                    CurveArray archOpen = new CurveArray();
                                    XYZ a0 = new XYZ(RevitHelpers.MM(-halfW), 0, RevitHelpers.MM(z0));
                                    XYZ a1 = new XYZ(RevitHelpers.MM(halfW), 0, RevitHelpers.MM(z0));
                                    XYZ a2 = new XYZ(RevitHelpers.MM(halfW), 0, RevitHelpers.MM(zSpring));
                                    XYZ aTop = new XYZ(0, 0, RevitHelpers.MM(z1));
                                    XYZ a3 = new XYZ(RevitHelpers.MM(-halfW), 0, RevitHelpers.MM(zSpring));
                                    archOpen.Append(Line.CreateBound(a0, a1));
                                    archOpen.Append(Line.CreateBound(a1, a2));
                                    archOpen.Append(Arc.Create(a2, a3, aTop));
                                    archOpen.Append(Line.CreateBound(a3, a0));
                                    fdoc.FamilyCreate.NewOpening(hostWall, archOpen);
                                    st.Commit();
                                    openedArched = true;
                                }
                                catch (Exception exArch)
                                {
                                    st.RollBack();
                                    warnings.Add("Arched wall opening fallback to rectangular: " + exArch.Message);
                                }
                            }
                        }

                        // Lower rectangular sash up to springline
                        BuildWindowFaceSash(fdoc, -halfW, 0.0, halfW, 0.0, z0, zSpring, frameWMm, 90.0, cols, Math.Max(1, rows - 1), frameMatId, glassMatId, ref solidCount);

                        // True arched top frame + arched glass extruded along Y (XZ sketch plane)
                        SketchPlane spFrame = SketchPlane.Create(fdoc, Plane.CreateByNormalAndOrigin(XYZ.BasisY, new XYZ(0, RevitHelpers.MM(-45.0), 0)));
                        CurveArray outerArch = new CurveArray();
                        XYZ oL = new XYZ(RevitHelpers.MM(-halfW), RevitHelpers.MM(-45.0), RevitHelpers.MM(zSpring));
                        XYZ oR = new XYZ(RevitHelpers.MM(halfW), RevitHelpers.MM(-45.0), RevitHelpers.MM(zSpring));
                        XYZ oT = new XYZ(0, RevitHelpers.MM(-45.0), RevitHelpers.MM(z1));
                        outerArch.Append(Line.CreateBound(oL, oR));
                        outerArch.Append(Arc.Create(oR, oL, oT));

                        double inHalfW = Math.Max(30.0, halfW - frameWMm);
                        double inZ1 = Math.Max(zSpring + 30.0, z1 - frameWMm);
                        CurveArrArray frameProf = new CurveArrArray();
                        frameProf.Append(outerArch);
                        if (inZ1 > zSpring + frameWMm * 0.5 + 20.0 && inHalfW > 40.0)
                        {
                            CurveArray innerArch = new CurveArray();
                            XYZ iL = new XYZ(RevitHelpers.MM(-inHalfW), RevitHelpers.MM(-45.0), RevitHelpers.MM(zSpring + frameWMm * 0.5));
                            XYZ iR = new XYZ(RevitHelpers.MM(inHalfW), RevitHelpers.MM(-45.0), RevitHelpers.MM(zSpring + frameWMm * 0.5));
                            XYZ iT = new XYZ(0, RevitHelpers.MM(-45.0), RevitHelpers.MM(inZ1));
                            innerArch.Append(Line.CreateBound(iL, iR));
                            innerArch.Append(Arc.Create(iR, iL, iT));
                            frameProf.Append(innerArch);
                        }
                        Extrusion archFrame = fdoc.FamilyCreate.NewExtrusion(true, frameProf, spFrame, RevitHelpers.MM(90.0));
                        if (archFrame != null)
                        {
                            Parameter mp = archFrame.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM);
                            if (mp != null && !mp.IsReadOnly) mp.Set(frameMatId);
                            solidCount++;
                        }

                        SketchPlane spGlass = SketchPlane.Create(fdoc, Plane.CreateByNormalAndOrigin(XYZ.BasisY, new XYZ(0, RevitHelpers.MM(-8.0), 0)));
                        CurveArray glassArch = new CurveArray();
                        XYZ gL = new XYZ(RevitHelpers.MM(-inHalfW), RevitHelpers.MM(-8.0), RevitHelpers.MM(zSpring + frameWMm * 0.5));
                        XYZ gR = new XYZ(RevitHelpers.MM(inHalfW), RevitHelpers.MM(-8.0), RevitHelpers.MM(zSpring + frameWMm * 0.5));
                        XYZ gT = new XYZ(0, RevitHelpers.MM(-8.0), RevitHelpers.MM(inZ1));
                        glassArch.Append(Line.CreateBound(gL, gR));
                        glassArch.Append(Arc.Create(gR, gL, gT));
                        CurveArrArray glassProf = new CurveArrArray();
                        glassProf.Append(glassArch);
                        Extrusion archGlass = fdoc.FamilyCreate.NewExtrusion(true, glassProf, spGlass, RevitHelpers.MM(16.0));
                        if (archGlass != null)
                        {
                            Parameter mp = archGlass.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM);
                            if (mp != null && !mp.IsReadOnly) mp.Set(glassMatId);
                            solidCount++;
                        }
                    }
                    else
                    {
                        // "casement" (or fallback): multi-grid flat window with sill ledge centered in wall
                        BuildWindowFaceSash(fdoc, -halfW, 0.0, halfW, 0.0, z0, z1, frameWMm, 90.0, cols, rows, frameMatId, glassMatId, ref solidCount);
                        var sillPoly = new List<double[]>
                        {
                            new double[] { -halfW - 30.0, yInt - extSign * 30.0 },
                            new double[] {  halfW + 30.0, yInt - extSign * 30.0 },
                            new double[] {  halfW + 30.0, yExt + extSign * 40.0 },
                            new double[] { -halfW - 30.0, yExt + extSign * 40.0 }
                        };
                        if (AddWindowPolyExtrusion(fdoc, sillPoly, Math.Max(0.0, z0 - 40.0), z0, slabMatId) != null) solidCount++;
                    }

                    fdoc.Regenerate();
                    famTxStatus = tx.Commit();
                    if (pre.Warnings.Count > 0) warnings.AddRange(pre.Warnings);
                    if (pre.Errors.Count > 0) errors.AddRange(pre.Errors);
                }

                if (famTxStatus != TransactionStatus.Committed || solidCount <= 0)
                {
                    return new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "error", solidCount <= 0 ? "Custom window produced 0 solid extrusions." : ("Family transaction failed: " + famTxStatus) },
                        { "solids_created", solidCount },
                        { "warnings", warnings },
                        { "failure_errors", errors }
                    };
                }

                SaveAsOptions sao = new SaveAsOptions();
                sao.OverwriteExistingFile = true;
                fdoc.SaveAs(outPath, sao);
            }
            finally
            {
                fdoc.Close(false);
            }

            if (!File.Exists(outPath))
                return new Dictionary<string, object> { { "ok", false }, { "error", "Failed to save custom window .rfa to disk: " + outPath } };

            bool loaded = false;
            int symbolId = -1;
            string symbolName = null;
            string loadedFamilyName = familyName;
            TransactionStatus loadTxStatus = TransactionStatus.Uninitialized;

            if (loadIntoProject)
            {
                if (doc == null)
                {
                    errors.Add("load_into_project=true but no active project document is open (.rfa was saved to disk).");
                }
                else
                {
                    BridgeFailurePreprocessor preLoad;
                    using (var tx = RevitHelpers.StartSafeTx(doc, "Load Native Custom Window RFA", out preLoad))
                    {
                        Family fam = RevitHelpers.SafeLoadFamily(doc, outPath, null, true);
                        if (fam != null)
                        {
                            loadedFamilyName = fam.Name;
                            foreach (ElementId sid in fam.GetFamilySymbolIds())
                            {
                                FamilySymbol sym = doc.GetElement(sid) as FamilySymbol;
                                if (sym != null)
                                {
                                    if (!sym.IsActive) { sym.Activate(); doc.Regenerate(); }
                                    if (!string.IsNullOrEmpty(typeMark))
                                    {
                                        Parameter tm = sym.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK);
                                        if (tm != null && !tm.IsReadOnly) tm.Set(typeMark);
                                    }
                                    symbolId = sym.Id.IntegerValue;
                                    symbolName = sym.Name;
                                    loaded = true;
                                    break;
                                }
                            }
                        }
                        loadTxStatus = tx.Commit();
                        if (preLoad.Warnings.Count > 0) warnings.AddRange(preLoad.Warnings);
                        if (preLoad.Errors.Count > 0) errors.AddRange(preLoad.Errors);
                    }
                    if (loadTxStatus != TransactionStatus.Committed || !loaded || symbolId <= 0)
                    {
                        loaded = false;
                        errors.Add("Saved .rfa to disk, but failed to load FamilySymbol into active project (tx=" + loadTxStatus + ").");
                    }
                }
            }

            bool overallOk = (famTxStatus == TransactionStatus.Committed) && solidCount > 0 && File.Exists(outPath)
                && errors.Count == 0 && (!loadIntoProject || (loaded && symbolId > 0));

            return new Dictionary<string, object>
            {
                { "ok", overallOk },
                { "category", "OST_Windows" },
                { "parametric_mode", "fixed_geometry_per_type" },
                { "style", style },
                { "rfa_path", outPath },
                { "template_used", Path.GetFileName(tplPath) },
                { "family_name", loadedFamilyName },
                { "symbol_id", symbolId },
                { "symbol_name", symbolName },
                { "type_mark", typeMark },
                { "loaded", loaded },
                { "width_mm", actualWidthMm ?? widthMm },
                { "height_mm", actualHeightMm ?? heightMm },
                { "sill_height_mm", actualSillMm ?? sillMm },
                { "protrusion_mm", (style == "bay_3sided" || style == "bay_rect") ? protrusionMm : 0.0 },
                { "arched_opening", openedArched },
                { "solids_created", solidCount },
                { "warnings", warnings },
                { "failure_errors", errors }
            };
        }
    }
}

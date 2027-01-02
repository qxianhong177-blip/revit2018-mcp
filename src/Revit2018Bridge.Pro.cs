using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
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
    // v4.0 + v5.0 Full-Lifecycle BIM Pro Endpoints (C# 5 / Revit 2018 API):
    //   1. /read_linked_cad  — Link/Read DWG/DXF + v5.0 Auto Wall-Centerline Merger & Column Box Detector
    //   2. /create_columns   — Batch native Arch/Structural Columns
    //   3. /create_railing   — Native Balcony/Terrace/Stair Railings
    //   4. /create_section   — Native Architectural Section Views (1-1剖面图)
    //   5. /create_rooms     — Batch Rooms (explicit or auto-detect) + Area Tags
    //   6. /create_schedule  — Native Door/Window/Room/Wall/Column/Beam/Foundation Schedules
    //   7. /create_sheet     — One-Click Sheet Creation + Auto-Layout Viewports
    // =========================================================================
    public partial class BridgeEventHandler
    {
        private class CadLineSeg
        {
            public double X0, Y0, X1, Y1, Len;
            public double Ux, Uy, AngDeg, Perp, T0, T1;
            public string Layer;
        }

        private class CadWallCand
        {
            public double Ux, Uy, AngDeg, MidPerp, T0, T1, ThickMm;
            public string Layer;
        }

        private static bool IsCadNoiseLayer(string layer)
        {
            if (string.IsNullOrEmpty(layer)) return false;
            string u = layer.ToUpperInvariant();
            return u.Contains("AXIS") || u.Contains("DOTE") || u.Contains("GRID") || u.Contains("DIM")
                || u.Contains("TEXT") || u.Contains("ANNO") || u.Contains("FURN") || u.Contains("HATCH")
                || u.Contains("TITLE") || u.Contains("FRAME") || u.Contains("DOOR") || u.Contains("WIN")
                || layer.Contains("轴") || layer.Contains("标注") || layer.Contains("文字") || layer.Contains("家具")
                || layer.Contains("填充") || layer.Contains("图框") || layer.Contains("标题") || layer.Contains("洁具")
                || layer.Contains("门") || layer.Contains("窗");
        }

        private static bool IsCadWallLayer(string layer)
        {
            if (string.IsNullOrEmpty(layer) || IsCadNoiseLayer(layer)) return false;
            string u = layer.ToUpperInvariant();
            return u.Contains("WALL") || layer.Contains("墙");
        }

        private static bool IsCadColLayer(string layer)
        {
            if (string.IsNullOrEmpty(layer) || IsCadNoiseLayer(layer)) return false;
            string u = layer.ToUpperInvariant();
            return u.Contains("COL") || u.Contains("PILLAR") || u.Contains("KZ") || layer.Contains("柱");
        }

        private static CadLineSeg MakeCadSeg(double x0, double y0, double x1, double y1, string layer)
        {
            double dx = x1 - x0, dy = y1 - y0;
            double len = Hypot2D(dx, dy);
            if (len < 1e-3) return null;
            double ux = dx / len, uy = dy / len;
            // Canonicalize direction to half-plane [0, 180 deg)
            if (ux < -1e-6 || (Math.Abs(ux) <= 1e-6 && uy < 0.0))
            {
                ux = -ux; uy = -uy;
            }
            double ang = Math.Atan2(uy, ux) * 180.0 / Math.PI;
            if (ang < 0.0) ang += 180.0;
            if (ang >= 180.0) ang -= 180.0;
            double perp = -uy * x0 + ux * y0;
            double p0t = ux * x0 + uy * y0;
            double p1t = ux * x1 + uy * y1;
            return new CadLineSeg
            {
                X0 = x0, Y0 = y0, X1 = x1, Y1 = y1, Len = len,
                Ux = ux, Uy = uy, AngDeg = ang, Perp = perp,
                T0 = Math.Min(p0t, p1t), T1 = Math.Max(p0t, p1t),
                Layer = layer ?? "0"
            };
        }

        private static List<object> DetectDoubleLineWalls(List<CadLineSeg> allSegs, bool hasExplicitFilter,
            double minThickMm, double maxThickMm, double minLenMm)
        {
            var result = new List<object>();
            if (allSegs == null || allSegs.Count < 2) return result;

            List<CadLineSeg> pool;
            if (hasExplicitFilter)
            {
                pool = allSegs.Where(s => s.Len >= minLenMm).ToList();
            }
            else
            {
                var wallNamed = allSegs.Where(s => s.Len >= minLenMm && IsCadWallLayer(s.Layer)).ToList();
                pool = wallNamed.Count >= 2
                    ? wallNamed
                    : allSegs.Where(s => s.Len >= minLenMm && !IsCadNoiseLayer(s.Layer) && !IsCadColLayer(s.Layer)).ToList();
            }
            if (pool.Count < 2) return result;
            if (pool.Count > 3500)
                pool = pool.OrderByDescending(s => s.Len).Take(3500).ToList();

            // Bucket by quantized orientation (2-degree buckets across [0..180))
            var buckets = new Dictionary<int, List<int>>();
            for (int i = 0; i < pool.Count; i++)
            {
                int b = ((int)Math.Floor(pool[i].AngDeg / 2.0)) % 90;
                List<int> list;
                if (!buckets.TryGetValue(b, out list)) { list = new List<int>(); buckets[b] = list; }
                list.Add(i);
            }

            var rawWalls = new List<CadWallCand>();
            for (int i = 0; i < pool.Count; i++)
            {
                CadLineSeg a = pool[i];
                int b = ((int)Math.Floor(a.AngDeg / 2.0)) % 90;
                int[] checkBuckets = new int[] { (b + 89) % 90, b, (b + 1) % 90 };

                // Track ALL valid parallel partners on the +perp side and -perp side (so split door/window wall
                // segments facing one continuous wall are ALL paired instead of dropping segments beyond the first!)
                var posCands = new List<Tuple<int, double, double, double>>();
                var negCands = new List<Tuple<int, double, double, double>>();

                for (int bi = 0; bi < checkBuckets.Length; bi++)
                {
                    List<int> idxs;
                    if (!buckets.TryGetValue(checkBuckets[bi], out idxs)) continue;
                    for (int k = 0; k < idxs.Count; k++)
                    {
                        int j = idxs[k];
                        if (j <= i) continue;
                        CadLineSeg segB = pool[j];
                        if (!string.Equals(a.Layer, segB.Layer, StringComparison.OrdinalIgnoreCase)) continue;
                        double dAng = Math.Abs(a.AngDeg - segB.AngDeg);
                        if (dAng > 90.0) dAng = 180.0 - dAng;
                        if (dAng > 2.5) continue;

                        double signedPerp = (-a.Uy * segB.X0 + a.Ux * segB.Y0) - a.Perp;
                        double dist = Math.Abs(signedPerp);
                        if (dist < minThickMm || dist > maxThickMm) continue;

                        double bt0 = a.Ux * segB.X0 + a.Uy * segB.Y0;
                        double bt1 = a.Ux * segB.X1 + a.Uy * segB.Y1;
                        double ov0 = Math.Max(a.T0, Math.Min(bt0, bt1));
                        double ov1 = Math.Min(a.T1, Math.Max(bt0, bt1));
                        if (ov1 - ov0 < minLenMm) continue;

                        if (signedPerp > 0.0) posCands.Add(Tuple.Create(j, dist, ov0, ov1));
                        else negCands.Add(Tuple.Create(j, dist, ov0, ov1));
                    }
                }

                List<Tuple<int, double, double, double>>[] sides = new List<Tuple<int, double, double, double>>[] { posCands, negCands };
                for (int si = 0; si < sides.Length; si++)
                {
                    var side = sides[si];
                    if (side.Count == 0) continue;
                    side.Sort((u, v) => u.Item2.CompareTo(v.Item2));
                    double minSideDist = side[0].Item2;
                    var covered = new List<Tuple<double, double>>();
                    for (int ci = 0; ci < side.Count; ci++)
                    {
                        var c = side[ci];
                        if (c.Item2 > minSideDist + 15.0) break;
                        double ov0 = c.Item3, ov1 = c.Item4;
                        bool dupSpan = false;
                        for (int cv = 0; cv < covered.Count; cv++)
                        {
                            double inter = Math.Min(ov1, covered[cv].Item2) - Math.Max(ov0, covered[cv].Item1);
                            if (inter > 0.5 * (ov1 - ov0)) { dupSpan = true; break; }
                        }
                        if (dupSpan) continue;
                        covered.Add(Tuple.Create(ov0, ov1));
                        CadLineSeg segB = pool[c.Item1];
                        double perpB = -a.Uy * segB.X0 + a.Ux * segB.Y0;
                        double thick = Math.Abs(perpB - a.Perp);
                        rawWalls.Add(new CadWallCand
                        {
                            Ux = a.Ux, Uy = a.Uy, AngDeg = a.AngDeg,
                            MidPerp = 0.5 * (a.Perp + perpB),
                            T0 = ov0, T1 = ov1, ThickMm = thick,
                            Layer = a.Layer
                        });
                    }
                }
            }

            // Merge collinear overlapping/adjacent wall centerlines of matching thickness
            var merged = new List<CadWallCand>();
            var used = new bool[rawWalls.Count];
            for (int i = 0; i < rawWalls.Count; i++)
            {
                if (used[i]) continue;
                used[i] = true;
                CadWallCand seed = rawWalls[i];
                var group = new List<CadWallCand> { seed };

                for (int j = i + 1; j < rawWalls.Count; j++)
                {
                    if (used[j]) continue;
                    CadWallCand cand = rawWalls[j];
                    double dAng = Math.Abs(seed.AngDeg - cand.AngDeg);
                    if (dAng > 90.0) dAng = 180.0 - dAng;
                    if (dAng > 2.5) continue;
                    // Check signed perp difference using seed's basis
                    double cx0 = cand.Ux * cand.T0 - cand.Uy * cand.MidPerp;
                    double cy0 = cand.Uy * cand.T0 + cand.Ux * cand.MidPerp;
                    double candPerpInSeed = -seed.Uy * cx0 + seed.Ux * cy0;
                    if (Math.Abs(candPerpInSeed - seed.MidPerp) > 20.0) continue;
                    if (Math.Abs(cand.ThickMm - seed.ThickMm) > 25.0) continue;

                    double cx1 = cand.Ux * cand.T1 - cand.Uy * cand.MidPerp;
                    double cy1 = cand.Uy * cand.T1 + cand.Ux * cand.MidPerp;
                    double nt0 = seed.Ux * cx0 + seed.Uy * cy0;
                    double nt1 = seed.Ux * cx1 + seed.Uy * cy1;
                    group.Add(new CadWallCand
                    {
                        Ux = seed.Ux, Uy = seed.Uy, AngDeg = seed.AngDeg,
                        MidPerp = candPerpInSeed,
                        T0 = Math.Min(nt0, nt1), T1 = Math.Max(nt0, nt1),
                        ThickMm = cand.ThickMm, Layer = seed.Layer
                    });
                    used[j] = true;
                }

                group.Sort((x, y) => x.T0.CompareTo(y.T0));
                CadWallCand cur = group[0];
                double thickSum = cur.ThickMm; int thickCnt = 1;
                for (int g = 1; g < group.Count; g++)
                {
                    if (group[g].T0 <= cur.T1 + 30.0)
                    {
                        cur.T1 = Math.Max(cur.T1, group[g].T1);
                        thickSum += group[g].ThickMm; thickCnt++;
                    }
                    else
                    {
                        cur.ThickMm = thickSum / thickCnt;
                        merged.Add(cur);
                        cur = group[g];
                        thickSum = cur.ThickMm; thickCnt = 1;
                    }
                }
                cur.ThickMm = thickSum / thickCnt;
                merged.Add(cur);
            }

            foreach (CadWallCand w in merged.OrderByDescending(x => x.T1 - x.T0).Take(300))
            {
                double len = w.T1 - w.T0;
                if (len < minLenMm) continue;
                double x0 = w.Ux * w.T0 - w.Uy * w.MidPerp;
                double y0 = w.Uy * w.T0 + w.Ux * w.MidPerp;
                double x1 = w.Ux * w.T1 - w.Uy * w.MidPerp;
                double y1 = w.Uy * w.T1 + w.Ux * w.MidPerp;
                double stdThick = Math.Round(w.ThickMm / 5.0) * 5.0;
                result.Add(new Dictionary<string, object>
                {
                    { "p0", new double[] { Math.Round(x0, 1), Math.Round(y0, 1) } },
                    { "p1", new double[] { Math.Round(x1, 1), Math.Round(y1, 1) } },
                    { "thickness_mm", stdThick },
                    { "raw_thickness_mm", Math.Round(w.ThickMm, 1) },
                    { "length_mm", Math.Round(len, 1) },
                    { "layer", w.Layer }
                });
            }
            return result;
        }

        private static bool TryExtractRectColumn(double[][] pts4, string layer, double minColMm, double maxColMm,
            out double cx, out double cy, out double wMm, out double dMm, out double rotDeg)
        {
            cx = 0; cy = 0; wMm = 0; dMm = 0; rotDeg = 0;
            if (pts4 == null || pts4.Length != 4) return false;
            double[] lens = new double[4];
            double[][] dirs = new double[4][];
            for (int i = 0; i < 4; i++)
            {
                double[] a = pts4[i], b = pts4[(i + 1) % 4];
                double dx = b[0] - a[0], dy = b[1] - a[1];
                double l = Hypot2D(dx, dy);
                if (l < minColMm || l > maxColMm) return false;
                lens[i] = l;
                dirs[i] = new double[] { dx / l, dy / l };
            }
            if (Math.Abs(lens[0] - lens[2]) > 20.0 || Math.Abs(lens[1] - lens[3]) > 20.0) return false;
            for (int i = 0; i < 4; i++)
            {
                double dot = dirs[i][0] * dirs[(i + 1) % 4][0] + dirs[i][1] * dirs[(i + 1) % 4][1];
                if (Math.Abs(dot) > 0.08) return false; // Must be 90 deg +/- 4.5 deg
            }
            cx = 0.25 * (pts4[0][0] + pts4[1][0] + pts4[2][0] + pts4[3][0]);
            cy = 0.25 * (pts4[0][1] + pts4[1][1] + pts4[2][1] + pts4[3][1]);

            // Align primary width edge closer to X-axis
            double ang0 = Math.Atan2(dirs[0][1], dirs[0][0]) * 180.0 / Math.PI;
            while (ang0 < -45.0) ang0 += 180.0;
            while (ang0 >= 135.0) ang0 -= 180.0;
            if (ang0 <= 45.0)
            {
                wMm = Math.Round(0.5 * (lens[0] + lens[2]) / 5.0) * 5.0;
                dMm = Math.Round(0.5 * (lens[1] + lens[3]) / 5.0) * 5.0;
                rotDeg = Math.Abs(ang0) < 1.5 ? 0.0 : Math.Round(ang0, 1);
            }
            else
            {
                wMm = Math.Round(0.5 * (lens[1] + lens[3]) / 5.0) * 5.0;
                dMm = Math.Round(0.5 * (lens[0] + lens[2]) / 5.0) * 5.0;
                double r2 = ang0 - 90.0;
                rotDeg = Math.Abs(r2) < 1.5 ? 0.0 : Math.Round(r2, 1);
            }
            return true;
        }

        private static List<object> DetectRectangularColumns(List<CadLineSeg> allSegs, List<Tuple<string, List<double[]>>> rawPolys,
            bool hasExplicitFilter, double minColMm, double maxColMm)
        {
            var foundCenters = new List<double[]>();
            var colsOut = new List<object>();

            Action<double, double, double, double, double, string> tryAddCol = (cx, cy, wMm, dMm, rotDeg, layer) =>
            {
                if (foundCenters.Any(c => Hypot2D(c[0] - cx, c[1] - cy) < 80.0)) return;
                foundCenters.Add(new double[] { cx, cy });
                colsOut.Add(new Dictionary<string, object>
                {
                    { "x_mm", Math.Round(cx, 1) },
                    { "y_mm", Math.Round(cy, 1) },
                    { "width_mm", wMm },
                    { "depth_mm", dMm },
                    { "rotate_deg", rotDeg },
                    { "layer", layer }
                });
            };

            bool anyColNamed = allSegs.Any(s => IsCadColLayer(s.Layer))
                || (rawPolys != null && rawPolys.Any(p => IsCadColLayer(p.Item1)));

            // Pass A: Direct closed 4-edge PolyLine rectangles
            if (rawPolys != null)
            {
                foreach (var pl in rawPolys)
                {
                    string lyr = pl.Item1;
                    if (!hasExplicitFilter && anyColNamed && !IsCadColLayer(lyr)) continue;
                    if (!hasExplicitFilter && !anyColNamed && IsCadNoiseLayer(lyr)) continue;
                    List<double[]> pts = pl.Item2;
                    if (pts == null) continue;
                    double[][] quad = null;
                    if (pts.Count == 5 && Hypot2D(pts[0][0] - pts[4][0], pts[0][1] - pts[4][1]) < 20.0)
                        quad = new double[][] { pts[0], pts[1], pts[2], pts[3] };
                    else if (pts.Count == 4)
                        quad = new double[][] { pts[0], pts[1], pts[2], pts[3] };
                    if (quad == null) continue;

                    double cx, cy, wMm, dMm, rot;
                    if (TryExtractRectColumn(quad, lyr, minColMm, maxColMm, out cx, out cy, out wMm, out dMm, out rot))
                        tryAddCol(cx, cy, wMm, dMm, rot, lyr);
                }
            }

            // Pass B: 4-cycles in vertex-snapped adjacency graph of short line segments per layer
            var candSegs = allSegs.Where(s =>
                s.Len >= minColMm && s.Len <= maxColMm &&
                (hasExplicitFilter || (anyColNamed ? IsCadColLayer(s.Layer) : !IsCadNoiseLayer(s.Layer))))
                .Take(2500).ToList();

            foreach (var grp in candSegs.GroupBy(s => s.Layer, StringComparer.OrdinalIgnoreCase))
            {
                var nodeMap = new Dictionary<string, int>();
                var nodePts = new List<double[]>();
                var adj = new List<HashSet<int>>();

                Func<double, double, int> getNode = (x, y) =>
                {
                    long gx = (long)Math.Round(x / 15.0);
                    long gy = (long)Math.Round(y / 15.0);
                    string k = gx + ":" + gy;
                    int idx;
                    if (!nodeMap.TryGetValue(k, out idx))
                    {
                        idx = nodePts.Count;
                        nodeMap[k] = idx;
                        nodePts.Add(new double[] { x, y });
                        adj.Add(new HashSet<int>());
                    }
                    return idx;
                };

                foreach (CadLineSeg s in grp)
                {
                    int u = getNode(s.X0, s.Y0);
                    int v = getNode(s.X1, s.Y1);
                    if (u != v) { adj[u].Add(v); adj[v].Add(u); }
                }

                // Detect canonical 4-cycles a-b-c-d-a (a smallest node id, b < d)
                int nNodes = nodePts.Count;
                for (int a = 0; a < nNodes && colsOut.Count < 200; a++)
                {
                    if (adj[a].Count < 2) continue;
                    var nbrsA = adj[a].Where(x => x > a).OrderBy(x => x).ToList();
                    for (int ib = 0; ib < nbrsA.Count; ib++)
                    {
                        int b = nbrsA[ib];
                        for (int id = ib + 1; id < nbrsA.Count; id++)
                        {
                            int d = nbrsA[id];
                            foreach (int c in adj[b])
                            {
                                if (c <= a || c == d) continue;
                                if (!adj[d].Contains(c)) continue;
                                double[][] quad = new double[][] { nodePts[a], nodePts[b], nodePts[c], nodePts[d] };
                                double cx, cy, wMm, dMm, rot;
                                if (TryExtractRectColumn(quad, grp.Key, minColMm, maxColMm, out cx, out cy, out wMm, out dMm, out rot))
                                    tryAddCol(cx, cy, wMm, dMm, rot, grp.Key);
                            }
                        }
                    }
                }
            }

            return colsOut.Take(200).ToList();
        }

        // =====================================================================
        // 1. READ LINKED / IMPORTED CAD (.dwg / .dxf) GEOMETRY, LAYERS & v5.0 WALL/COL RECOGNITION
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
            bool autoRecognize = payload.ContainsKey("auto_recognize") ? GetBool(payload, "auto_recognize", true) : true;
            bool detectWalls = GetBool(payload, "detect_walls", autoRecognize);
            bool detectColumns = GetBool(payload, "detect_columns", autoRecognize);
            double minWallThickMm = GetDouble(payload, "min_wall_thickness_mm", 90.0);
            double maxWallThickMm = GetDouble(payload, "max_wall_thickness_mm", 400.0);
            double minWallLenMm = GetDouble(payload, "min_wall_length_mm", 300.0);
            double minColMm = GetDouble(payload, "min_col_size_mm", 180.0);
            double maxColMm = GetDouble(payload, "max_col_size_mm", 1500.0);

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
                string unitStr = (GetString(payload, "import_unit", "auto") ?? "auto").Trim().ToLowerInvariant();
                ImportUnit impUnit;
                if (unitStr == "auto" || unitStr == "default") impUnit = ImportUnit.Default;
                else if (unitStr == "mm" || unitStr == "millimeter") impUnit = ImportUnit.Millimeter;
                else if (unitStr == "cm" || unitStr == "centimeter") impUnit = ImportUnit.Centimeter;
                else if (unitStr == "m" || unitStr == "meter") impUnit = ImportUnit.Meter;
                else if (unitStr == "in" || unitStr == "inch") impUnit = ImportUnit.Inch;
                else if (unitStr == "ft" || unitStr == "foot") impUnit = ImportUnit.Foot;
                else return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "Unsupported import_unit '" + unitStr + "'. Allowed: auto, mm, cm, m, in, ft." } };
                TransactionStatus linkTxStatus = TransactionStatus.Uninitialized;
                using (var tx = RevitHelpers.StartSafeTx(doc, "Link CAD Drawing", out pre))
                {
                    DWGImportOptions opts = new DWGImportOptions();
                    opts.Unit = impUnit;
                    opts.Placement = ImportPlacement.Origin;
                    opts.ThisViewOnly = false;
                    opts.ColorMode = ImportColorMode.Preserved;
                    bool linked = doc.Link(dwgPath, opts, targetView, out linkId);
                    if (!linked || linkId == null || linkId == ElementId.InvalidElementId)
                    {
                        tx.RollBack();
                        return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "Failed to link CAD file: " + dwgPath }, { "warnings", pre.Warnings }, { "failure_errors", pre.Errors } };
                    }
                    doc.Regenerate();
                    linkTxStatus = tx.Commit();
                }
                warnings.AddRange(pre.Warnings);
                if (linkTxStatus != TransactionStatus.Committed)
                    return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "tx_status", linkTxStatus.ToString() }, { "error", "Link CAD transaction failed: " + linkTxStatus }, { "warnings", warnings }, { "failure_errors", pre.Errors } };
                cadInst = doc.GetElement(linkId) as ImportInstance;
                if (cadInst == null)
                    return new Dictionary<string, object> { { "ok", false }, { "committed", true }, { "linked_element_id", linkId.IntegerValue }, { "error", "Linked CAD transaction committed, but ImportInstance could not be read back (id=" + linkId.IntegerValue + ")." }, { "warnings", warnings } };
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

            // Traverse CAD geometry & accumulate layer statistics + segments + v5.0 recognition pools
            var layerStats = new Dictionary<string, double[]>(StringComparer.OrdinalIgnoreCase); // [lines, arcs, totalLenM]
            var segs = new List<object>();
            var rawLinePool = new List<CadLineSeg>();
            var rawPolyPool = new List<Tuple<string, List<double[]>>>();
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

                            if (layerPass)
                            {
                                if (len >= 100.0)
                                {
                                    CadLineSeg cseg = MakeCadSeg(x0, y0, x1, y1, layer);
                                    if (cseg != null) rawLinePool.Add(cseg);
                                }
                                if (len >= minLenMm)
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
                            if (layerPass && coords.Count >= 4 && coords.Count <= 6)
                            {
                                var pPts = new List<double[]>();
                                for (int pi = 0; pi < coords.Count; pi++)
                                    pPts.Add(new double[] { RevitHelpers.ToMM(coords[pi].X), RevitHelpers.ToMM(coords[pi].Y) });
                                rawPolyPool.Add(Tuple.Create(layer, pPts));
                            }
                            for (int i = 0; i + 1 < coords.Count; i++)
                            {
                                double x0 = RevitHelpers.ToMM(coords[i].X), y0 = RevitHelpers.ToMM(coords[i].Y);
                                double x1 = RevitHelpers.ToMM(coords[i + 1].X), y1 = RevitHelpers.ToMM(coords[i + 1].Y);
                                double len = Hypot2D(x1 - x0, y1 - y0);
                                stat[0] += 1;
                                stat[2] += len / 1000.0;
                                minX = Math.Min(minX, Math.Min(x0, x1)); maxX = Math.Max(maxX, Math.Max(x0, x1));
                                minY = Math.Min(minY, Math.Min(y0, y1)); maxY = Math.Max(maxY, Math.Max(y0, y1));
                                if (layerPass)
                                {
                                    if (len >= 100.0)
                                    {
                                        CadLineSeg cseg = MakeCadSeg(x0, y0, x1, y1, layer);
                                        if (cseg != null) rawLinePool.Add(cseg);
                                    }
                                    if (len >= minLenMm)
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

            bool hasExplicitLayerFilter = layerFilters.Count > 0;
            var detectedWalls = detectWalls
                ? DetectDoubleLineWalls(rawLinePool, hasExplicitLayerFilter, minWallThickMm, maxWallThickMm, minWallLenMm)
                : new List<object>();
            var detectedCols = detectColumns
                ? DetectRectangularColumns(rawLinePool, rawPolyPool, hasExplicitLayerFilter, minColMm, maxColMm)
                : new List<object>();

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
                { "detected_walls_count", detectedWalls.Count },
                { "detected_walls", detectedWalls },
                { "detected_columns_count", detectedCols.Count },
                { "detected_columns", detectedCols },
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
            bool defStructural = GetBool(payload, "structural", false);
            string rectRfa = GetString(payload, "rect_rfa_path", null);
            string roundRfa = GetString(payload, "round_rfa_path", null);
            string structRectRfa = GetString(payload, "struct_rect_rfa_path", null);
            string structRoundRfa = GetString(payload, "struct_round_rfa_path", null);

            var createdIds = new List<ElementId>();
            var colsOut = new List<object>();
            var failedCols = new List<object>();

            BridgeFailurePreprocessor pre;
            TransactionStatus txStatus = TransactionStatus.Uninitialized;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Create Columns Batch", out pre))
            {
                for (int colIdx = 0; colIdx < items.Count; colIdx++)
                {
                    var it = items[colIdx];
                    double xMm = GetDouble(it, "x_mm", 0.0);
                    double yMm = GetDouble(it, "y_mm", 0.0);
                    string bLvName = GetString(it, "base_level", defBaseLv);
                    string tLvName = GetString(it, "top_level", defTopLv);
                    double baseOffMm = GetDouble(it, "base_offset_mm", 0.0);
                    double topOffMm = GetDouble(it, "top_offset_mm", 0.0);
                    double rotDeg = GetDouble(it, "rotate_deg", 0.0);
                    bool isStruct = GetBool(it, "structural", defStructural);
                    string shape = GetString(it, "shape", defShape);
                    string typeMark = GetString(it, "type_mark", null);
                    string instMark = GetString(it, "mark", null);
                    int symIdInt = GetInt(it, "symbol_id", -1);
                    string famName = GetString(it, "family_name", null);
                    double? wMm = GetNullableDouble(it, "width_mm");
                    double? dMm = GetNullableDouble(it, "depth_mm");
                    double? diaMm = GetNullableDouble(it, "diameter_mm");

                    using (SubTransaction st = new SubTransaction(doc))
                    {
                        st.Start();
                        try
                        {
                            // Strict level resolution: never silently fall back to 1F/F1 when caller specifies a missing level!
                            Level lvBase = RevitHelpers.GetLevel(doc, bLvName);
                            if (lvBase == null) throw new Exception("Base level not found: " + bLvName);
                            Level lvTop = null;
                            if (!string.IsNullOrEmpty(tLvName))
                            {
                                lvTop = RevitHelpers.GetLevel(doc, tLvName);
                                if (lvTop == null) throw new Exception("Top level not found: " + tLvName);
                            }

                            FamilySymbol sym = null;
                            if (symIdInt > 0)
                            {
                                sym = doc.GetElement(new ElementId(symIdInt)) as FamilySymbol;
                                if (sym == null) throw new Exception("Column symbol_id not found: " + symIdInt);
                                int catId = sym.Category != null ? sym.Category.Id.IntegerValue : 0;
                                bool validCat = isStruct
                                    ? (catId == (int)BuiltInCategory.OST_StructuralColumns)
                                    : (catId == (int)BuiltInCategory.OST_Columns || catId == (int)BuiltInCategory.OST_StructuralColumns);
                                if (!validCat)
                                    throw new Exception(string.Format("symbol_id={0} belongs to category '{1}', not {2}.",
                                        symIdInt, sym.Category != null ? sym.Category.Name : "(none)",
                                        isStruct ? "OST_StructuralColumns" : "OST_Columns/OST_StructuralColumns"));
                            }

                            var colCats = new ElementMulticategoryFilter(isStruct
                                ? new BuiltInCategory[] { BuiltInCategory.OST_StructuralColumns }
                                : new BuiltInCategory[] { BuiltInCategory.OST_Columns, BuiltInCategory.OST_StructuralColumns });
                            if (sym == null)
                            {
                                var loadedCols = new FilteredElementCollector(doc).WherePasses(colCats).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>().ToList();
                                if (!string.IsNullOrEmpty(famName))
                                {
                                    // Exact case-insensitive match only (prevents wrong family selection via substring)
                                    sym = loadedCols.FirstOrDefault(s => string.Equals(s.FamilyName, famName, StringComparison.OrdinalIgnoreCase) || string.Equals(s.Name, famName, StringComparison.OrdinalIgnoreCase));
                                    if (sym == null)
                                    {
                                        var sugg = loadedCols.Where(s => s.FamilyName.IndexOf(famName, StringComparison.OrdinalIgnoreCase) >= 0 || s.Name.IndexOf(famName, StringComparison.OrdinalIgnoreCase) >= 0)
                                            .Take(5).Select(s => s.FamilyName + "::" + s.Name).ToList();
                                        string sMsg = sugg.Count > 0 ? (" Suggestions: " + string.Join(", ", sugg)) : "";
                                        throw new Exception("Column family_name not found (exact match required): " + famName + sMsg);
                                    }
                                }
                                else
                                {
                                    bool wantRound = string.Equals(shape, "round", StringComparison.OrdinalIgnoreCase) || diaMm.HasValue;
                                    sym = loadedCols.FirstOrDefault(s => wantRound
                                        ? (s.FamilyName.Contains("圆") || s.FamilyName.IndexOf("Round", StringComparison.OrdinalIgnoreCase) >= 0)
                                        : (s.FamilyName.Contains("矩") || s.FamilyName.Contains("正方") || s.FamilyName.Contains("方") || s.FamilyName.IndexOf("Rect", StringComparison.OrdinalIgnoreCase) >= 0));
                                    if (sym == null)
                                    {
                                        string tryRfa = isStruct
                                            ? (wantRound ? (structRoundRfa ?? roundRfa) : (structRectRfa ?? rectRfa))
                                            : (wantRound ? roundRfa : rectRfa);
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

                            // Optional parametric resize into a safe unshared/matching duplicated type + verify SetMM!
                            if (wMm.HasValue || dMm.HasValue || diaMm.HasValue)
                            {
                                double targetD = dMm.GetValueOrDefault(wMm.GetValueOrDefault(400));
                                string baseTName = diaMm.HasValue
                                    ? string.Format(CultureInfo.InvariantCulture, "D{0:0.##}", diaMm.Value)
                                    : string.Format(CultureInfo.InvariantCulture, "{0:0.##}x{1:0.##}", wMm.GetValueOrDefault(400), targetD);
                                string newTName = !string.IsNullOrEmpty(typeMark) ? (typeMark + "_" + baseTName) : baseTName;
                                bool dupCreated;
                                Func<FamilySymbol, bool> matchCol = (cand) =>
                                {
                                    if (diaMm.HasValue)
                                    {
                                        Parameter pd = cand.LookupParameter("直径") ?? cand.LookupParameter("Diameter");
                                        Parameter pr = cand.LookupParameter("半径") ?? cand.LookupParameter("Radius");
                                        if (pd != null && pd.StorageType == StorageType.Double)
                                        {
                                            if (Math.Abs(RevitHelpers.ToMM(pd.AsDouble()) - diaMm.Value) > 0.5) return false;
                                        }
                                        else if (pr != null && pr.StorageType == StorageType.Double)
                                        {
                                            if (Math.Abs(RevitHelpers.ToMM(pr.AsDouble()) - diaMm.Value * 0.5) > 0.5) return false;
                                        }
                                        else return false;
                                    }
                                    if (wMm.HasValue)
                                    {
                                        Parameter pw = cand.LookupParameter("宽度") ?? cand.LookupParameter("Width") ?? cand.LookupParameter("b");
                                        if (pw == null || pw.StorageType != StorageType.Double || Math.Abs(RevitHelpers.ToMM(pw.AsDouble()) - wMm.Value) > 0.01) return false;
                                    }
                                    if (dMm.HasValue || wMm.HasValue)
                                    {
                                        Parameter pdp = cand.LookupParameter("深度") ?? cand.LookupParameter("Depth") ?? cand.LookupParameter("高度") ?? cand.LookupParameter("h");
                                        if (pdp != null && pdp.StorageType == StorageType.Double && Math.Abs(RevitHelpers.ToMM(pdp.AsDouble()) - targetD) > 0.01) return false;
                                    }
                                    if (!string.IsNullOrEmpty(typeMark))
                                    {
                                        Parameter ptmC = cand.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK);
                                        if (ptmC == null || !string.Equals(ptmC.AsString() ?? "", typeMark, StringComparison.OrdinalIgnoreCase)) return false;
                                    }
                                    return true;
                                };
                                bool reusedInUseCol;
                                FamilySymbol dupSym = RevitHelpers.DupOrGetForEdit(doc, sym.Id.IntegerValue, newTName, matchCol, out dupCreated, out reusedInUseCol);
                                if (dupSym == null) throw new Exception("Failed to duplicate column FamilySymbol '" + sym.Name + "' to '" + newTName + "'.");
                                sym = dupSym;
                                if (!reusedInUseCol)
                                {
                                    if (diaMm.HasValue)
                                    {
                                        bool okDia = RevitHelpers.SetMM(sym, "直径", diaMm.Value)
                                            || RevitHelpers.SetMM(sym, "Diameter", diaMm.Value)
                                            || RevitHelpers.SetMM(sym, "半径", diaMm.Value * 0.5)
                                            || RevitHelpers.SetMM(sym, "Radius", diaMm.Value * 0.5);
                                        if (!okDia) throw new Exception("Column family '" + sym.FamilyName + "' has no writable diameter/radius parameter.");
                                    }
                                    if (wMm.HasValue)
                                    {
                                        bool okW = RevitHelpers.SetMM(sym, "宽度", wMm.Value)
                                            || RevitHelpers.SetMM(sym, "Width", wMm.Value)
                                            || RevitHelpers.SetMM(sym, "b", wMm.Value);
                                        if (!okW) throw new Exception("Column family '" + sym.FamilyName + "' has no writable width/b parameter.");
                                    }
                                    if (dMm.HasValue || wMm.HasValue)
                                    {
                                        bool okD = RevitHelpers.SetMM(sym, "深度", targetD)
                                            || RevitHelpers.SetMM(sym, "Depth", targetD)
                                            || RevitHelpers.SetMM(sym, "高度", targetD)
                                            || RevitHelpers.SetMM(sym, "h", targetD);
                                        if (!okD && dMm.HasValue) throw new Exception("Column family '" + sym.FamilyName + "' has no writable depth/h parameter.");
                                    }
                                }
                            }
                            if (!string.IsNullOrEmpty(typeMark))
                            {
                                Parameter ptm = sym.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK);
                                string curTm = ptm != null ? (ptm.AsString() ?? "") : "";
                                if (!string.Equals(curTm, typeMark, StringComparison.OrdinalIgnoreCase))
                                {
                                    bool reusedInUseTm = false;
                                    if (!string.IsNullOrEmpty(curTm) || RevitHelpers.IsSymbolInUse(doc, sym.Id))
                                    {
                                        bool tmDup;
                                        Func<FamilySymbol, bool> matchTm = (cand) =>
                                        {
                                            Parameter cp = cand.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK);
                                            return cp != null && string.Equals(cp.AsString() ?? "", typeMark, StringComparison.OrdinalIgnoreCase);
                                        };
                                        FamilySymbol tmSym = RevitHelpers.DupOrGetForEdit(doc, sym.Id.IntegerValue, sym.Name + "_" + typeMark, matchTm, out tmDup, out reusedInUseTm);
                                        if (tmSym == null)
                                            throw new Exception("Failed to duplicate shared column symbol '" + sym.Name + "' before setting type_mark '" + typeMark + "'.");
                                        sym = tmSym;
                                        ptm = sym.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK);
                                    }
                                    if (!reusedInUseTm && (ptm == null || ptm.IsReadOnly || !ptm.Set(typeMark)))
                                        throw new Exception("Failed to set type_mark '" + typeMark + "' on column symbol '" + sym.Name + "'.");
                                }
                            }
                            if (!sym.IsActive)
                            {
                                sym.Activate();
                                doc.Regenerate();
                            }

                            StructuralType stType = (isStruct || (sym.Category != null && sym.Category.Id.IntegerValue == (int)BuiltInCategory.OST_StructuralColumns))
                                ? StructuralType.Column
                                : StructuralType.NonStructural;
                            XYZ pt = new XYZ(RevitHelpers.MM(xMm), RevitHelpers.MM(yMm), lvBase.Elevation);
                            FamilyInstance fi = doc.Create.NewFamilyInstance(pt, sym, lvBase, stType);

                            if (!string.IsNullOrEmpty(instMark))
                            {
                                Parameter pm = fi.get_Parameter(BuiltInParameter.ALL_MODEL_MARK);
                                if (pm != null && !pm.IsReadOnly) try { pm.Set(instMark); } catch { }
                            }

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

                            if (st.Commit() != TransactionStatus.Committed)
                                throw new Exception("Column SubTransaction did not commit.");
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
                        catch (Exception exCol)
                        {
                            if (st.GetStatus() == TransactionStatus.Started) st.RollBack();
                            failedCols.Add(new Dictionary<string, object> { { "index", colIdx }, { "x_mm", xMm }, { "y_mm", yMm }, { "error", exCol.Message } });
                        }
                    }
                }

                if (createdIds.Count > 0)
                {
                    TagBatch(doc, createdIds, batchId);
                    doc.Regenerate();
                    txStatus = tx.Commit();
                }
                else
                {
                    tx.RollBack();
                }
            }

            bool committedCols = (txStatus == TransactionStatus.Committed);
            var aliveColIds = committedCols ? createdIds.Where(id => doc.GetElement(id) != null).ToList() : new List<ElementId>();
            if (committedCols && aliveColIds.Count > 0) RecordCommittedBatch(doc, batchId, aliveColIds);
            return new Dictionary<string, object>
            {
                { "ok", committedCols && pre.Errors.Count == 0 && failedCols.Count == 0 && aliveColIds.Count > 0 },
                { "committed", committedCols },
                { "tx_status", txStatus.ToString() },
                { "batch_id", batchId },
                { "created_count", aliveColIds.Count },
                { "failed_count", failedCols.Count },
                { "succeeded_ids", aliveColIds.Select(x => x.IntegerValue).ToList() },
                { "columns", colsOut },
                { "failed_columns", failedCols },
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

            string batchId = MakeBatchId(doc, payload, "rail");
            int stairIdInt = GetInt(payload, "stair_id", -1);
            string rtName = GetString(payload, "railing_type", null);
            string lvName = GetString(payload, "level", "2F");
            bool closed = GetBool(payload, "closed", false);
            double offsetMm = GetDouble(payload, "offset_mm", 0.0);

            var allRTypes = new FilteredElementCollector(doc).OfClass(typeof(RailingType)).Cast<RailingType>().ToList();
            if (allRTypes.Count == 0)
                return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "No RailingType found in document." } };
            RailingType rType;
            bool railingTypeDefaulted = false;
            var railWarns = new List<string>();
            if (!string.IsNullOrEmpty(rtName))
            {
                rType = allRTypes.FirstOrDefault(x => string.Equals(x.Name, rtName, StringComparison.OrdinalIgnoreCase));
                if (rType == null)
                {
                    var sugg = allRTypes.Where(x => x.Name.IndexOf(rtName, StringComparison.OrdinalIgnoreCase) >= 0).Select(x => x.Name).ToList();
                    var miss = new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "committed", false },
                        { "error", "RailingType not found (exact match required): " + rtName },
                        { "available_railing_types", allRTypes.Select(x => x.Name).ToList() }
                    };
                    if (sugg.Count > 0) miss["suggestions"] = sugg;
                    return miss;
                }
            }
            else
            {
                rType = allRTypes.First();
                railingTypeDefaulted = true;
                railWarns.Add("railing_type was not specified; defaulted to '" + rType.Name + "'. Pass railing_type explicitly to choose from available_railing_types.");
            }

            RailingPlacementPosition stairRailPos = RailingPlacementPosition.Treads;
            if (payload.ContainsKey("position"))
            {
                string posStr = (GetString(payload, "position", "treads") ?? "").Trim().ToLowerInvariant();
                if (posStr == "treads") stairRailPos = RailingPlacementPosition.Treads;
                else if (posStr == "stringer") stairRailPos = RailingPlacementPosition.Stringer;
                else return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "Invalid railing position '" + posStr + "'. Allowed: treads, stringer." } };
                if (stairIdInt <= 0)
                    railWarns.Add("Parameter 'position' only applies when binding to a stair via stair_id; ignored for polyline railing.");
            }
            if (stairIdInt > 0)
            {
                Stairs hostStair = doc.GetElement(new ElementId(stairIdInt)) as Stairs;
                if (hostStair == null)
                    return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "stair_id " + stairIdInt + " is not an existing Stairs element." } };
            }

            var createdIds = new List<ElementId>();
            double totalLenMm = 0.0;

            BridgeFailurePreprocessor pre;
            TransactionStatus txStatus = TransactionStatus.Uninitialized;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Create Railing", out pre))
            {
                if (stairIdInt > 0)
                {
                    ICollection<ElementId> rIds = Railing.Create(doc, new ElementId(stairIdInt), rType.Id, stairRailPos);
                    if (rIds != null) createdIds.AddRange(rIds);
                }
                else
                {
                    var rawPts = GetPoints2D(payload, "points_mm");
                    // Deduplicate consecutive vertices < 10mm BEFORE building CurveLoop so loop is guaranteed contiguous!
                    var pts = new List<double[]>();
                    for (int i = 0; i < rawPts.Count; i++)
                    {
                        if (pts.Count > 0 && Hypot2D(rawPts[i][0] - pts[pts.Count - 1][0], rawPts[i][1] - pts[pts.Count - 1][1]) < 10.0)
                            continue;
                        pts.Add(rawPts[i]);
                    }
                    if (closed && pts.Count >= 2 && Hypot2D(pts[0][0] - pts[pts.Count - 1][0], pts[0][1] - pts[pts.Count - 1][1]) < 10.0)
                        pts.RemoveAt(pts.Count - 1);
                    if (pts.Count < (closed ? 3 : 2))
                    {
                        tx.RollBack();
                        return new Dictionary<string, object> { { "ok", false }, { "error", closed ? "Closed railing requires >= 3 distinct vertices (>=10mm apart)." : "Railing requires >= 2 distinct vertices (>=10mm apart) or stair_id." } };
                    }

                    Level lv = RevitHelpers.GetLevel(doc, lvName);
                    if (lv == null) { tx.RollBack(); return new Dictionary<string, object> { { "ok", false }, { "error", "Level not found: " + lvName } }; }

                    CurveLoop cl = new CurveLoop();
                    int segCount = closed ? pts.Count : (pts.Count - 1);
                    for (int i = 0; i < segCount; i++)
                    {
                        double[] a = pts[i], b = pts[(i + 1) % pts.Count];
                        double segLen = Hypot2D(b[0] - a[0], b[1] - a[1]);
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
                txStatus = tx.Commit();
            }

            bool committedRail = (txStatus == TransactionStatus.Committed);
            var aliveRails = committedRail ? createdIds.Where(x => doc.GetElement(x) != null).ToList() : new List<ElementId>();
            double? reportedLenMm = null;
            bool railGeomOk = true;
            var railErrors = new List<string>(pre.Errors);
            if (committedRail && aliveRails.Count > 0)
            {
                if (stairIdInt > 0)
                {
                    double stairRailLenFt = 0.0;
                    bool hasAnySolid = false;
                    foreach (ElementId rid in aliveRails)
                    {
                        Railing rEl = doc.GetElement(rid) as Railing;
                        if (rEl == null) continue;
                        double thisLenFt = 0.0;
                        try
                        {
                            IList<Curve> pathCurves = rEl.GetPath();
                            if (pathCurves != null)
                            {
                                foreach (Curve cv in pathCurves)
                                    if (cv != null) thisLenFt += cv.Length;
                            }
                        }
                        catch { }
                        if (thisLenFt <= 1e-6)
                        {
                            Parameter lp = rEl.get_Parameter(BuiltInParameter.CURVE_ELEM_LENGTH);
                            if (lp != null && lp.StorageType == StorageType.Double) thisLenFt = lp.AsDouble();
                        }
                        stairRailLenFt += thisLenFt;
                        var sbb = RevitHelpers.SolidBBoxMM(rEl);
                        if (sbb != null) hasAnySolid = true;
                    }
                    if (stairRailLenFt > 1e-6)
                    {
                        reportedLenMm = Math.Round(RevitHelpers.ToMM(stairRailLenFt), 1);
                    }
                    else
                    {
                        reportedLenMm = null;
                        railGeomOk = false;
                        railErrors.Add(hasAnySolid
                            ? "Stair railing committed, but railing path length could not be read back (> 0mm)."
                            : "Stair railing committed with 0 measurable path length and no 3D solid geometry.");
                    }
                }
                else
                {
                    reportedLenMm = Math.Round(totalLenMm, 1);
                }
                RecordCommittedBatch(doc, batchId, aliveRails);
            }
            railWarns.AddRange(pre.Warnings);
            var railIntIds = aliveRails.Select(x => x.IntegerValue).ToList();
            var railOut = new Dictionary<string, object>
            {
                { "ok", committedRail && railErrors.Count == 0 && railGeomOk && aliveRails.Count > 0 },
                { "committed", committedRail },
                { "tx_status", txStatus.ToString() },
                { "batch_id", batchId },
                { "railing_ids", railIntIds },
                { "succeeded_ids", railIntIds },
                { "railing_type", rType.Name },
                { "railing_type_defaulted", railingTypeDefaulted },
                { "total_length_mm", reportedLenMm },
                { "warnings", railWarns },
                { "failure_errors", railErrors }
            };
            if (railingTypeDefaulted) railOut["available_railing_types"] = allRTypes.Select(x => x.Name).ToList();
            return railOut;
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
            double depthMm = GetDouble(payload, "depth_mm", 8000.0);
            int scale = GetInt(payload, "scale", 100);
            if (depthMm < 500.0 || depthMm > 500000.0)
                return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", string.Format(CultureInfo.InvariantCulture, "depth_mm={0} is out of range [500, 500000]mm.", depthMm) } };
            if (scale < 1 || scale > 10000)
                return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "scale=" + scale + " is out of range [1, 10000]." } };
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
            TransactionStatus secTxStatus = TransactionStatus.Uninitialized;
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
                secTxStatus = tx.Commit();
            }

            bool secCommitted = (secTxStatus == TransactionStatus.Committed && vs != null && doc.GetElement(vs.Id) != null);
            string secBatchId = MakeBatchId(doc, payload, "section");
            if (secCommitted) RecordCommittedBatch(doc, secBatchId, new[] { vs.Id });
            return new Dictionary<string, object>
            {
                { "ok", secCommitted && pre.Errors.Count == 0 },
                { "committed", secCommitted },
                { "tx_status", secTxStatus.ToString() },
                { "batch_id", secBatchId },
                { "view_id", secCommitted ? vs.Id.IntegerValue : -1 },
                { "succeeded_ids", secCommitted ? new List<int> { vs.Id.IntegerValue } : new List<int>() },
                { "view_name", secCommitted ? vs.Name : null },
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
            if (reqRooms.Count == 0 && !autoDetect)
                return new Dictionary<string, object> { { "ok", false }, { "error", "No rooms provided and auto_detect=false. Pass rooms=[{x_mm, y_mm, name}] or set auto_detect=true." } };

            Level lv = RevitHelpers.GetLevel(doc, lvName);
            if (lv == null) return new Dictionary<string, object> { { "ok", false }, { "error", "Level not found: " + lvName } };

            ViewPlan vp = !string.IsNullOrEmpty(viewName)
                ? (RevitHelpers.FindView(doc, viewName, "FloorPlan", -1) as ViewPlan)
                : new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
                    .FirstOrDefault(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan && v.GenLevel != null && v.GenLevel.Id == lv.Id);

            var createdIds = new List<ElementId>();
            var roomsOut = new List<object>();
            var failedRooms = new List<object>();
            int tagsCreated = 0;

            BridgeFailurePreprocessor pre;
            TransactionStatus txStatus = TransactionStatus.Uninitialized;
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
                    // v5.2.0: Isolate each room in its own SubTransaction so one unenclosed room NEVER rolls back valid rooms!
                    foreach (var it in reqRooms)
                    {
                        double xMm = GetDouble(it, "x_mm", 0.0);
                        double yMm = GetDouble(it, "y_mm", 0.0);
                        string rName = GetString(it, "name", null);
                        string rNum = GetString(it, "number", null);
                        using (SubTransaction st = new SubTransaction(doc))
                        {
                            st.Start();
                            try
                            {
                                Room rm = doc.Create.NewRoom(lv, new UV(RevitHelpers.MM(xMm), RevitHelpers.MM(yMm)));
                                if (rm == null)
                                {
                                    st.RollBack();
                                    failedRooms.Add(new Dictionary<string, object> { { "name", rName }, { "pt_mm", new double[] { xMm, yMm } }, { "reason", "NewRoom returned null" } });
                                    continue;
                                }
                                if (!string.IsNullOrEmpty(rName)) rm.Name = rName;
                                if (!string.IsNullOrEmpty(rNum)) rm.Number = rNum;
                                doc.Regenerate();
                                double areaM2 = Math.Round(rm.Area * 0.092903, 2);
                                if (areaM2 <= 0.01)
                                {
                                    st.RollBack();
                                    failedRooms.Add(new Dictionary<string, object>
                                    {
                                        { "name", rName },
                                        { "pt_mm", new double[] { Math.Round(xMm, 1), Math.Round(yMm, 1) } },
                                        { "reason", "该点不在闭合房间边界内（面积为 0）：检查周围墙体是否被人为打断留缺口，或参考 available_closed_circuits_mm 坐标 / 改用 auto_detect=true。" }
                                    });
                                    continue;
                                }
                                if (st.Commit() != TransactionStatus.Committed)
                                {
                                    failedRooms.Add(new Dictionary<string, object> { { "name", rName }, { "pt_mm", new double[] { Math.Round(xMm, 1), Math.Round(yMm, 1) } }, { "reason", "SubTransaction did not commit." } });
                                    continue;
                                }
                                createdIds.Add(rm.Id);
                                maybeTag(rm, xMm, yMm);
                                roomsOut.Add(new Dictionary<string, object>
                                {
                                    { "id", rm.Id.IntegerValue },
                                    { "name", rm.Name },
                                    { "number", rm.Number },
                                    { "area_m2", areaM2 },
                                    { "pt_mm", new double[] { Math.Round(xMm, 1), Math.Round(yMm, 1) } }
                                });
                            }
                            catch (Exception ex)
                            {
                                if (st.GetStatus() == TransactionStatus.Started) st.RollBack();
                                failedRooms.Add(new Dictionary<string, object> { { "name", rName }, { "pt_mm", new double[] { xMm, yMm } }, { "reason", ex.Message } });
                            }
                        }
                    }
                    if (autoDetect) doc.Regenerate();
                }

                // Allow combining explicit rooms AND auto_detect=true (auto_detect fills remaining unoccupied closed circuits!)
                if (autoDetect)
                {
                    PlanTopology pt = doc.get_PlanTopology(lv);
                    if (pt != null)
                    {
                        foreach (PlanCircuit pc in pt.Circuits)
                        {
                            if (pc == null || pc.IsRoomLocated) continue;
                            double[] ptDiag = null;
                            try { UV puv = pc.GetPointInside(); ptDiag = new double[] { Math.Round(RevitHelpers.ToMM(puv.U), 1), Math.Round(RevitHelpers.ToMM(puv.V), 1) }; } catch { }
                            using (SubTransaction st = new SubTransaction(doc))
                            {
                                st.Start();
                                try
                                {
                                    Room rm = doc.Create.NewRoom(null, pc);
                                    if (rm != null)
                                    {
                                        doc.Regenerate();
                                        double areaM2 = Math.Round(rm.Area * 0.092903, 2);
                                        if (areaM2 <= 0.01)
                                        {
                                            st.RollBack();
                                            failedRooms.Add(new Dictionary<string, object> { { "auto_detect", true }, { "pt_mm", ptDiag }, { "reason", "Auto-detected circuit produced 0 area room." } });
                                            continue;
                                        }
                                        if (st.Commit() != TransactionStatus.Committed)
                                        {
                                            failedRooms.Add(new Dictionary<string, object> { { "auto_detect", true }, { "pt_mm", ptDiag }, { "reason", "Auto-detect room SubTransaction did not commit." } });
                                            continue;
                                        }
                                        createdIds.Add(rm.Id);
                                        LocationPoint lp = rm.Location as LocationPoint;
                                        double cx = lp != null ? RevitHelpers.ToMM(lp.Point.X) : 0;
                                        double cy = lp != null ? RevitHelpers.ToMM(lp.Point.Y) : 0;
                                        maybeTag(rm, cx, cy);
                                        roomsOut.Add(new Dictionary<string, object>
                                        {
                                            { "id", rm.Id.IntegerValue },
                                            { "name", rm.Name },
                                            { "number", rm.Number },
                                            { "area_m2", areaM2 },
                                            { "pt_mm", new double[] { Math.Round(cx, 1), Math.Round(cy, 1) } }
                                        });
                                    }
                                    else
                                    {
                                        st.RollBack();
                                        failedRooms.Add(new Dictionary<string, object> { { "auto_detect", true }, { "pt_mm", ptDiag }, { "reason", "NewRoom(null, circuit) returned null." } });
                                    }
                                }
                                catch (Exception exAuto)
                                {
                                    if (st.GetStatus() == TransactionStatus.Started) st.RollBack();
                                    failedRooms.Add(new Dictionary<string, object> { { "auto_detect", true }, { "pt_mm", ptDiag }, { "reason", exAuto.Message } });
                                }
                            }
                        }
                    }
                }

                if (createdIds.Count > 0)
                {
                    TagBatch(doc, createdIds, batchId);
                    doc.Regenerate();
                    txStatus = tx.Commit();
                }
                else
                {
                    tx.RollBack();
                }
            }

            bool committedRooms = (txStatus == TransactionStatus.Committed);
            var aliveRoomIds = committedRooms ? createdIds.Where(id => doc.GetElement(id) != null).ToList() : new List<ElementId>();
            int aliveRooms = aliveRoomIds.Count;
            if (committedRooms && aliveRooms > 0) RecordCommittedBatch(doc, batchId, aliveRoomIds);

            var circuitsDiag = new List<object>();
            if (failedRooms.Count > 0 || aliveRooms == 0)
            {
                try
                {
                    PlanTopology ptDiag = doc.get_PlanTopology(lv);
                    if (ptDiag != null)
                    {
                        foreach (PlanCircuit pc in ptDiag.Circuits)
                        {
                            if (pc == null) continue;
                            UV puv = pc.GetPointInside();
                            circuitsDiag.Add(new Dictionary<string, object>
                            {
                                { "inside_pt_mm", new double[] { Math.Round(RevitHelpers.ToMM(puv.U), 1), Math.Round(RevitHelpers.ToMM(puv.V), 1) } },
                                { "area_m2", Math.Round(pc.Area * 0.092903, 2) },
                                { "already_has_room", pc.IsRoomLocated }
                            });
                        }
                    }
                }
                catch { }
            }

            var outDict = new Dictionary<string, object>
            {
                { "ok", committedRooms && pre.Errors.Count == 0 && failedRooms.Count == 0 && aliveRooms > 0 },
                { "committed", committedRooms },
                { "tx_status", txStatus.ToString() },
                { "batch_id", batchId },
                { "level", lv.Name },
                { "created_count", aliveRooms },
                { "failed_count", failedRooms.Count },
                { "succeeded_ids", aliveRoomIds.Select(x => x.IntegerValue).ToList() },
                { "tags_created", tagsCreated },
                { "rooms", roomsOut },
                { "failed_rooms", failedRooms },
                { "warnings", pre.Warnings },
                { "failure_errors", pre.Errors }
            };
            if (circuitsDiag.Count > 0) outDict["available_closed_circuits_mm"] = circuitsDiag;
            return outDict;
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
                bool hasStructCols = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_StructuralColumns).WhereElementIsNotElementType().GetElementCount() > 0;
                bic = hasStructCols ? BuiltInCategory.OST_StructuralColumns : BuiltInCategory.OST_Columns;
                defaultName = hasStructCols ? "结构柱明细表" : "柱明细表";
                defaultItemize = false;
                wantParams = new BuiltInParameter[]
                {
                    BuiltInParameter.ALL_MODEL_TYPE_MARK,
                    BuiltInParameter.ELEM_FAMILY_AND_TYPE_PARAM,
                    BuiltInParameter.FAMILY_BASE_LEVEL_PARAM,
                    BuiltInParameter.FAMILY_TOP_LEVEL_PARAM,
                    BuiltInParameter.HOST_VOLUME_COMPUTED
                };
            }
            else if (catKey == "beams" || catKey == "beam" || catKey == "梁" || catKey == "structural_framing")
            {
                bic = BuiltInCategory.OST_StructuralFraming;
                defaultName = "结构框架梁明细表";
                defaultItemize = false;
                wantParams = new BuiltInParameter[]
                {
                    BuiltInParameter.ALL_MODEL_TYPE_MARK,
                    BuiltInParameter.ELEM_FAMILY_AND_TYPE_PARAM,
                    BuiltInParameter.INSTANCE_REFERENCE_LEVEL_PARAM,
                    BuiltInParameter.HOST_VOLUME_COMPUTED
                };
            }
            else if (catKey == "foundations" || catKey == "foundation" || catKey == "基础")
            {
                bic = BuiltInCategory.OST_StructuralFoundation;
                defaultName = "独立基础明细表";
                defaultItemize = false;
                wantParams = new BuiltInParameter[]
                {
                    BuiltInParameter.ALL_MODEL_TYPE_MARK,
                    BuiltInParameter.ELEM_FAMILY_AND_TYPE_PARAM,
                    BuiltInParameter.FAMILY_LEVEL_PARAM,
                    BuiltInParameter.HOST_VOLUME_COMPUTED
                };
            }
            else if (catKey == "doors" || catKey == "door" || catKey == "门")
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
            else
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "committed", false },
                    { "error", "Unsupported schedule category '" + catKey + "'. Allowed: doors, windows, rooms, walls, columns, beams, foundations." }
                };
            }

            string schedName = string.IsNullOrEmpty(customName) ? defaultName : customName;
            bool itemize = hasItemize ? GetBool(payload, "itemize_every_instance", defaultItemize) : defaultItemize;
            // Parse delete_if_empty BEFORE starting any transaction so invalid values (e.g. "x") fail cleanly with committed=false!
            bool deleteIfEmpty = GetBool(payload, "delete_if_empty", false);

            ViewSchedule vs = null;
            var addedFieldNames = new List<string>();
            BridgeFailurePreprocessor pre;
            TransactionStatus schedTxStatus = TransactionStatus.Uninitialized;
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
                            if (bip == BuiltInParameter.HOST_VOLUME_COMPUTED ||
                                bip == BuiltInParameter.HOST_AREA_COMPUTED ||
                                bip == BuiltInParameter.ROOM_AREA)
                            {
                                try { fld.DisplayType = ScheduleFieldDisplayType.Totals; } catch { }
                            }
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
                schedTxStatus = tx.Commit();
            }

            bool schedCommitted = (schedTxStatus == TransactionStatus.Committed && vs != null && doc.GetElement(vs.Id) != null);
            var rows = new List<object>();
            int dataRowCount = 0;
            int scheduledElemCount = 0;
            var emptyHints = new List<string>();
            if (schedCommitted)
            {
                // Ground-truth scheduled element count directly from Revit's ViewSchedule collector (zero fragile text heuristics!)
                try
                {
                    scheduledElemCount = new FilteredElementCollector(doc, vs.Id).WhereElementIsNotElementType().GetElementCount();
                }
                catch
                {
                    scheduledElemCount = new FilteredElementCollector(doc).OfCategory(bic).WhereElementIsNotElementType().GetElementCount();
                }

                try
                {
                    TableSectionData body = vs.GetTableData().GetSectionData(SectionType.Body);
                    ScheduleDefinition sdef = vs.Definition;
                    if (body != null)
                    {
                        int firstR = body.FirstRowNumber;
                        int lastR = body.LastRowNumber;
                        int firstC = body.FirstColumnNumber;
                        int lastC = body.LastColumnNumber;
                        int nonHeaderParamRows = 0;
                        int headerRowsSeen = 0;
                        for (int r = firstR; r <= lastR; r++)
                        {
                            var rowVals = new List<string>();
                            bool hasParamCell = false;
                            for (int c = firstC; c <= lastC; c++)
                            {
                                string txt = "";
                                try { txt = vs.GetCellText(SectionType.Body, r, c) ?? ""; } catch { }
                                rowVals.Add(txt);
                                try
                                {
                                    CellType ct = body.GetCellType(r, c);
                                    if (ct == CellType.Parameter || ct == CellType.ParameterText || ct == CellType.CombinedParameter || ct == CellType.CalculatedValue)
                                        hasParamCell = true;
                                }
                                catch { }
                            }
                            if (rowVals.Any(s => !string.IsNullOrWhiteSpace(s)))
                            {
                                if (rows.Count < 60) rows.Add(rowVals);
                                bool isHeaderRow = (sdef != null && sdef.ShowHeaders && headerRowsSeen == 0 && r == firstR);
                                if (isHeaderRow) headerRowsSeen++;
                                else if (hasParamCell) nonHeaderParamRows++;
                            }
                        }
                        if (scheduledElemCount == 0)
                        {
                            dataRowCount = 0;
                        }
                        else if (sdef != null && sdef.IsItemized)
                        {
                            dataRowCount = scheduledElemCount;
                        }
                        else
                        {
                            int gtSubtract = (sdef != null && sdef.ShowGrandTotal && nonHeaderParamRows > 1) ? 1 : 0;
                            dataRowCount = Math.Max(1, nonHeaderParamRows - gtSubtract);
                        }
                    }
                    else
                    {
                        dataRowCount = scheduledElemCount > 0 ? (itemize ? scheduledElemCount : 1) : 0;
                    }
                }
                catch (Exception exBody)
                {
                    emptyHints.Add("Schedule table row preview readback warning: " + exBody.Message);
                    dataRowCount = scheduledElemCount > 0 ? (itemize ? scheduledElemCount : 1) : 0;
                }
            }

            int elemCount = new FilteredElementCollector(doc).OfCategory(bic).WhereElementIsNotElementType().GetElementCount();
            bool? isEmptyObj = schedCommitted ? (bool?)(scheduledElemCount == 0) : null;
            bool isEmpty = schedCommitted && (scheduledElemCount == 0);
            bool deletedEmpty = false;
            var allErrors = new List<string>(pre.Errors);
            if (schedCommitted && isEmpty)
            {
                string extra = "";
                if (bic == BuiltInCategory.OST_Doors || bic == BuiltInCategory.OST_Windows)
                    extra = "（请检查是否误用常规模型 OST_GenericModel 代替了原生门窗族！）";
                emptyHints.Add(string.Format("当前明细表无有效数据行（类别 '{0}' 文档实例数={1}，入表实例数={2}）{3}。", catKey, elemCount, scheduledElemCount, extra));
                if (deleteIfEmpty)
                {
                    ElementId vsId = vs.Id;
                    BridgeFailurePreprocessor preDel;
                    TransactionStatus delTxStatus = TransactionStatus.Uninitialized;
                    ICollection<ElementId> delRes = null;
                    using (var txDel = RevitHelpers.StartSafeTx(doc, "Delete Empty Schedule", out preDel))
                    {
                        try { delRes = doc.Delete(vsId); } catch (Exception exDel) { allErrors.Add("Delete empty schedule failed: " + exDel.Message); }
                        delTxStatus = txDel.Commit();
                    }
                    if (delTxStatus == TransactionStatus.Committed && delRes != null && delRes.Count > 0 && doc.GetElement(vsId) == null)
                        deletedEmpty = true;
                    else
                        allErrors.Add("delete_if_empty=true requested, but failed to delete empty schedule (tx=" + delTxStatus + ").");
                }
            }
            var allWarns = new List<string>(pre.Warnings);
            allWarns.AddRange(emptyHints);
            string schedBatchId = MakeBatchId(doc, payload, "sched");
            if (schedCommitted && !deletedEmpty) RecordCommittedBatch(doc, schedBatchId, new[] { vs.Id });

            return new Dictionary<string, object>
            {
                { "ok", schedCommitted && allErrors.Count == 0 && (!deleteIfEmpty || !isEmpty || deletedEmpty) },
                { "committed", schedCommitted },
                { "schedule_kept", schedCommitted && !deletedEmpty },
                { "tx_status", schedTxStatus.ToString() },
                { "batch_id", schedBatchId },
                { "schedule_id", (schedCommitted && !deletedEmpty) ? vs.Id.IntegerValue : -1 },
                { "succeeded_ids", (schedCommitted && !deletedEmpty) ? new List<int> { vs.Id.IntegerValue } : new List<int>() },
                { "schedule_name", (schedCommitted && !deletedEmpty) ? vs.Name : null },
                { "category", catKey },
                { "element_count", elemCount },
                { "scheduled_element_count", scheduledElemCount },
                { "data_row_count", dataRowCount },
                { "is_empty", isEmptyObj },
                { "deleted_empty", deletedEmpty },
                { "fields", addedFieldNames },
                { "row_count", rows.Count },
                { "rows", rows },
                { "warnings", allWarns },
                { "failure_errors", allErrors }
            };
        }

        private class SheetViewPlan
        {
            public View View;
            public bool HasExplicitScale;
            public ElementId StealViewportId;
            public string OwnerSheetName;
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
            bool replaceExisting = GetBool(payload, "replace_existing", false);
            bool allowRenameOnConflict = GetBool(payload, "allow_rename_on_conflict", false);
            bool stealViewports = GetBool(payload, "steal_viewports", false);
            bool allowProjectInfo = GetBool(payload, "allow_project_info", false);
            bool allowPartial = GetBool(payload, "allow_partial", false);
            bool allowNoTitleblock = GetBool(payload, "allow_no_titleblock", false);
            Dictionary<string, object> tbParams = GetOptionalDict(payload, "titleblock_params");

            if (!string.IsNullOrEmpty(tbRfa) && !File.Exists(tbRfa))
                return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "Specified titleblock_rfa file not found: " + tbRfa } };

            var skipped = new List<string>();
            var reqViews = new List<Dictionary<string, object>>();
            int totalRequestedViews = 0;
            if (payload.ContainsKey("views"))
            {
                object rawViews = payload["views"];
                if (rawViews == null || !(rawViews is IEnumerable) || rawViews is string)
                    return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "views must be an array of view names or {view_name, view_id, view_type, scale} objects." } };
                int vIdx = 0;
                foreach (object item in (IEnumerable)rawViews)
                {
                    totalRequestedViews++;
                    if (item is string)
                    {
                        string sv = item.ToString().Trim();
                        if (string.IsNullOrEmpty(sv))
                            skipped.Add("views[" + vIdx + "] is an empty string.");
                        else
                            reqViews.Add(new Dictionary<string, object> { { "view_name", sv } });
                    }
                    else if (item is Dictionary<string, object>)
                    {
                        var vd = (Dictionary<string, object>)item;
                        string vn0 = GetString(vd, "view_name", null);
                        int vid0 = GetInt(vd, "view_id", -1);
                        if (string.IsNullOrWhiteSpace(vn0) && vid0 <= 0)
                            skipped.Add("views[" + vIdx + "] object has neither view_name nor positive view_id.");
                        else
                            reqViews.Add(vd);
                    }
                    else
                    {
                        skipped.Add("views[" + vIdx + "] is malformed (expected string or object, got " + (item == null ? "null" : item.GetType().Name) + ").");
                    }
                    vIdx++;
                }
            }
            var reqScheds = new List<string>();
            int totalRequestedScheds = 0;
            if (payload.ContainsKey("schedules"))
            {
                object rawScheds = payload["schedules"];
                if (rawScheds == null || !(rawScheds is IEnumerable) || rawScheds is string)
                    return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "schedules must be an array of schedule names." } };
                int sIdx = 0;
                foreach (object item in (IEnumerable)rawScheds)
                {
                    totalRequestedScheds++;
                    if (item is string && !string.IsNullOrWhiteSpace(item.ToString()))
                        reqScheds.Add(item.ToString().Trim());
                    else
                        skipped.Add("schedules[" + sIdx + "] is empty or malformed.");
                    sIdx++;
                }
            }

            ViewSheet sheet = null;
            string tbUsed = "(none)";
            bool tbSizeMatched = false;
            var placedViews = new List<object>();
            var placedScheds = new List<object>();
            var projectInfoUpdated = new List<string>();
            var tbTypeUpdated = new List<string>();
            var sheetWarns = new List<string>();
            string abortError = null;
            string finalNum = sheetNum;

            BridgeFailurePreprocessor pre;
            TransactionStatus sheetTxStatus = TransactionStatus.Uninitialized;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Create Sheet and Layout Views", out pre))
            {
                var allTbs = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_TitleBlocks)
                    .OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>().ToList();
                // Token-boundary match so "A1" NEVER matches "A10" or "AA1"!
                Regex paperRe = new Regex(@"(?<![A-Za-z0-9])" + Regex.Escape(paperSize) + @"(?![A-Za-z0-9])", RegexOptions.IgnoreCase);
                FamilySymbol tbSym = allTbs.FirstOrDefault(s => paperRe.IsMatch(s.FamilyName ?? "") || paperRe.IsMatch(s.Name ?? ""));
                if (tbSym != null) tbSizeMatched = true;

                if (tbSym == null && !string.IsNullOrEmpty(tbRfa) && File.Exists(tbRfa))
                {
                    Family fam = RevitHelpers.SafeLoadFamily(doc, tbRfa, null, false);
                    if (fam != null)
                    {
                        var loadedTbs = new List<FamilySymbol>();
                        foreach (ElementId sid in fam.GetFamilySymbolIds())
                        {
                            FamilySymbol cand = doc.GetElement(sid) as FamilySymbol;
                            if (cand != null) loadedTbs.Add(cand);
                        }
                        tbSym = loadedTbs.FirstOrDefault(s => paperRe.IsMatch(s.FamilyName ?? "") || paperRe.IsMatch(s.Name ?? "")) ?? loadedTbs.FirstOrDefault();
                        if (tbSym != null) tbSizeMatched = paperRe.IsMatch(tbSym.FamilyName ?? "") || paperRe.IsMatch(tbSym.Name ?? "");
                    }
                }
                if (tbSym == null && allTbs.Count > 0)
                {
                    if (!allowPartial)
                    {
                        abortError = string.Format("No TitleBlock matching paper_size '{0}' found (available: {1}). Load matching TitleBlock .rfa, specify a matching paper_size, or pass allow_partial=true to fall back.",
                            paperSize, string.Join(", ", allTbs.Select(s => s.FamilyName + "::" + s.Name)));
                    }
                    else
                    {
                        tbSym = allTbs.FirstOrDefault();
                        sheetWarns.Add(string.Format("No TitleBlock matched paper_size '{0}'; fell back to '{1} :: {2}' (allow_partial=true).", paperSize, tbSym.FamilyName, tbSym.Name));
                    }
                }
                if (string.IsNullOrEmpty(abortError) && tbSym == null && !allowNoTitleblock)
                {
                    abortError = "No TitleBlock family is loaded in document (refusing to silently create a borderless sheet without allow_no_titleblock=true).";
                }
                if (tbSym != null && !tbSym.IsActive) { tbSym.Activate(); doc.Regenerate(); }

                ElementId tbId = tbSym != null ? tbSym.Id : ElementId.InvalidElementId;
                if (tbSym != null) tbUsed = tbSym.FamilyName + " :: " + tbSym.Name;

                ViewSheet existingSameNum = new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>()
                    .FirstOrDefault(s => string.Equals(s.SheetNumber, sheetNum, StringComparison.OrdinalIgnoreCase));

                if (existingSameNum != null)
                {
                    if (replaceExisting)
                    {
                        try
                        {
                            ICollection<ElementId> delRes = doc.Delete(existingSameNum.Id);
                            doc.Regenerate();
                            if (delRes == null || delRes.Count == 0 || doc.GetElement(existingSameNum.Id) != null)
                                abortError = "Failed to delete existing sheet '" + sheetNum + "' (may be the active view — switch away with revit_switch_view first).";
                        }
                        catch (Exception exRep)
                        {
                            abortError = "Failed to delete existing sheet '" + sheetNum + "': " + exRep.Message;
                        }
                    }
                    else if (!allowRenameOnConflict)
                    {
                        abortError = "Sheet number '" + sheetNum + "' already exists. Pass replace_existing=true to replace it, choose a different sheet_number, or pass allow_rename_on_conflict=true to auto-suffix.";
                    }
                }

                if (!string.IsNullOrEmpty(abortError))
                {
                    tx.RollBack();
                }
                else
                {
                    sheet = ViewSheet.Create(doc, tbId);
                    var existingNums = new HashSet<string>(new FilteredElementCollector(doc).OfClass(typeof(ViewSheet)).Cast<ViewSheet>().Where(s => s.Id != sheet.Id).Select(s => s.SheetNumber), StringComparer.OrdinalIgnoreCase);
                    finalNum = sheetNum;
                    int sfx = 2;
                    while (existingNums.Contains(finalNum)) { finalNum = sheetNum + "-" + sfx; sfx++; }
                    try { sheet.SheetNumber = finalNum; }
                    catch (Exception exNum) { abortError = "Failed to set sheet_number '" + finalNum + "': " + exNum.Message; }
                    if (string.IsNullOrEmpty(abortError))
                    {
                        try { sheet.Name = sheetName; }
                        catch (Exception exNm) { skipped.Add("Failed to set sheet_name '" + sheetName + "': " + exNm.Message); }
                    }
                    doc.Regenerate();

                    if (!string.IsNullOrEmpty(abortError))
                    {
                        tx.RollBack();
                    }
                    else
                    {
                        double minX = RevitHelpers.MM(35.0), maxX = RevitHelpers.MM(630.0);
                        double minY = RevitHelpers.MM(30.0), maxY = RevitHelpers.MM(565.0);
                        Element tbInst = new FilteredElementCollector(doc, sheet.Id).OfCategory(BuiltInCategory.OST_TitleBlocks).WhereElementIsNotElementType().FirstOrDefault();

                        // Strict hit-and-stop precedence: sheet -> tbInst -> tbSym (type) -> ProjectInformation (ONLY with allow_project_info=true!)
                        // Once a key exists on a higher-precedence target (even if read-only), STOP immediately instead of falling through to shared targets!
                        if (tbParams != null && tbParams.Count > 0)
                        {
                            ProjectInfo pInfo = doc.ProjectInformation;
                            foreach (var kv in tbParams)
                            {
                                string val = kv.Value == null ? "" : kv.Value.ToString();

                                Parameter sp = sheet.LookupParameter(kv.Key);
                                if (sp != null)
                                {
                                    if (!sp.IsReadOnly && sp.StorageType == StorageType.String)
                                    {
                                        bool okS = false;
                                        try { okS = sp.Set(val); } catch { }
                                        if (!okS) skipped.Add("Failed to set sheet parameter: " + kv.Key);
                                    }
                                    else
                                    {
                                        skipped.Add("titleblock_param read-only or non-string on sheet (stopped before falling through): " + kv.Key);
                                    }
                                    continue;
                                }

                                Parameter tp = tbInst != null ? tbInst.LookupParameter(kv.Key) : null;
                                if (tp != null)
                                {
                                    if (!tp.IsReadOnly && tp.StorageType == StorageType.String)
                                    {
                                        bool okT = false;
                                        try { okT = tp.Set(val); } catch { }
                                        if (!okT) skipped.Add("Failed to set TitleBlock instance parameter: " + kv.Key);
                                    }
                                    else
                                    {
                                        skipped.Add("titleblock_param read-only or non-string on TitleBlock instance (stopped before falling through): " + kv.Key);
                                    }
                                    continue;
                                }

                                Parameter symP = tbSym != null ? tbSym.LookupParameter(kv.Key) : null;
                                if (symP != null)
                                {
                                    if (!symP.IsReadOnly && symP.StorageType == StorageType.String)
                                    {
                                        bool okSym = false;
                                        try { okSym = symP.Set(val); } catch { }
                                        if (okSym) tbTypeUpdated.Add(kv.Key);
                                        else skipped.Add("Failed to set TitleBlock type parameter: " + kv.Key);
                                    }
                                    else
                                    {
                                        skipped.Add("titleblock_param read-only or non-string on TitleBlock type (stopped before falling through): " + kv.Key);
                                    }
                                    continue;
                                }

                                Parameter piP = pInfo != null ? pInfo.LookupParameter(kv.Key) : null;
                                if (piP != null)
                                {
                                    if (piP.IsReadOnly || piP.StorageType != StorageType.String)
                                    {
                                        skipped.Add("titleblock_param read-only or non-string on ProjectInformation: " + kv.Key);
                                    }
                                    else if (!allowProjectInfo)
                                    {
                                        skipped.Add(string.Format("titleblock_param '{0}' is a document-wide ProjectInformation parameter (refusing to overwrite project-wide info without allow_project_info=true).", kv.Key));
                                    }
                                    else
                                    {
                                        bool okPi = false;
                                        try { okPi = piP.Set(val); } catch { }
                                        if (okPi) projectInfoUpdated.Add(kv.Key);
                                        else skipped.Add("Failed to set ProjectInformation parameter: " + kv.Key);
                                    }
                                    continue;
                                }

                                skipped.Add("titleblock_param not found on sheet/titleblock/ProjectInformation: " + kv.Key);
                            }
                            doc.Regenerate();
                        }

                        if (tbInst != null)
                        {
                            BoundingBoxXYZ tbb = tbInst.get_BoundingBox(sheet);
                            if (tbb != null && (tbb.Max.X - tbb.Min.X) > 0.5)
                            {
                                double tbW = tbb.Max.X - tbb.Min.X;
                                double stampReserve = Math.Min(0.25 * tbW, RevitHelpers.MM(200.0));
                                minX = tbb.Min.X + RevitHelpers.MM(32.0);
                                maxX = tbb.Max.X - stampReserve;
                                minY = tbb.Min.Y + RevitHelpers.MM(25.0);
                                maxY = tbb.Max.Y - RevitHelpers.MM(22.0);
                            }
                        }

                        bool autoCropPlans = GetBool(payload, "auto_crop_plans", true);
                        double mMinX = 1e9, mMinY = 1e9, mMaxX = -1e9, mMaxY = -1e9;
                        if (autoCropPlans)
                        {
                            foreach (Element me in new FilteredElementCollector(doc)
                                .WherePasses(new ElementMulticategoryFilter(new BuiltInCategory[] { BuiltInCategory.OST_Walls, BuiltInCategory.OST_Floors, BuiltInCategory.OST_StructuralColumns, BuiltInCategory.OST_Columns }))
                                .WhereElementIsNotElementType())
                            {
                                BoundingBoxXYZ mbb = me.get_BoundingBox(null);
                                if (mbb == null) continue;
                                if (mbb.Min.X < mMinX) mMinX = mbb.Min.X; if (mbb.Max.X > mMaxX) mMaxX = mbb.Max.X;
                                if (mbb.Min.Y < mMinY) mMinY = mbb.Min.Y; if (mbb.Max.Y > mMaxY) mMaxY = mbb.Max.Y;
                            }
                        }

                        bool autoFitScale = GetBool(payload, "auto_fit_scale", true);
                        var viewPlans = new List<SheetViewPlan>();
                        foreach (var rv in reqViews)
                        {
                            string vn = GetString(rv, "view_name", null);
                            string vt = GetString(rv, "view_type", null);
                            int vid = GetInt(rv, "view_id", -1);
                            bool hasExplicitScale = rv.ContainsKey("scale") && GetInt(rv, "scale", -1) > 0;
                            int vScale = GetInt(rv, "scale", defScale);
                            View v = RevitHelpers.FindView(doc, vn, vt, vid);
                            if (v == null) { skipped.Add("View not found: " + (vn ?? vid.ToString())); continue; }

                            ElementId stealVpId = null;
                            string ownerSheet = "(another sheet)";
                            if (!Viewport.CanAddViewToSheet(doc, sheet.Id, v.Id))
                            {
                                Viewport existingVp = new FilteredElementCollector(doc).OfClass(typeof(Viewport)).Cast<Viewport>()
                                    .FirstOrDefault(vp0 => vp0.ViewId != null && vp0.ViewId.IntegerValue == v.Id.IntegerValue);
                                if (existingVp != null)
                                {
                                    ViewSheet os = doc.GetElement(existingVp.SheetId) as ViewSheet;
                                    if (os != null) ownerSheet = os.SheetNumber + " " + os.Name;
                                }
                                if (stealViewports && existingVp != null)
                                {
                                    // Defer deletion until placement SubTransaction so Viewport.Create failure restores original viewport!
                                    stealVpId = existingVp.Id;
                                }
                                else
                                {
                                    skipped.Add(string.Format("Cannot add view '{0}': already placed on sheet [{1}]. Pass replace_existing=true or steal_viewports=true to move it.", v.Name, ownerSheet));
                                    continue;
                                }
                            }

                            if (vScale > 0 && v.ViewType != ViewType.Schedule)
                            {
                                try
                                {
                                    v.Scale = vScale;
                                    if (v.Scale != vScale)
                                        skipped.Add(string.Format("Failed to apply scale 1:{0} to view '{1}' (actual scale remains 1:{2}, possibly controlled by ViewTemplate).", vScale, v.Name, v.Scale));
                                }
                                catch (Exception exSc)
                                {
                                    skipped.Add(string.Format("Failed to apply scale 1:{0} to view '{1}': {2}", vScale, v.Name, exSc.Message));
                                }
                            }
                            ViewPlan vpPlan = v as ViewPlan;
                            if (autoCropPlans && vpPlan != null && mMinX < mMaxX)
                            {
                                try
                                {
                                    BoundingBoxXYZ curCb = vpPlan.CropBox;
                                    bool hugeOrOff = !vpPlan.CropBoxActive || curCb == null ||
                                        Math.Abs(curCb.Max.X - curCb.Min.X) > RevitHelpers.MM(1e7) ||
                                        Math.Abs(curCb.Max.Y - curCb.Min.Y) > RevitHelpers.MM(1e7);
                                    if (hugeOrOff)
                                    {
                                        double pad = RevitHelpers.MM(6500.0);
                                        BoundingBoxXYZ cb = new BoundingBoxXYZ();
                                        cb.Min = new XYZ(mMinX - pad, mMinY - pad, RevitHelpers.MM(-1000.0));
                                        cb.Max = new XYZ(mMaxX + pad, mMaxY + pad, RevitHelpers.MM(1000.0));
                                        vpPlan.CropBox = cb;
                                        vpPlan.CropBoxActive = true;
                                        vpPlan.CropBoxVisible = false;
                                    }
                                    BoundingBoxXYZ checkCb = vpPlan.CropBox;
                                    if (checkCb != null && Math.Abs(checkCb.Max.X - checkCb.Min.X) < RevitHelpers.MM(1e6))
                                    {
                                        Parameter acp = vpPlan.get_Parameter(BuiltInParameter.VIEWER_ANNOTATION_CROP_ACTIVE);
                                        if (acp != null && !acp.IsReadOnly) acp.Set(1);
                                    }
                                }
                                catch { }
                            }
                            viewPlans.Add(new SheetViewPlan
                            {
                                View = v,
                                HasExplicitScale = hasExplicitScale,
                                StealViewportId = stealVpId,
                                OwnerSheetName = ownerSheet
                            });
                        }

                        var resolvedScheds = new List<ViewSchedule>();
                        var allScheds = new FilteredElementCollector(doc).OfClass(typeof(ViewSchedule)).Cast<ViewSchedule>().Where(s => !s.IsTemplate).ToList();
                        foreach (string sn in reqScheds)
                        {
                            ViewSchedule sc = allScheds.FirstOrDefault(x => string.Equals(x.Name, sn, StringComparison.OrdinalIgnoreCase));
                            if (sc != null) resolvedScheds.Add(sc);
                            else skipped.Add("Schedule not found (exact match required): " + sn);
                        }

                        double usableW = Math.Max(RevitHelpers.MM(200.0), maxX - minX);
                        double schedStripW = resolvedScheds.Count > 0 ? Math.Min(0.28 * usableW, RevitHelpers.MM(165.0)) : 0.0;
                        double viewMaxX = maxX - schedStripW;
                        int nV = viewPlans.Count;
                        if (nV > 0)
                        {
                            int cols = nV == 1 ? 1 : (nV <= 4 ? 2 : 3);
                            int rows = (int)Math.Ceiling((double)nV / cols);
                            double cellW = (viewMaxX - minX) / cols;
                            double cellH = (maxY - minY) / rows;

                            int[] stdScales = new int[] { 50, 100, 150, 200, 250, 300, 400, 500 };
                            if (autoFitScale && mMinX < mMaxX)
                            {
                                double modelSpanX = (mMaxX - mMinX) + RevitHelpers.MM(13000.0);
                                double modelSpanY = (mMaxY - mMinY) + RevitHelpers.MM(13000.0);
                                for (int i = 0; i < nV; i++)
                                {
                                    View v = viewPlans[i].View;
                                    if (viewPlans[i].HasExplicitScale || !(v is ViewPlan)) continue;
                                    int curSc = Math.Max(50, v.Scale);
                                    if (modelSpanX / curSc > cellW * 0.94 || modelSpanY / curSc > cellH * 0.94)
                                    {
                                        double reqSc = Math.Max(modelSpanX / (cellW * 0.92), modelSpanY / (cellH * 0.92));
                                        int pick = stdScales[stdScales.Length - 1];
                                        foreach (int ss in stdScales) { if (ss >= reqSc) { pick = ss; break; } }
                                        try { v.Scale = pick; } catch { }
                                    }
                                }
                            }

                            for (int i = 0; i < nV; i++)
                            {
                                int r = i / cols;
                                int c = i % cols;
                                double cx = minX + (c + 0.5) * cellW;
                                double cy = maxY - (r + 0.5) * cellH;
                                SheetViewPlan plan = viewPlans[i];
                                View v = plan.View;
                                // Atomic SubTransaction: stealing old viewport AND creating new viewport succeed or roll back TOGETHER!
                                using (SubTransaction stPlace = new SubTransaction(doc))
                                {
                                    stPlace.Start();
                                    try
                                    {
                                        if (plan.StealViewportId != null)
                                        {
                                            doc.Delete(plan.StealViewportId);
                                            doc.Regenerate();
                                            if (!Viewport.CanAddViewToSheet(doc, sheet.Id, v.Id))
                                            {
                                                stPlace.RollBack();
                                                skipped.Add(string.Format("Cannot add view '{0}' even after temporarily removing viewport from [{1}]; original viewport restored.", v.Name, plan.OwnerSheetName));
                                                continue;
                                            }
                                        }
                                        Viewport vp = Viewport.Create(doc, sheet.Id, v.Id, new XYZ(cx, cy, 0));
                                        doc.Regenerate();
                                        Outline ol = vp.GetBoxOutline();
                                        if (ol != null)
                                        {
                                            XYZ actualMid = 0.5 * (ol.MinimumPoint + ol.MaximumPoint);
                                            XYZ shift = new XYZ(cx - actualMid.X, cy - actualMid.Y, 0);
                                            if (shift.GetLength() > RevitHelpers.MM(2.0) && shift.GetLength() < RevitHelpers.MM(300.0))
                                                vp.SetBoxCenter(vp.GetBoxCenter() + shift);
                                        }
                                        XYZ finalC = vp.GetBoxCenter();
                                        if (stPlace.Commit() != TransactionStatus.Committed)
                                        {
                                            skipped.Add("Viewport SubTransaction did not commit for " + v.Name);
                                            continue;
                                        }
                                        placedViews.Add(new Dictionary<string, object>
                                        {
                                            { "viewport_id", vp.Id.IntegerValue },
                                            { "view_name", v.Name },
                                            { "view_type", v.ViewType.ToString() },
                                            { "scale", v.Scale },
                                            { "stolen_from", plan.StealViewportId != null ? plan.OwnerSheetName : null },
                                            { "center_mm", new double[] { Math.Round(RevitHelpers.ToMM(finalC.X), 2), Math.Round(RevitHelpers.ToMM(finalC.Y), 2) } }
                                        });
                                    }
                                    catch (Exception ex)
                                    {
                                        if (stPlace.GetStatus() == TransactionStatus.Started) stPlace.RollBack();
                                        string restoreNote = plan.StealViewportId != null ? " (original viewport restored)" : "";
                                        skipped.Add("Viewport failed for " + v.Name + restoreNote + ": " + ex.Message);
                                    }
                                }
                            }
                        }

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

                        bool preAllPlaced = (placedViews.Count == totalRequestedViews) && (placedScheds.Count == totalRequestedScheds) && (skipped.Count == 0);
                        if (!preAllPlaced && !allowPartial)
                        {
                            abortError = "Sheet creation rolled back because some requested views/schedules/titleblock_params failed (pass allow_partial=true to keep partial sheets).";
                            tx.RollBack();
                        }
                        else
                        {
                            doc.Regenerate();
                            sheetTxStatus = tx.Commit();
                        }
                    }
                }
            }

            bool sheetCommitted = (sheetTxStatus == TransactionStatus.Committed && sheet != null && doc.GetElement(sheet.Id) != null);
            if (!sheetCommitted)
            {
                projectInfoUpdated.Clear();
                tbTypeUpdated.Clear();
            }
            bool numOk = sheetCommitted && (allowRenameOnConflict || string.Equals(sheet.SheetNumber, sheetNum, StringComparison.OrdinalIgnoreCase));
            bool contentOk = (placedViews.Count == totalRequestedViews) && (placedScheds.Count == totalRequestedScheds) && (skipped.Count == 0);
            var allSheetWarns = new List<string>(sheetWarns);
            allSheetWarns.AddRange(pre.Warnings);
            if (projectInfoUpdated.Count > 0)
                allSheetWarns.Add("Updated document-wide ProjectInformation fields (shared across all sheets): " + string.Join(", ", projectInfoUpdated));
            if (tbTypeUpdated.Count > 0)
                allSheetWarns.Add("Updated TitleBlock FamilySymbol type parameters (shared across sheets using this TitleBlock): " + string.Join(", ", tbTypeUpdated));
            if (!sheetCommitted && !string.IsNullOrEmpty(abortError))
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "committed", false },
                    { "tx_status", sheetTxStatus.ToString() },
                    { "succeeded_ids", new List<int>() },
                    { "project_info_updated", new List<string>() },
                    { "titleblock_type_updated", new List<string>() },
                    { "error", abortError },
                    { "skipped", skipped },
                    { "warnings", allSheetWarns },
                    { "failure_errors", pre.Errors }
                };
            }

            string sheetBatchId = MakeBatchId(doc, payload, "sheet");
            if (sheetCommitted) RecordCommittedBatch(doc, sheetBatchId, new[] { sheet.Id });
            return new Dictionary<string, object>
            {
                { "ok", sheetCommitted && pre.Errors.Count == 0 && numOk && (allowPartial || contentOk) },
                { "committed", sheetCommitted },
                { "tx_status", sheetTxStatus.ToString() },
                { "batch_id", sheetBatchId },
                { "sheet_id", sheetCommitted ? sheet.Id.IntegerValue : -1 },
                { "succeeded_ids", sheetCommitted ? new List<int> { sheet.Id.IntegerValue } : new List<int>() },
                { "sheet_number", sheetCommitted ? sheet.SheetNumber : null },
                { "sheet_name", sheetCommitted ? sheet.Name : null },
                { "titleblock", tbUsed },
                { "titleblock_size_matched", tbSizeMatched },
                { "placed_views", sheetCommitted ? placedViews : new List<object>() },
                { "placed_schedules", sheetCommitted ? placedScheds : new List<object>() },
                { "project_info_updated", projectInfoUpdated },
                { "titleblock_type_updated", tbTypeUpdated },
                { "skipped", skipped },
                { "warnings", allSheetWarns },
                { "failure_errors", pre.Errors }
            };
        }
    }
}

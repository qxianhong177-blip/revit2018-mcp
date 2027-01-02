using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Autodesk.Revit.UI;

namespace Revit2018Bridge
{
    // =========================================================================
    // v5.0 Native 3D Reinforcement Engine (16G101 / 22G101 Pingfa -> OST_Rebar)
    //   Route: /create_rebar
    //   Supports:
    //     - Structural Beams (KL / L): top bars, bottom bars, waist bars (G/N),
    //       3-zone seismic dense/normal closed stirrups with 135° hooks
    //     - Structural Columns (KZ): symmetric corner + perimeter bars (rect/round),
    //       3-zone seismic dense/normal closed stirrups with 135° hooks
    //     - Isolated Foundations / Pile Caps (DJJ / JC): bottom (and optional top)
    //       orthogonal X/Y rebar mats with zero self-intersection
    //     - Structural Floor Slabs (LB): bottom & top dual-layer orthogonal X/Y mesh
    //   Also parses Chinese Pingfa strings directly (e.g. "KZ1 500x500 12C20 C10@100/200"
    //   or "KL1 250x600 C8@100/200(2) 2C20; 4C22 G4C12") and turns on 3D solid visibility!
    // =========================================================================
    public partial class BridgeEventHandler
    {
        private class RebarSpec
        {
            public string RawPingfa;
            public double? CoverMm;
            // Beam / Column longitudinal
            public int? TopCount;
            public double? TopDiaMm;
            public int? BottomCount;
            public double? BottomDiaMm;
            public int? WaistCount;
            public double? WaistDiaMm;
            public int? TotalCount;
            public double? MainDiaMm;
            // Stirrups
            public double? StirrupDiaMm;
            public double? StirrupDenseMm;
            public double? StirrupNormalMm;
            public double? DenseZoneRatio;
            public bool UseStirrupHooks;
            // Foundation / Slab orthogonal mats
            public double? XDiaMm;
            public double? XSpacingMm;
            public double? YDiaMm;
            public double? YSpacingMm;
            public bool? TopMesh;
            public double? TopMeshDiaMm;
            public double? TopMeshSpacingMm;
            public double AnchorageInsetMm;
            public bool ShowSolid3D;
        }

        private static RebarSpec ParsePingfaAndPayload(string pingfa, Dictionary<string, object> payload)
        {
            var spec = new RebarSpec
            {
                RawPingfa = pingfa ?? "",
                UseStirrupHooks = GetBool(payload, "stirrup_hooks", true),
                AnchorageInsetMm = GetDouble(payload, "anchorage_inset_mm", 40.0),
                ShowSolid3D = GetBool(payload, "show_solid_in_3d", true)
            };

            if (!string.IsNullOrWhiteSpace(pingfa))
            {
                string norm = pingfa
                    .Replace("Φ", "C").Replace("φ", "C").Replace("%%130", "A").Replace("%%131", "B").Replace("%%132", "C")
                    .Replace("×", "x").Replace("；", ";").Replace("，", ",").Replace("（", "(").Replace("）", ")");

                // 1) Stirrup pattern: e.g. C8@100/200(2) or A10@100/200 or C8@150
                Match ms = Regex.Match(norm, @"[ABCDE]?(\d{1,2})\s*@\s*(\d{2,3})(?:\s*/\s*(\d{2,3}))?(?:\s*\(\d+\))?", RegexOptions.IgnoreCase);
                if (ms.Success)
                {
                    double sd, s1, s2;
                    if (double.TryParse(ms.Groups[1].Value, out sd) && sd >= 6 && sd <= 20)
                        spec.StirrupDiaMm = sd;
                    if (double.TryParse(ms.Groups[2].Value, out s1) && s1 >= 50 && s1 <= 400)
                    {
                        spec.StirrupDenseMm = s1;
                        spec.XSpacingMm = s1;
                        spec.YSpacingMm = s1;
                        spec.XDiaMm = spec.StirrupDiaMm;
                        spec.YDiaMm = spec.StirrupDiaMm;
                    }
                    if (ms.Groups[3].Success && double.TryParse(ms.Groups[3].Value, out s2) && s2 >= 50 && s2 <= 400)
                        spec.StirrupNormalMm = s2;
                    else if (spec.StirrupDenseMm.HasValue)
                        spec.StirrupNormalMm = spec.StirrupDenseMm;
                }

                // 2) Dual X/Y mat notation for footings/slabs: e.g. B:C12@150/C14@150 or X:C12@150 Y:C12@150
                MatchCollection matMatches = Regex.Matches(norm, @"[ABCDE](\d{1,2})\s*@\s*(\d{2,3})", RegexOptions.IgnoreCase);
                if (matMatches.Count >= 2 && !norm.Contains("/200") && !norm.Contains("/150"))
                {
                    double d1, sp1, d2, sp2;
                    if (double.TryParse(matMatches[0].Groups[1].Value, out d1) && double.TryParse(matMatches[0].Groups[2].Value, out sp1))
                    {
                        spec.XDiaMm = d1; spec.XSpacingMm = sp1;
                    }
                    if (double.TryParse(matMatches[1].Groups[1].Value, out d2) && double.TryParse(matMatches[1].Groups[2].Value, out sp2))
                    {
                        spec.YDiaMm = d2; spec.YSpacingMm = sp2;
                    }
                }

                // 3) Side waist bars for beams: G4C12 or N4C14
                Match mw = Regex.Match(norm, @"[GN]\s*(\d{1,2})\s*[ABCDE](\d{1,2})", RegexOptions.IgnoreCase);
                if (mw.Success)
                {
                    int wc; double wd;
                    if (int.TryParse(mw.Groups[1].Value, out wc) && double.TryParse(mw.Groups[2].Value, out wd))
                    {
                        spec.WaistCount = wc;
                        spec.WaistDiaMm = wd;
                    }
                }

                // 4) Beam top;bottom longitudinal bars: e.g. "2C20; 4C22" or "2C20+2C18; 4C22"
                Match mb = Regex.Match(norm, @"(\d{1,2})\s*[ABCDE](\d{1,2})(?:\s*\+\s*(\d{1,2})\s*[ABCDE](\d{1,2}))?\s*;\s*(\d{1,2})\s*[ABCDE](\d{1,2})", RegexOptions.IgnoreCase);
                if (mb.Success)
                {
                    int tc1, tc2 = 0, bc; double td1, bd;
                    if (int.TryParse(mb.Groups[1].Value, out tc1) && double.TryParse(mb.Groups[2].Value, out td1))
                    {
                        if (mb.Groups[3].Success) int.TryParse(mb.Groups[3].Value, out tc2);
                        spec.TopCount = tc1 + tc2;
                        spec.TopDiaMm = td1;
                    }
                    if (int.TryParse(mb.Groups[5].Value, out bc) && double.TryParse(mb.Groups[6].Value, out bd))
                    {
                        spec.BottomCount = bc;
                        spec.BottomDiaMm = bd;
                    }
                }
                else
                {
                    // 5) Column total bars (e.g. "12C20" or "4C22+8C20") — strip waist match first
                    string cleaned = mw.Success ? norm.Replace(mw.Value, " ") : norm;
                    MatchCollection colMatches = Regex.Matches(cleaned, @"(?<![A-Za-z0-9])(\d{1,2})\s*[ABCDE](\d{1,2})(?!\s*@)", RegexOptions.IgnoreCase);
                    int sumCnt = 0;
                    double maxDia = 0;
                    foreach (Match cm in colMatches)
                    {
                        int c; double d;
                        if (int.TryParse(cm.Groups[1].Value, out c) && double.TryParse(cm.Groups[2].Value, out d) && d >= 10 && d <= 40)
                        {
                            sumCnt += c;
                            if (d > maxDia) maxDia = d;
                        }
                    }
                    if (sumCnt >= 2 && maxDia >= 10)
                    {
                        spec.TotalCount = sumCnt;
                        spec.MainDiaMm = maxDia;
                        if (!spec.TopCount.HasValue) { spec.TopCount = Math.Max(2, sumCnt / 2); spec.TopDiaMm = maxDia; }
                        if (!spec.BottomCount.HasValue) { spec.BottomCount = Math.Max(2, sumCnt - spec.TopCount.Value); spec.BottomDiaMm = maxDia; }
                    }
                }
            }

            // Explicit JSON overrides always win over parsed Pingfa string
            if (payload.ContainsKey("cover_mm")) spec.CoverMm = GetNullableDouble(payload, "cover_mm");
            if (payload.ContainsKey("top_count")) spec.TopCount = GetInt(payload, "top_count", 2);
            if (payload.ContainsKey("top_dia_mm")) spec.TopDiaMm = GetNullableDouble(payload, "top_dia_mm");
            if (payload.ContainsKey("bottom_count")) spec.BottomCount = GetInt(payload, "bottom_count", 3);
            if (payload.ContainsKey("bottom_dia_mm")) spec.BottomDiaMm = GetNullableDouble(payload, "bottom_dia_mm");
            if (payload.ContainsKey("waist_count")) spec.WaistCount = GetInt(payload, "waist_count", 0);
            if (payload.ContainsKey("waist_dia_mm")) spec.WaistDiaMm = GetNullableDouble(payload, "waist_dia_mm");
            if (payload.ContainsKey("total_count")) spec.TotalCount = GetInt(payload, "total_count", 8);
            if (payload.ContainsKey("main_dia_mm")) spec.MainDiaMm = GetNullableDouble(payload, "main_dia_mm");
            if (payload.ContainsKey("stirrup_dia_mm")) spec.StirrupDiaMm = GetNullableDouble(payload, "stirrup_dia_mm");
            if (payload.ContainsKey("stirrup_dense_spacing_mm")) spec.StirrupDenseMm = GetNullableDouble(payload, "stirrup_dense_spacing_mm");
            if (payload.ContainsKey("stirrup_normal_spacing_mm")) spec.StirrupNormalMm = GetNullableDouble(payload, "stirrup_normal_spacing_mm");
            if (payload.ContainsKey("dense_zone_ratio")) spec.DenseZoneRatio = GetNullableDouble(payload, "dense_zone_ratio");
            if (payload.ContainsKey("x_dia_mm")) spec.XDiaMm = GetNullableDouble(payload, "x_dia_mm");
            if (payload.ContainsKey("x_spacing_mm")) spec.XSpacingMm = GetNullableDouble(payload, "x_spacing_mm");
            if (payload.ContainsKey("y_dia_mm")) spec.YDiaMm = GetNullableDouble(payload, "y_dia_mm");
            if (payload.ContainsKey("y_spacing_mm")) spec.YSpacingMm = GetNullableDouble(payload, "y_spacing_mm");
            if (payload.ContainsKey("top_mesh")) spec.TopMesh = GetBool(payload, "top_mesh", false);
            if (payload.ContainsKey("top_mesh_dia_mm")) spec.TopMeshDiaMm = GetNullableDouble(payload, "top_mesh_dia_mm");
            if (payload.ContainsKey("top_mesh_spacing_mm")) spec.TopMeshSpacingMm = GetNullableDouble(payload, "top_mesh_spacing_mm");

            return spec;
        }

        private static RebarBarType GetOrCreateBarType(Document doc, double diaMm)
        {
            double d = Math.Max(6.0, Math.Min(40.0, Math.Round(diaMm)));
            string grade = d <= 10.0 ? "HPB300" : "HRB400";
            string targetName = string.Format("{0}_{1:F0}", grade, d);
            double targetFt = RevitHelpers.MM(d);

            var allTypes = new FilteredElementCollector(doc).OfClass(typeof(RebarBarType)).Cast<RebarBarType>().ToList();
            RebarBarType exact = allTypes.FirstOrDefault(t => string.Equals(t.Name, targetName, StringComparison.OrdinalIgnoreCase));
            if (exact != null) return exact;

            // Match existing type with identical bar diameter (within 0.2mm)
            RebarBarType near = allTypes.FirstOrDefault(t => Math.Abs(t.BarDiameter - targetFt) < RevitHelpers.MM(0.25));
            if (near != null) return near;

            RebarBarType bt = RebarBarType.Create(doc);
            try { bt.Name = targetName; } catch { }
            bt.BarDiameter = targetFt;
            bt.StandardBendDiameter = RevitHelpers.MM(d * 4.0);
            bt.StandardHookBendDiameter = RevitHelpers.MM(d * 4.0);
            bt.StirrupTieBendDiameter = RevitHelpers.MM(d * 2.5);
            try { bt.DeformationType = d <= 10.0 ? RebarDeformationType.Plain : RebarDeformationType.Deformed; } catch { }
            return bt;
        }

        private static RebarHookType GetOrCreateSeismicHook135(Document doc)
        {
            double angleRad = 135.0 * Math.PI / 180.0;
            var hooks = new FilteredElementCollector(doc).OfClass(typeof(RebarHookType)).Cast<RebarHookType>().ToList();
            RebarHookType existing = hooks.FirstOrDefault(h =>
                h.Style == RebarStyle.StirrupTie && Math.Abs(h.HookAngle - angleRad) < 0.08);
            if (existing != null) return existing;

            try
            {
                RebarHookType created = RebarHookType.Create(doc, angleRad, 10.0);
                created.Style = RebarStyle.StirrupTie;
                try { created.Name = "箍筋抗震弯钩_135deg_10d"; } catch { }
                return created;
            }
            catch
            {
                return hooks.FirstOrDefault(h => h.Style == RebarStyle.StirrupTie);
            }
        }

        private static bool IsDedicatedRebarView(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            return name.Contains("配筋") || name.Contains("钢筋") || name.Contains("结构") || name.Contains("透视") ||
                   name.IndexOf("rebar", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("xray", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   name.IndexOf("struct", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static void EnableRebar3DVisibility(Rebar rb, List<View3D> views3d, List<View> secViews, bool showSolid, bool hasDedicatedRebar3d)
        {
            if (rb == null || !showSolid) return;
            foreach (View3D v3 in views3d)
            {
                try { rb.SetSolidInView(v3, true); } catch { }
                // v5.0.1 Fix #7a: If dedicated rebar/structural 3D view(s) exist, keep exterior architectural {三维} unobscured-free!
                if (!hasDedicatedRebar3d || IsDedicatedRebarView(v3.Name))
                    try { rb.SetUnobscuredInView(v3, true); } catch { }
            }
            foreach (View sv in secViews)
            {
                try { rb.SetUnobscuredInView(sv, true); } catch { }
            }
        }

        private static bool GetLocalSolidExtent(Element el, XYZ origin, XYZ uX, XYZ uY, XYZ uZ,
            out double minX, out double maxX, out double minY, out double maxY, out double minZ, out double maxZ)
        {
            minX = 1e9; minY = 1e9; minZ = 1e9;
            maxX = -1e9; maxY = -1e9; maxZ = -1e9;
            bool found = false;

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
                            foreach (Edge edge in s.Edges)
                            {
                                IList<XYZ> pts = edge.Tessellate();
                                for (int i = 0; i < pts.Count; i++)
                                {
                                    XYZ rel = pts[i] - origin;
                                    double px = rel.DotProduct(uX);
                                    double py = rel.DotProduct(uY);
                                    double pz = rel.DotProduct(uZ);
                                    if (px < minX) minX = px; if (px > maxX) maxX = px;
                                    if (py < minY) minY = py; if (py > maxY) maxY = py;
                                    if (pz < minZ) minZ = pz; if (pz > maxZ) maxZ = pz;
                                    found = true;
                                }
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
            if (!found)
            {
                BoundingBoxXYZ bb = el.get_BoundingBox(null);
                if (bb == null) return false;
                double[] xs = new double[] { bb.Min.X, bb.Max.X };
                double[] ys = new double[] { bb.Min.Y, bb.Max.Y };
                double[] zs = new double[] { bb.Min.Z, bb.Max.Z };
                for (int ix = 0; ix < 2; ix++)
                    for (int iy = 0; iy < 2; iy++)
                        for (int iz = 0; iz < 2; iz++)
                        {
                            XYZ rel = new XYZ(xs[ix], ys[iy], zs[iz]) - origin;
                            double px = rel.DotProduct(uX);
                            double py = rel.DotProduct(uY);
                            double pz = rel.DotProduct(uZ);
                            if (px < minX) minX = px; if (px > maxX) maxX = px;
                            if (py < minY) minY = py; if (py > maxY) maxY = py;
                            if (pz < minZ) minZ = pz; if (pz > maxZ) maxZ = pz;
                            found = true;
                        }
            }
            return found;
        }

        private static Rebar CreateClosedStirrupResilient(Document doc, Element host, RebarBarType stType, RebarHookType hook135,
            XYZ norm, XYZ c0, XYZ c1, XYZ c2, XYZ c3, bool useHooks)
        {
            IList<Curve> loop = new List<Curve>
            {
                Line.CreateBound(c0, c1),
                Line.CreateBound(c1, c2),
                Line.CreateBound(c2, c3),
                Line.CreateBound(c3, c0)
            };

            if (useHooks && hook135 != null)
            {
                try { stType.SetHookPermission(hook135.Id, true); } catch { }
                // Try both Left & Right hook orientations (depends on winding vs norm)
                RebarHookOrientation[] orients = new RebarHookOrientation[] { RebarHookOrientation.Left, RebarHookOrientation.Right };
                for (int oi = 0; oi < orients.Length; oi++)
                {
                    try
                    {
                        Rebar rb = Rebar.CreateFromCurves(doc, RebarStyle.StirrupTie, stType, hook135, hook135, host, norm, loop, orients[oi], orients[oi], true, true);
                        if (rb != null) return rb;
                    }
                    catch { }
                }
            }

            // Tier 2: Closed stirrup without end hooks (always valid StirrupTie shape)
            try
            {
                Rebar rb = Rebar.CreateFromCurves(doc, RebarStyle.StirrupTie, stType, null, null, host, norm, loop, RebarHookOrientation.Left, RebarHookOrientation.Left, true, true);
                if (rb != null) return rb;
            }
            catch { }

            // Tier 3: Open-by-3mm 4-segment loop as Standard bar (guaranteed fallback even on stripped templates)
            try
            {
                XYZ c3Open = c0 + (c3 - c0).Normalize() * RevitHelpers.MM(4.0);
                IList<Curve> openLoop = new List<Curve>
                {
                    Line.CreateBound(c0, c1),
                    Line.CreateBound(c1, c2),
                    Line.CreateBound(c2, c3),
                    Line.CreateBound(c3, c3Open)
                };
                Rebar rb = Rebar.CreateFromCurves(doc, RebarStyle.Standard, stType, null, null, host, norm, openLoop, RebarHookOrientation.Left, RebarHookOrientation.Left, true, true);
                if (rb != null) return rb;
            }
            catch { }

            return null;
        }

        private static Rebar CreateStraightBarSet(Document doc, Element host, RebarBarType barType,
            XYZ pStart, XYZ pEnd, XYZ arrayNorm, int count, double arrayLenFt)
        {
            if (pStart.DistanceTo(pEnd) < RevitHelpers.MM(50.0)) return null;
            IList<Curve> curves = new List<Curve> { Line.CreateBound(pStart, pEnd) };
            Rebar rb = Rebar.CreateFromCurves(doc, RebarStyle.Standard, barType, null, null, host, arrayNorm, curves,
                RebarHookOrientation.Left, RebarHookOrientation.Left, true, true);
            if (rb == null) return null;
            if (count <= 1 || arrayLenFt <= RevitHelpers.MM(10.0))
            {
                rb.GetShapeDrivenAccessor().SetLayoutAsSingle();
            }
            else
            {
                rb.GetShapeDrivenAccessor().SetLayoutAsFixedNumber(count, arrayLenFt, true, true, true);
            }
            return rb;
        }

        private static void ComputeRebarSteelStats(Document doc, Rebar rb, out int qty, out double lenM, out double kg, out double diaMm)
        {
            qty = 1; lenM = 0.0; kg = 0.0; diaMm = 12.0;
            if (rb == null) return;
            try { qty = Math.Max(1, rb.Quantity); } catch { }
            try { lenM = rb.TotalLength * 0.3048; } catch { }
            RebarBarType bt = doc.GetElement(rb.GetTypeId()) as RebarBarType;
            if (bt != null) diaMm = Math.Round(bt.BarDiameter * 304.8, 1);
            double volM3 = 0.0;
            try { volM3 = rb.Volume * 0.028316846592; } catch { }
            if (volM3 > 1e-7)
                kg = volM3 * 7850.0;
            else
                kg = 0.00616537 * diaMm * diaMm * lenM;
        }

        private List<Rebar> ReinforceBeam(Document doc, FamilyInstance beam, RebarSpec spec, RebarHookType hook135)
        {
            var created = new List<Rebar>();
            LocationCurve lc = beam.Location as LocationCurve;
            if (lc == null || lc.Curve == null) return created;

            XYZ p0 = lc.Curve.GetEndPoint(0);
            XYZ p1 = lc.Curve.GetEndPoint(1);
            XYZ rawDir = new XYZ(p1.X - p0.X, p1.Y - p0.Y, 0.0);
            if (rawDir.GetLength() < RevitHelpers.MM(100.0)) return created;
            XYZ uAxis = rawDir.Normalize();
            XYZ uZ = XYZ.BasisZ;
            XYZ uW = uZ.CrossProduct(uAxis).Normalize();

            double sMin, sMax, wMin, wMax, zMin, zMax;
            if (!GetLocalSolidExtent(beam, p0, uAxis, uW, uZ, out sMin, out sMax, out wMin, out wMax, out zMin, out zMax))
                return created;

            double coverFt = RevitHelpers.MM(spec.CoverMm ?? 25.0);
            double stDiaMm = spec.StirrupDiaMm ?? 8.0;
            double stDiaFt = RevitHelpers.MM(stDiaMm);
            double topDiaMm = spec.TopDiaMm ?? 18.0;
            double botDiaMm = spec.BottomDiaMm ?? 20.0;
            int topCnt = Math.Max(1, spec.TopCount ?? 2);
            int botCnt = Math.Max(1, spec.BottomCount ?? 3);
            int waistCnt = Math.Max(0, spec.WaistCount ?? 0);
            double waistDiaMm = spec.WaistDiaMm ?? 12.0;

            double stDenseFt = RevitHelpers.MM(Math.Max(50.0, spec.StirrupDenseMm ?? 100.0));
            double stNormFt = RevitHelpers.MM(Math.Max(50.0, spec.StirrupNormalMm ?? 200.0));
            double insetFt = RevitHelpers.MM(Math.Max(10.0, spec.AnchorageInsetMm));

            double beamW = wMax - wMin;
            double beamH = zMax - zMin;
            double beamL = sMax - sMin;
            if (beamW < RevitHelpers.MM(100.0) || beamH < RevitHelpers.MM(150.0) || beamL < RevitHelpers.MM(200.0))
                return created;

            RebarBarType stType = GetOrCreateBarType(doc, stDiaMm);
            RebarBarType topType = GetOrCreateBarType(doc, topDiaMm);
            RebarBarType botType = GetOrCreateBarType(doc, botDiaMm);

            // 1) Stirrups in 3 seismic zones (Left dense, Mid normal, Right dense)
            double wL = wMin + coverFt + 0.5 * stDiaFt;
            double wR = wMax - coverFt - 0.5 * stDiaFt;
            double zB = zMin + coverFt + 0.5 * stDiaFt;
            double zT = zMax - coverFt - 0.5 * stDiaFt;
            if (wR > wL + RevitHelpers.MM(30.0) && zT > zB + RevitHelpers.MM(40.0))
            {
                double sStart = sMin + RevitHelpers.MM(50.0);
                double sEnd = sMax - RevitHelpers.MM(50.0);
                double clearSpan = sEnd - sStart;

                if (clearSpan > RevitHelpers.MM(150.0))
                {
                    double denseLen = spec.DenseZoneRatio.HasValue && spec.DenseZoneRatio.Value > 0.01
                        ? clearSpan * Math.Min(0.4, spec.DenseZoneRatio.Value)
                        : Math.Min(clearSpan * 0.33, Math.Max(1.5 * beamH, RevitHelpers.MM(500.0)));

                    bool splitThreeZones = (Math.Abs(stNormFt - stDenseFt) > RevitHelpers.MM(10.0))
                        && (clearSpan > 2.0 * denseLen + 2.0 * stNormFt);

                    var zones = new List<double[]>();
                    if (splitThreeZones)
                    {
                        zones.Add(new double[] { sStart, denseLen, stDenseFt });
                        double midStart = sStart + denseLen + stNormFt;
                        double midEnd = sEnd - denseLen - stNormFt;
                        if (midEnd > midStart + RevitHelpers.MM(50.0))
                            zones.Add(new double[] { midStart, midEnd - midStart, stNormFt });
                        zones.Add(new double[] { sEnd - denseLen, denseLen, stDenseFt });
                    }
                    else
                    {
                        zones.Add(new double[] { sStart, clearSpan, stDenseFt });
                    }

                    foreach (double[] zInfo in zones)
                    {
                        double zPos = zInfo[0], zLen = zInfo[1], zSp = zInfo[2];
                        XYZ o = p0 + uAxis * zPos;
                        XYZ c0 = o + uW * wL + uZ * zB;
                        XYZ c1 = o + uW * wR + uZ * zB;
                        XYZ c2 = o + uW * wR + uZ * zT;
                        XYZ c3 = o + uW * wL + uZ * zT;
                        Rebar stRb = CreateClosedStirrupResilient(doc, beam, stType, hook135, uAxis, c0, c1, c2, c3, spec.UseStirrupHooks);
                        if (stRb != null)
                        {
                            try
                            {
                                if (zLen > zSp * 0.5)
                                    stRb.GetShapeDrivenAccessor().SetLayoutAsMaximumSpacing(zSp, zLen, true, true, true);
                                else
                                    stRb.GetShapeDrivenAccessor().SetLayoutAsSingle();
                            }
                            catch { }
                            created.Add(stRb);
                        }
                    }
                }
            }

            // 2) Top longitudinal bars
            double dTopFt = RevitHelpers.MM(topDiaMm);
            double zTopBar = zMax - coverFt - stDiaFt - 0.5 * dTopFt;
            double wTop0 = wMin + coverFt + stDiaFt + 0.5 * dTopFt;
            double wTop1 = wMax - coverFt - stDiaFt - 0.5 * dTopFt;
            if (wTop1 < wTop0) { double m = 0.5 * (wMin + wMax); wTop0 = m; wTop1 = m; }
            double topX = topCnt == 1 ? 0.5 * (wTop0 + wTop1) : wTop0;
            Rebar topRb = CreateStraightBarSet(doc, beam, topType,
                p0 + uAxis * (sMin + insetFt) + uW * topX + uZ * zTopBar,
                p0 + uAxis * (sMax - insetFt) + uW * topX + uZ * zTopBar,
                uW, topCnt, Math.Max(0.0, wTop1 - wTop0));
            if (topRb != null) created.Add(topRb);

            // 3) Bottom longitudinal bars
            double dBotFt = RevitHelpers.MM(botDiaMm);
            double zBotBar = zMin + coverFt + stDiaFt + 0.5 * dBotFt;
            double wBot0 = wMin + coverFt + stDiaFt + 0.5 * dBotFt;
            double wBot1 = wMax - coverFt - stDiaFt - 0.5 * dBotFt;
            if (wBot1 < wBot0) { double m = 0.5 * (wMin + wMax); wBot0 = m; wBot1 = m; }
            double botX = botCnt == 1 ? 0.5 * (wBot0 + wBot1) : wBot0;
            Rebar botRb = CreateStraightBarSet(doc, beam, botType,
                p0 + uAxis * (sMin + insetFt) + uW * botX + uZ * zBotBar,
                p0 + uAxis * (sMax - insetFt) + uW * botX + uZ * zBotBar,
                uW, botCnt, Math.Max(0.0, wBot1 - wBot0));
            if (botRb != null) created.Add(botRb);

            // 4) Optional side waist bars (G4C12 / N4C14)
            if (waistCnt >= 2)
            {
                int perSide = Math.Max(1, waistCnt / 2);
                RebarBarType wType = GetOrCreateBarType(doc, waistDiaMm);
                double dWFt = RevitHelpers.MM(waistDiaMm);
                double clearZ = zTopBar - zBotBar;
                if (clearZ > RevitHelpers.MM(120.0))
                {
                    double stepZ = clearZ / (perSide + 1);
                    double zW0 = zBotBar + stepZ;
                    double arrZ = Math.Max(0.0, (perSide - 1) * stepZ);
                    double[] wFaces = new double[]
                    {
                        wMin + coverFt + stDiaFt + 0.5 * dWFt,
                        wMax - coverFt - stDiaFt - 0.5 * dWFt
                    };
                    for (int fi = 0; fi < 2; fi++)
                    {
                        Rebar wRb = CreateStraightBarSet(doc, beam, wType,
                            p0 + uAxis * (sMin + insetFt) + uW * wFaces[fi] + uZ * zW0,
                            p0 + uAxis * (sMax - insetFt) + uW * wFaces[fi] + uZ * zW0,
                            uZ, perSide, arrZ);
                        if (wRb != null) created.Add(wRb);
                    }
                }
            }

            return created;
        }

        private List<Rebar> ReinforceColumn(Document doc, FamilyInstance col, RebarSpec spec, RebarHookType hook135)
        {
            var created = new List<Rebar>();
            LocationPoint lp = col.Location as LocationPoint;
            XYZ origin = lp != null ? new XYZ(lp.Point.X, lp.Point.Y, 0.0) : XYZ.Zero;
            double rot = lp != null ? lp.Rotation : 0.0;
            XYZ uX = new XYZ(Math.Cos(rot), Math.Sin(rot), 0.0).Normalize();
            XYZ uY = new XYZ(-Math.Sin(rot), Math.Cos(rot), 0.0).Normalize();
            XYZ uZ = XYZ.BasisZ;

            double xMin, xMax, yMin, yMax, zMin, zMax;
            if (!GetLocalSolidExtent(col, origin, uX, uY, uZ, out xMin, out xMax, out yMin, out yMax, out zMin, out zMax))
                return created;

            double colW = xMax - xMin;
            double colD = yMax - yMin;
            double colH = zMax - zMin;
            if (colW < RevitHelpers.MM(150.0) || colD < RevitHelpers.MM(150.0) || colH < RevitHelpers.MM(300.0))
                return created;

            double coverFt = RevitHelpers.MM(spec.CoverMm ?? 30.0);
            double stDiaMm = spec.StirrupDiaMm ?? 8.0;
            double stDiaFt = RevitHelpers.MM(stDiaMm);
            double mainDiaMm = spec.MainDiaMm ?? 20.0;
            double mainDiaFt = RevitHelpers.MM(mainDiaMm);
            int totalBars = Math.Max(4, spec.TotalCount ?? 8);
            double stDenseFt = RevitHelpers.MM(Math.Max(50.0, spec.StirrupDenseMm ?? 100.0));
            double stNormFt = RevitHelpers.MM(Math.Max(50.0, spec.StirrupNormalMm ?? 200.0));
            double insetFt = RevitHelpers.MM(Math.Max(10.0, spec.AnchorageInsetMm));

            RebarBarType stType = GetOrCreateBarType(doc, stDiaMm);
            RebarBarType mainType = GetOrCreateBarType(doc, mainDiaMm);

            // 1) Column Stirrups in 3 seismic zones (Bottom dense, Mid normal, Top dense)
            double xL = xMin + coverFt + 0.5 * stDiaFt;
            double xR = xMax - coverFt - 0.5 * stDiaFt;
            double yB = yMin + coverFt + 0.5 * stDiaFt;
            double yT = yMax - coverFt - 0.5 * stDiaFt;
            if (xR > xL + RevitHelpers.MM(40.0) && yT > yB + RevitHelpers.MM(40.0))
            {
                double zStart = zMin + RevitHelpers.MM(50.0);
                double zEnd = zMax - RevitHelpers.MM(50.0);
                double clearH = zEnd - zStart;
                if (clearH > RevitHelpers.MM(150.0))
                {
                    double denseH = spec.DenseZoneRatio.HasValue && spec.DenseZoneRatio.Value > 0.01
                        ? clearH * Math.Min(0.4, spec.DenseZoneRatio.Value)
                        : Math.Min(clearH * 0.33, Math.Max(Math.Max(clearH / 6.0, Math.Max(colW, colD)), RevitHelpers.MM(500.0)));

                    bool splitThree = (Math.Abs(stNormFt - stDenseFt) > RevitHelpers.MM(10.0))
                        && (clearH > 2.0 * denseH + 2.0 * stNormFt);

                    var zones = new List<double[]>();
                    if (splitThree)
                    {
                        zones.Add(new double[] { zStart, denseH, stDenseFt });
                        double midStart = zStart + denseH + stNormFt;
                        double midEnd = zEnd - denseH - stNormFt;
                        if (midEnd > midStart + RevitHelpers.MM(50.0))
                            zones.Add(new double[] { midStart, midEnd - midStart, stNormFt });
                        zones.Add(new double[] { zEnd - denseH, denseH, stDenseFt });
                    }
                    else
                    {
                        zones.Add(new double[] { zStart, clearH, stDenseFt });
                    }

                    foreach (double[] zInfo in zones)
                    {
                        double zPos = zInfo[0], zLen = zInfo[1], zSp = zInfo[2];
                        XYZ o = origin + uZ * zPos;
                        XYZ c0 = o + uX * xL + uY * yB;
                        XYZ c1 = o + uX * xR + uY * yB;
                        XYZ c2 = o + uX * xR + uY * yT;
                        XYZ c3 = o + uX * xL + uY * yT;
                        Rebar stRb = CreateClosedStirrupResilient(doc, col, stType, hook135, uZ, c0, c1, c2, c3, spec.UseStirrupHooks);
                        if (stRb != null)
                        {
                            try
                            {
                                if (zLen > zSp * 0.5)
                                    stRb.GetShapeDrivenAccessor().SetLayoutAsMaximumSpacing(zSp, zLen, true, true, true);
                                else
                                    stRb.GetShapeDrivenAccessor().SetLayoutAsSingle();
                            }
                            catch { }
                            created.Add(stRb);
                        }
                    }
                }
            }

            // 2) Longitudinal vertical bars (4 corners + symmetric perimeter distribution)
            double bx0 = xMin + coverFt + stDiaFt + 0.5 * mainDiaFt;
            double bx1 = xMax - coverFt - stDiaFt - 0.5 * mainDiaFt;
            double by0 = yMin + coverFt + stDiaFt + 0.5 * mainDiaFt;
            double by1 = yMax - coverFt - stDiaFt - 0.5 * mainDiaFt;
            if (bx1 <= bx0 || by1 <= by0) return created;

            int rem = Math.Max(0, totalBars - 4);
            int remPairs = rem / 2;
            int midX = (int)Math.Round(remPairs * (colW / Math.Max(1e-6, colW + colD)));
            int midY = Math.Max(0, remPairs - midX);

            double z0 = zMin + insetFt;
            double z1 = zMax - insetFt;

            // South & North faces (include all 4 corners + midX interior bars on each face)
            int xFaceCount = 2 + midX;
            double[] yFaces = new double[] { by0, by1 };
            for (int fi = 0; fi < 2; fi++)
            {
                Rebar rb = CreateStraightBarSet(doc, col, mainType,
                    origin + uX * bx0 + uY * yFaces[fi] + uZ * z0,
                    origin + uX * bx0 + uY * yFaces[fi] + uZ * z1,
                    uX, xFaceCount, bx1 - bx0);
                if (rb != null) created.Add(rb);
            }

            // West & East intermediate bars (strictly between corners -> zero corner double-counting!)
            if (midY > 0)
            {
                double stepY = (by1 - by0) / (midY + 1);
                double yStartMid = by0 + stepY;
                double arrY = Math.Max(0.0, (midY - 1) * stepY);
                double[] xFaces = new double[] { bx0, bx1 };
                for (int fi = 0; fi < 2; fi++)
                {
                    Rebar rb = CreateStraightBarSet(doc, col, mainType,
                        origin + uX * xFaces[fi] + uY * yStartMid + uZ * z0,
                        origin + uX * xFaces[fi] + uY * yStartMid + uZ * z1,
                        uY, midY, arrY);
                    if (rb != null) created.Add(rb);
                }
            }

            return created;
        }

        private List<Rebar> ReinforceFootingOrSlab(Document doc, Element host, RebarSpec spec, bool isSlab)
        {
            var created = new List<Rebar>();
            XYZ uX = XYZ.BasisX, uY = XYZ.BasisY, uZ = XYZ.BasisZ;
            double xMin, xMax, yMin, yMax, zMin, zMax;
            if (!GetLocalSolidExtent(host, XYZ.Zero, uX, uY, uZ, out xMin, out xMax, out yMin, out yMax, out zMin, out zMax))
                return created;

            double coverFt = RevitHelpers.MM(spec.CoverMm ?? (isSlab ? 15.0 : 40.0));
            double xDiaMm = spec.XDiaMm ?? (isSlab ? 8.0 : 12.0);
            double yDiaMm = spec.YDiaMm ?? xDiaMm;
            double xSpFt = RevitHelpers.MM(Math.Max(60.0, spec.XSpacingMm ?? 150.0));
            double ySpFt = RevitHelpers.MM(Math.Max(60.0, spec.YSpacingMm ?? 150.0));

            double dxFt = RevitHelpers.MM(xDiaMm);
            double dyFt = RevitHelpers.MM(yDiaMm);
            double lx = (xMax - xMin) - 2.0 * coverFt;
            double ly = (yMax - yMin) - 2.0 * coverFt;
            if (lx < RevitHelpers.MM(150.0) || ly < RevitHelpers.MM(150.0)) return created;

            RebarBarType xType = GetOrCreateBarType(doc, xDiaMm);
            RebarBarType yType = GetOrCreateBarType(doc, yDiaMm);

            // Bottom Layer X-bars (run along X, arrayed along Y)
            double zBotX = zMin + coverFt + 0.5 * dxFt;
            Rebar bx = CreateStraightBarSet(doc, host, xType,
                new XYZ(xMin + coverFt, yMin + coverFt, zBotX),
                new XYZ(xMax - coverFt, yMin + coverFt, zBotX),
                uY, 2, ly);
            if (bx != null)
            {
                try { bx.GetShapeDrivenAccessor().SetLayoutAsMaximumSpacing(ySpFt, ly, true, true, true); } catch { }
                created.Add(bx);
            }

            // Bottom Layer Y-bars (stacked right above X-bars -> zero steel collision!)
            double zBotY = zMin + coverFt + dxFt + 0.5 * dyFt;
            Rebar by = CreateStraightBarSet(doc, host, yType,
                new XYZ(xMin + coverFt, yMin + coverFt, zBotY),
                new XYZ(xMin + coverFt, yMax - coverFt, zBotY),
                uX, 2, lx);
            if (by != null)
            {
                try { by.GetShapeDrivenAccessor().SetLayoutAsMaximumSpacing(xSpFt, lx, true, true, true); } catch { }
                created.Add(by);
            }

            // Optional Top Dual-Layer Mesh (default true for slabs, optional for thick pile caps)
            bool wantTopMesh = spec.TopMesh.HasValue ? spec.TopMesh.Value : isSlab;
            if (wantTopMesh && (zMax - zMin) > (2.0 * coverFt + 3.0 * dxFt))
            {
                double tDiaMm = spec.TopMeshDiaMm ?? xDiaMm;
                double tSpFt = RevitHelpers.MM(Math.Max(60.0, spec.TopMeshSpacingMm ?? (isSlab ? 200.0 : 180.0)));
                double dtFt = RevitHelpers.MM(tDiaMm);
                RebarBarType tType = GetOrCreateBarType(doc, tDiaMm);

                double zTopX = zMax - coverFt - 0.5 * dtFt;
                Rebar txRb = CreateStraightBarSet(doc, host, tType,
                    new XYZ(xMin + coverFt, yMin + coverFt, zTopX),
                    new XYZ(xMax - coverFt, yMin + coverFt, zTopX),
                    uY, 2, ly);
                if (txRb != null)
                {
                    try { txRb.GetShapeDrivenAccessor().SetLayoutAsMaximumSpacing(tSpFt, ly, true, true, true); } catch { }
                    created.Add(txRb);
                }

                double zTopY = zMax - coverFt - dtFt - 0.5 * dtFt;
                Rebar tyRb = CreateStraightBarSet(doc, host, tType,
                    new XYZ(xMin + coverFt, yMin + coverFt, zTopY),
                    new XYZ(xMin + coverFt, yMax - coverFt, zTopY),
                    uX, 2, lx);
                if (tyRb != null)
                {
                    try { tyRb.GetShapeDrivenAccessor().SetLayoutAsMaximumSpacing(tSpFt, lx, true, true, true); } catch { }
                    created.Add(tyRb);
                }
            }

            return created;
        }

        private Dictionary<string, object> HandleCreateRebar(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };

            string batchId = MakeBatchId(payload, "rebar");
            string pingfa = GetString(payload, "pingfa", null);
            bool replaceExisting = GetBool(payload, "replace_existing", false);
            bool dryRun = GetBool(payload, "dry_run", false);
            string targetCat = (GetString(payload, "target_category", null) ?? "").Trim().ToLowerInvariant();
            string filterLevel = GetString(payload, "level", null);
            string filterTypeMark = GetString(payload, "type_mark", null);

            RebarSpec spec = ParsePingfaAndPayload(pingfa, payload);

            // Resolve target host elements
            var hostIds = new List<int>();
            int singleId = GetInt(payload, "host_id", -1);
            if (singleId > 0) hostIds.Add(singleId);
            if (payload.ContainsKey("host_ids") && payload["host_ids"] is IEnumerable && !(payload["host_ids"] is string))
            {
                foreach (object item in (IEnumerable)payload["host_ids"])
                {
                    int v;
                    if (item != null && int.TryParse(item.ToString(), out v) && v > 0 && !hostIds.Contains(v))
                        hostIds.Add(v);
                }
            }

            var hosts = new List<Element>();
            var sortedLevels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>()
                .OrderBy(l => l.Elevation).ToList();
            Level lvFilter = !string.IsNullOrEmpty(filterLevel) ? RevitHelpers.GetLevel(doc, filterLevel) : null;
            if (!string.IsNullOrEmpty(filterLevel) && lvFilter == null)
                return new Dictionary<string, object> { { "ok", false }, { "error", "Level not found: " + filterLevel } };

            if (hostIds.Count > 0)
            {
                foreach (int hid in hostIds)
                {
                    Element el = doc.GetElement(new ElementId(hid));
                    if (el != null) hosts.Add(el);
                }
            }
            else if (!string.IsNullOrEmpty(targetCat))
            {
                BuiltInCategory bic = BuiltInCategory.OST_StructuralFraming;
                if (targetCat.Contains("col") || targetCat.Contains("柱")) bic = BuiltInCategory.OST_StructuralColumns;
                else if (targetCat.Contains("found") || targetCat.Contains("foot") || targetCat.Contains("基础")) bic = BuiltInCategory.OST_StructuralFoundation;
                else if (targetCat.Contains("floor") || targetCat.Contains("slab") || targetCat.Contains("板")) bic = BuiltInCategory.OST_Floors;

                foreach (Element el in new FilteredElementCollector(doc).OfCategory(bic).WhereElementIsNotElementType())
                {
                    if (lvFilter != null)
                    {
                        Level elv = ResolveElementLevel(doc, el, sortedLevels);
                        if (elv == null || elv.Id.IntegerValue != lvFilter.Id.IntegerValue) continue;
                    }
                    if (!string.IsNullOrEmpty(filterTypeMark))
                    {
                        Element et = doc.GetElement(el.GetTypeId());
                        string tm = "";
                        if (et != null)
                        {
                            Parameter ptm = et.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK);
                            if (ptm != null) tm = ptm.AsString() ?? "";
                        }
                        if (!string.Equals(tm, filterTypeMark, StringComparison.OrdinalIgnoreCase)
                            && (et == null || et.Name.IndexOf(filterTypeMark, StringComparison.OrdinalIgnoreCase) < 0))
                            continue;
                    }
                    hosts.Add(el);
                }
            }

            if (hosts.Count == 0)
                return new Dictionary<string, object> { { "ok", false }, { "error", "No host elements matched. Pass host_id, host_ids=[...], or target_category='beams'|'columns'|'foundations'|'floors'." } };

            if (dryRun)
            {
                var validHostPreview = new List<object>();
                var invalidHostPreview = new List<string>();
                int existingRebarCount = 0;
                foreach (Element host in hosts)
                {
                    bool isFloor = host is Floor;
                    bool valid = RebarHostData.IsValidHost(host) || isFloor;
                    string catNm = host.Category != null ? host.Category.Name : host.GetType().Name;
                    if (!valid)
                    {
                        invalidHostPreview.Add(string.Format("#{0} ({1}) 非有效混凝土钢筋宿主", host.Id.IntegerValue, catNm));
                        continue;
                    }
                    if (RebarHostData.IsValidHost(host))
                    {
                        try
                        {
                            RebarHostData rhd = RebarHostData.GetRebarHostData(host);
                            if (rhd != null) existingRebarCount += rhd.GetRebarsInHost().Count;
                        }
                        catch { }
                    }
                    if (validHostPreview.Count < 25)
                    {
                        validHostPreview.Add(new Dictionary<string, object>
                        {
                            { "id", host.Id.IntegerValue },
                            { "category", catNm },
                            { "name", host.Name }
                        });
                    }
                }
                var parsedSpec = new Dictionary<string, object>
                {
                    { "raw_pingfa", spec.RawPingfa },
                    { "cover_mm", spec.CoverMm },
                    { "top_count", spec.TopCount }, { "top_dia_mm", spec.TopDiaMm },
                    { "bottom_count", spec.BottomCount }, { "bottom_dia_mm", spec.BottomDiaMm },
                    { "waist_count", spec.WaistCount }, { "waist_dia_mm", spec.WaistDiaMm },
                    { "total_count", spec.TotalCount }, { "main_dia_mm", spec.MainDiaMm },
                    { "stirrup_dia_mm", spec.StirrupDiaMm },
                    { "stirrup_dense_spacing_mm", spec.StirrupDenseMm },
                    { "stirrup_normal_spacing_mm", spec.StirrupNormalMm },
                    { "stirrup_hooks", spec.UseStirrupHooks },
                    { "x_dia_mm", spec.XDiaMm }, { "x_spacing_mm", spec.XSpacingMm },
                    { "y_dia_mm", spec.YDiaMm }, { "y_spacing_mm", spec.YSpacingMm },
                    { "top_mesh", spec.TopMesh }
                };
                return new Dictionary<string, object>
                {
                    { "ok", true },
                    { "dry_run", true },
                    { "matched_hosts_count", hosts.Count },
                    { "valid_hosts_count", hosts.Count - invalidHostPreview.Count },
                    { "invalid_hosts", invalidHostPreview },
                    { "existing_rebar_sets_in_hosts", existingRebarCount },
                    { "replace_existing", replaceExisting },
                    { "parsed_spec", parsedSpec },
                    { "hosts_preview", validHostPreview },
                    { "hint", "预览模式未生成任何钢筋。核对 parsed_spec 与 valid_hosts_count 无误后请传 dry_run=false 正式配筋。" }
                };
            }

            var views3d = new FilteredElementCollector(doc).OfClass(typeof(View3D)).Cast<View3D>().Where(v => !v.IsTemplate).ToList();
            bool hasDedicatedRebar3d = views3d.Any(v => IsDedicatedRebarView(v.Name));
            // v5.0.1 Fix #7a: Only set unobscured on Section cuts (never bleed dark rebar through exterior Elevations!)
            var secViews = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>()
                .Where(v => !v.IsTemplate && v.ViewType == ViewType.Section).ToList();

            var allCreatedIds = new List<ElementId>();
            var hostResults = new List<object>();
            var skippedHosts = new List<string>();
            int totalBars = 0;
            double totalLenM = 0.0;
            double totalKg = 0.0;

            BridgeFailurePreprocessor pre;
            TransactionStatus txStatus = TransactionStatus.Uninitialized;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Create 3D Reinforcement (v5.0)", out pre))
            {
                RebarHookType hook135 = GetOrCreateSeismicHook135(doc);

                foreach (Element host in hosts)
                {
                    // Auto-enable Structural flag on Floors if user wants to reinforce a slab
                    Floor flHost = host as Floor;
                    if (flHost != null && !RebarHostData.IsValidHost(host))
                    {
                        Parameter sp = flHost.get_Parameter(BuiltInParameter.FLOOR_PARAM_IS_STRUCTURAL);
                        if (sp != null && !sp.IsReadOnly)
                        {
                            try { sp.Set(1); doc.Regenerate(); } catch { }
                        }
                    }

                    if (!RebarHostData.IsValidHost(host))
                    {
                        string catNm = host.Category != null ? host.Category.Name : host.GetType().Name;
                        skippedHosts.Add(string.Format(
                            "构件 #{0} ({1}) 不是有效混凝土钢筋宿主；若是建筑柱请改用 revit_create_columns(structural=true) 创建混凝土结构柱(OST_StructuralColumns)",
                            host.Id.IntegerValue, catNm));
                        continue;
                    }

                    if (replaceExisting)
                    {
                        try
                        {
                            RebarHostData rhd = RebarHostData.GetRebarHostData(host);
                            if (rhd != null)
                            {
                                var oldIds = rhd.GetRebarsInHost().Select(r => r.Id).ToList();
                                if (oldIds.Count > 0) doc.Delete(oldIds);
                            }
                        }
                        catch { }
                    }

                    int cid = host.Category != null ? host.Category.Id.IntegerValue : 0;
                    List<Rebar> made;
                    string modeUsed;
                    if (cid == (int)BuiltInCategory.OST_StructuralFraming)
                    {
                        modeUsed = "beam";
                        made = ReinforceBeam(doc, host as FamilyInstance, spec, hook135);
                    }
                    else if (cid == (int)BuiltInCategory.OST_StructuralColumns)
                    {
                        modeUsed = "column";
                        made = ReinforceColumn(doc, host as FamilyInstance, spec, hook135);
                    }
                    else if (cid == (int)BuiltInCategory.OST_StructuralFoundation)
                    {
                        modeUsed = "foundation";
                        made = ReinforceFootingOrSlab(doc, host, spec, false);
                    }
                    else if (cid == (int)BuiltInCategory.OST_Floors)
                    {
                        modeUsed = "slab";
                        made = ReinforceFootingOrSlab(doc, host, spec, true);
                    }
                    else
                    {
                        skippedHosts.Add(string.Format("暂不支持自动配筋的构件类别: #{0} ({1})", host.Id.IntegerValue, host.Category != null ? host.Category.Name : "?"));
                        continue;
                    }

                    doc.Regenerate();
                    int hBars = 0; double hLen = 0.0; double hKg = 0.0;
                    foreach (Rebar rb in made)
                    {
                        EnableRebar3DVisibility(rb, views3d, secViews, spec.ShowSolid3D, hasDedicatedRebar3d);
                        allCreatedIds.Add(rb.Id);
                        int q; double lm, kg, dm;
                        ComputeRebarSteelStats(doc, rb, out q, out lm, out kg, out dm);
                        hBars += q; hLen += lm; hKg += kg;
                    }
                    totalBars += hBars;
                    totalLenM += hLen;
                    totalKg += hKg;

                    hostResults.Add(new Dictionary<string, object>
                    {
                        { "host_id", host.Id.IntegerValue },
                        { "mode", modeUsed },
                        { "rebar_sets_created", made.Count },
                        { "bar_count", hBars },
                        { "total_length_m", Math.Round(hLen, 2) },
                        { "steel_weight_kg", Math.Round(hKg, 2) }
                    });
                }

                TagBatch(doc, allCreatedIds, batchId);
                doc.Regenerate();
                txStatus = tx.Commit();
            }

            bool committedRebar = (txStatus == TransactionStatus.Committed);
            var aliveRebar = committedRebar ? allCreatedIds.Where(id => doc.GetElement(id) != null).ToList() : new List<ElementId>();
            if (committedRebar && aliveRebar.Count > 0) RecordCommittedBatch(doc, batchId, aliveRebar);
            return new Dictionary<string, object>
            {
                { "ok", committedRebar && pre.Errors.Count == 0 && aliveRebar.Count > 0 },
                { "committed", committedRebar },
                { "tx_status", txStatus.ToString() },
                { "batch_id", batchId },
                { "pingfa_input", pingfa },
                { "hosts_reinforced", committedRebar ? hostResults.Count : 0 },
                { "total_rebar_sets", aliveRebar.Count },
                { "succeeded_ids", aliveRebar.Select(x => x.IntegerValue).ToList() },
                { "total_bars", committedRebar ? totalBars : 0 },
                { "total_length_m", committedRebar ? Math.Round(totalLenM, 2) : 0.0 },
                { "total_steel_weight_kg", committedRebar ? Math.Round(totalKg, 2) : 0.0 },
                { "show_solid_in_3d", spec.ShowSolid3D },
                { "host_results", committedRebar ? hostResults : new List<object>() },
                { "skipped_hosts", skippedHosts },
                { "warnings", pre.Warnings },
                { "failure_errors", pre.Errors }
            };
        }
    }
}

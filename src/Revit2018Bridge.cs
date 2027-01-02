using System;
using System.CodeDom.Compiler;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using Microsoft.CSharp;
using Autodesk.Revit.ApplicationServices;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Events;
using Autodesk.Revit.DB.Structure;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;

namespace Revit2018Bridge
{
    // =========================================================================
    // 1. Failure Preprocessor: Eliminates modal warning/error popups forever!
    // =========================================================================
    public class BridgeFailurePreprocessor : IFailuresPreprocessor
    {
        public readonly List<string> Warnings = new List<string>();
        public readonly List<string> Errors = new List<string>();

        public FailureProcessingResult PreprocessFailures(FailuresAccessor failuresAccessor)
        {
            IList<FailureMessageAccessor> failures = failuresAccessor.GetFailureMessages();
            if (failures == null || failures.Count == 0)
                return FailureProcessingResult.Continue;

            bool hasFatalError = false;
            foreach (FailureMessageAccessor f in failures)
            {
                string desc = f.GetDescriptionText();
                FailureSeverity sev = f.GetSeverity();
                if (sev == FailureSeverity.Warning)
                {
                    Warnings.Add(desc);
                    failuresAccessor.DeleteWarning(f);
                }
                else
                {
                    Errors.Add(desc);
                    hasFatalError = true;
                }
            }

            if (hasFatalError)
            {
                return FailureProcessingResult.ProceedWithRollBack;
            }
            return FailureProcessingResult.Continue;
        }
    }

    public class BridgeFamilyLoadOptions : IFamilyLoadOptions
    {
        private readonly bool _overwrite;
        public BridgeFamilyLoadOptions(bool overwrite) { _overwrite = overwrite; }

        public bool OnFamilyFound(bool familyInUse, out bool overwriteParameterValues)
        {
            overwriteParameterValues = _overwrite;
            return true;
        }

        public bool OnSharedFamilyFound(Family sharedFamily, bool familyInUse, out FamilySource source, out bool overwriteParameterValues)
        {
            source = FamilySource.Family;
            overwriteParameterValues = _overwrite;
            return true;
        }
    }

    // =========================================================================
    // 2. Shared Geometry & Revit 2018 Helpers (usable by endpoints & /exec!)
    // =========================================================================
    public static class RevitHelpers
    {
        public static double MM(double mm) { return mm / 304.8; }
        public static double ToMM(double ft) { return Math.Round(ft * 304.8, 2); }
        public static XYZ PT(double x_mm, double y_mm, double z_mm) { return new XYZ(x_mm / 304.8, y_mm / 304.8, z_mm / 304.8); }

        public static Transaction StartSafeTx(Document doc, string name, out BridgeFailurePreprocessor pre)
        {
            pre = new BridgeFailurePreprocessor();
            var tx = new Transaction(doc, name);
            var fho = tx.GetFailureHandlingOptions();
            fho.SetFailuresPreprocessor(pre);
            fho.SetClearAfterRollback(true);
            tx.SetFailureHandlingOptions(fho);
            tx.Start();
            return tx;
        }

        public static Level GetLevel(Document doc, string name)
        {
            if (doc == null || string.IsNullOrWhiteSpace(name)) return null;
            string clean = name.Trim();
            var all = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().ToList();
            Level exact = all.FirstOrDefault(l => string.Equals(l.Name, clean, StringComparison.OrdinalIgnoreCase));
            if (exact != null) return exact;
            // v5.2.0: tolerate LLM passing "檐口 (6600mm)" or "2F (3300 mm)" by stripping trailing elevation annotation
            string bare = Regex.Replace(clean, @"\s*[\(（]\s*-?\d+(?:\.\d+)?\s*mm\s*[\)）]\s*$", "", RegexOptions.IgnoreCase).Trim();
            if (!string.IsNullOrEmpty(bare) && !string.Equals(bare, clean, StringComparison.OrdinalIgnoreCase))
            {
                exact = all.FirstOrDefault(l => string.Equals(l.Name, bare, StringComparison.OrdinalIgnoreCase));
                if (exact != null) return exact;
            }
            return null;
        }

        public static bool TryParseFiniteDouble(object val, out double res)
        {
            res = 0.0;
            if (val == null || val is bool) return false;
            if (val is double)
            {
                double d = (double)val;
                if (double.IsNaN(d) || double.IsInfinity(d)) return false;
                res = d;
                return true;
            }
            if (val is float)
            {
                float f = (float)val;
                if (float.IsNaN(f) || float.IsInfinity(f)) return false;
                res = f;
                return true;
            }
            if (val is int) { res = (int)val; return true; }
            if (val is long) { res = (long)val; return true; }
            if (val is decimal) { res = (double)(decimal)val; return true; }
            double parsed;
            if (double.TryParse(val.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out parsed)
                && !double.IsNaN(parsed) && !double.IsInfinity(parsed))
            {
                res = parsed;
                return true;
            }
            return false;
        }

        public static bool TryParseStrictInt(object val, out int res)
        {
            res = 0;
            if (val == null || val is bool) return false;
            if (val is int) { res = (int)val; return true; }
            if (val is long)
            {
                long l = (long)val;
                if (l < int.MinValue || l > int.MaxValue) return false;
                res = (int)l;
                return true;
            }
            if (val is double)
            {
                double d = (double)val;
                if (double.IsNaN(d) || double.IsInfinity(d) || Math.Abs(d - Math.Truncate(d)) > 1e-9 || d < int.MinValue || d > int.MaxValue) return false;
                res = (int)Math.Truncate(d);
                return true;
            }
            if (val is float)
            {
                float f = (float)val;
                if (float.IsNaN(f) || float.IsInfinity(f) || Math.Abs(f - Math.Truncate(f)) > 1e-6f) return false;
                res = (int)Math.Truncate(f);
                return true;
            }
            if (val is decimal)
            {
                decimal m = (decimal)val;
                if (m != Math.Truncate(m) || m < int.MinValue || m > int.MaxValue) return false;
                res = (int)m;
                return true;
            }
            string s = val.ToString().Trim();
            if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out res)) return true;
            return false;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(SafeFileHandle hFile, StringBuilder lpszFilePath, uint cchFilePath, uint dwFlags);

        public static string TryGetCanonicalPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return "";
            string full;
            try { full = Path.GetFullPath(path); }
            catch { full = path; }
            try
            {
                if (File.Exists(full))
                {
                    using (var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        var sb = new StringBuilder(1024);
                        uint len = GetFinalPathNameByHandleW(fs.SafeFileHandle, sb, (uint)sb.Capacity, 0);
                        if (len > 0 && len < (uint)sb.Capacity)
                        {
                            string canon = sb.ToString();
                            if (canon.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
                                canon = @"\\" + canon.Substring(8);
                            else if (canon.StartsWith(@"\\?\", StringComparison.OrdinalIgnoreCase))
                                canon = canon.Substring(4);
                            return canon;
                        }
                    }
                }
            }
            catch { }
            return full;
        }

        public static void ParseRgb(double[] rgb, string paramName, byte defR, byte defG, byte defB, out byte r, out byte g, out byte b)
        {
            if (rgb == null || rgb.Length == 0)
            {
                r = defR; g = defG; b = defB;
                return;
            }
            if (rgb.Length != 3)
                throw new ArgumentException(string.Format("Parameter '{0}' must contain exactly 3 integer values [r, g, b] in [0, 255] (got {1}).", paramName, rgb.Length));
            for (int i = 0; i < 3; i++)
            {
                if (double.IsNaN(rgb[i]) || double.IsInfinity(rgb[i]) || rgb[i] < 0.0 || rgb[i] > 255.0 || Math.Abs(rgb[i] - Math.Round(rgb[i])) > 1e-6)
                    throw new ArgumentException(string.Format(CultureInfo.InvariantCulture, "Parameter '{0}[{1}]' must be an integer in [0, 255] (got {2}).", paramName, i, rgb[i]));
            }
            r = (byte)Math.Round(rgb[0]);
            g = (byte)Math.Round(rgb[1]);
            b = (byte)Math.Round(rgb[2]);
        }

        private static string TryReadStringProp(object obj, string propName)
        {
            if (obj == null) return "";
            try
            {
                PropertyInfo pi = obj.GetType().GetProperty(propName, BindingFlags.Public | BindingFlags.Instance);
                if (pi != null && pi.PropertyType == typeof(string))
                    return (pi.GetValue(obj, null) as string) ?? "";
            }
            catch { }
            return "";
        }

        private static readonly string[] DestructiveDialogKeywords = new string[]
        {
            "delete", "remove", "overwrite", "discard", "purge", "lose", "replace",
            "save changes", "continue", "cannot be undone", "irreversible", "unload",
            "detach", "reset", "clear", "destroy", "revert", "override", "unjoin",
            "close without saving", "yes to all", "confirm", "permanently",
            "删除", "移除", "覆盖", "替换", "放弃", "丢失", "保存更改", "继续",
            "无法撤销", "清除", "重置", "取消关联", "分离", "不保存", "永久"
        };

        public static bool TryDismissModalDialogSafely(DialogBoxShowingEventArgs e, out string note)
        {
            string dlgId = (e != null && !string.IsNullOrEmpty(e.DialogId)) ? e.DialogId : "";
            TaskDialogShowingEventArgs td = e as TaskDialogShowingEventArgs;
            MessageBoxShowingEventArgs mb = e as MessageBoxShowingEventArgs;

            var textParts = new List<string>();
            if (td != null)
            {
                string mi = TryReadStringProp(td, "MainInstruction");
                string mc = TryReadStringProp(td, "MainContent");
                string title = TryReadStringProp(td, "Title");
                if (!string.IsNullOrWhiteSpace(title)) textParts.Add(title.Trim());
                if (!string.IsNullOrWhiteSpace(mi)) textParts.Add(mi.Trim());
                if (!string.IsNullOrWhiteSpace(mc)) textParts.Add(mc.Trim());
                if (!string.IsNullOrWhiteSpace(td.Message)) textParts.Add(td.Message.Trim());
            }
            else if (mb != null)
            {
                if (!string.IsNullOrWhiteSpace(mb.Message)) textParts.Add(mb.Message.Trim());
            }

            string rawText = string.Join(" | ", textParts.Distinct(StringComparer.OrdinalIgnoreCase));
            string dlgMsg = string.IsNullOrEmpty(rawText) ? "" : (" — " + rawText);
            string displayId = string.IsNullOrEmpty(dlgId) ? "(unknown_dialog)" : dlgId;

            string combined = (dlgId + " " + rawText).ToLowerInvariant();
            bool looksDestructive = false;
            for (int ki = 0; ki < DestructiveDialogKeywords.Length; ki++)
            {
                if (combined.Contains(DestructiveDialogKeywords[ki]))
                {
                    looksDestructive = true;
                    break;
                }
            }
            // Only consider Ok fallback when we actually inspected non-empty dialog text AND it is strictly non-destructive!
            bool hasInspectableText = !string.IsNullOrWhiteSpace(rawText);

            var tryResults = new List<int>();
            if (td != null)
            {
                // Always prefer Cancel first (safe across ALL Yes/No/Cancel polarities).
                tryResults.Add((int)TaskDialogResult.Cancel);
                // NEVER click No/Close on destructive or uninspectable dialogs (e.g. "Save changes? Yes/No" where No discards unsaved work!)
                if (!looksDestructive && hasInspectableText)
                {
                    tryResults.Add((int)TaskDialogResult.No);
                    tryResults.Add((int)TaskDialogResult.Close);
                    if (e != null && !e.Cancellable)
                        tryResults.Add((int)TaskDialogResult.Ok);
                }
            }
            else if (mb != null)
            {
                // Win32 MessageBox: 2=IDCANCEL, 7=IDNO, 1=IDOK. DialogType low nibble 0 == MB_OK (pure single-OK info box).
                int mbButtons = mb.DialogType & 0x0F;
                tryResults.Add(2);
                if (!looksDestructive && hasInspectableText)
                {
                    tryResults.Add(7);
                    if (mbButtons == 0 && e != null && !e.Cancellable)
                        tryResults.Add(1);
                }
            }
            else
            {
                // Unknown dialog class: ONLY safe Cancel (never No/Close/Ok).
                tryResults.Add((int)TaskDialogResult.Cancel);
            }

            string lastErr = null;
            for (int ri = 0; ri < tryResults.Count; ri++)
            {
                try
                {
                    if (e != null && e.OverrideResult(tryResults[ri]))
                    {
                        note = string.Format("Auto-dismissed Revit modal dialog [{0}] (result={1}, cancellable={2}, destructive_guard={3}){4}",
                            displayId, tryResults[ri], e.Cancellable, looksDestructive, dlgMsg);
                        return true;
                    }
                }
                catch (Exception exDlg)
                {
                    lastErr = exDlg.Message;
                }
            }
            note = string.Format("Revit modal dialog [{0}] could not be safely dismissed without destructive confirmation (cancellable={1}, destructive_guard={2}, inspectable_text={3}{4}){5}",
                displayId, e != null && e.Cancellable, looksDestructive, hasInspectableText, lastErr != null ? (", err=" + lastErr) : "", dlgMsg);
            return false;
        }

        public static bool IsSymbolInUse(Document doc, ElementId symbolId)
        {
            if (doc == null || symbolId == null || symbolId == ElementId.InvalidElementId) return false;
            return new FilteredElementCollector(doc).OfClass(typeof(FamilyInstance)).Cast<FamilyInstance>()
                .Any(fi => fi.Symbol != null && fi.Symbol.Id.IntegerValue == symbolId.IntegerValue);
        }

        public sealed class ReadonlyDocHandle : IDisposable
        {
            public Document Doc;
            public bool OpenedByUs;
            public bool ReadonlyIsolated;
            public string TempCopyPath;

            public void Dispose()
            {
                if (OpenedByUs && Doc != null)
                {
                    try
                    {
                        if (Doc.IsValidObject) Doc.Close(false);
                    }
                    catch { }
                    Doc = null;
                }
                if (!string.IsNullOrEmpty(TempCopyPath))
                {
                    try
                    {
                        if (File.Exists(TempCopyPath))
                        {
                            File.SetAttributes(TempCopyPath, FileAttributes.Normal);
                            File.Delete(TempCopyPath);
                        }
                    }
                    catch { }
                    TempCopyPath = null;
                }
            }
        }

        private class OpenDocSnapshot
        {
            public Document Doc;
            public int Hash;
            public string FullPath;
            public string CanonPath;
            public string Title;
        }

        private static bool MatchesPriorDoc(OpenDocSnapshot snap, Document candidate)
        {
            if (snap == null || snap.Doc == null || candidate == null) return false;
            if (ReferenceEquals(snap.Doc, candidate)) return true;
            try { if (snap.Doc.Equals(candidate)) return true; } catch { }
            try
            {
                if (snap.Hash == candidate.GetHashCode() && string.Equals(snap.Title, candidate.Title, StringComparison.Ordinal))
                {
                    string cp = !string.IsNullOrEmpty(candidate.PathName) ? TryGetCanonicalPath(Path.GetFullPath(candidate.PathName)) : "";
                    if (!string.IsNullOrEmpty(cp) && string.Equals(snap.CanonPath, cp, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            catch { }
            return false;
        }

        public static bool TryOpenReadonlyDocument(UIApplication uiapp, string path, bool isRvt, out ReadonlyDocHandle handle, out string error)
        {
            handle = null;
            error = null;
            if (uiapp == null || string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                error = "File not found: " + (path ?? "");
                return false;
            }
            string fullTarget = Path.GetFullPath(path);
            string canonTarget = TryGetCanonicalPath(fullTarget);

            // Snapshot ALL currently open Document handles BEFORE opening (defends against symlinks, junctions, SUBST, 8.3 & UNC aliases!)
            var beforeDocs = new List<OpenDocSnapshot>();
            foreach (Document openDoc in uiapp.Application.Documents)
            {
                if (openDoc == null) continue;
                string oFull = "", oCanon = "";
                if (!string.IsNullOrEmpty(openDoc.PathName))
                {
                    try
                    {
                        oFull = Path.GetFullPath(openDoc.PathName);
                        oCanon = TryGetCanonicalPath(oFull);
                    }
                    catch { }
                }
                beforeDocs.Add(new OpenDocSnapshot
                {
                    Doc = openDoc,
                    Hash = openDoc.GetHashCode(),
                    FullPath = oFull,
                    CanonPath = oCanon,
                    Title = openDoc.Title ?? ""
                });
                if (!string.IsNullOrEmpty(oFull)
                    && (string.Equals(oFull, fullTarget, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(oCanon, canonTarget, StringComparison.OrdinalIgnoreCase)))
                {
                    handle = new ReadonlyDocHandle { Doc = openDoc, OpenedByUs = false, ReadonlyIsolated = false };
                    return true;
                }
            }

            string tempCopy = null;
            Document openedDoc = null;
            bool openedByUs = false;
            try
            {
                OpenOptions opts = new OpenOptions();
                opts.Audit = false;
                bool isWorkshared = false;
                if (isRvt)
                {
                    // NEVER swallow BasicFileInfo failures — could accidentally open a workshared Central file attached!
                    BasicFileInfo bfi;
                    try
                    {
                        bfi = BasicFileInfo.Extract(canonTarget);
                    }
                    catch (Exception exBfi)
                    {
                        error = "Refusing to open RVT read-only because BasicFileInfo.Extract failed (cannot verify worksharing/detach safety): " + exBfi.Message;
                        return false;
                    }
                    if (bfi == null)
                    {
                        error = "Refusing to open RVT read-only because BasicFileInfo.Extract returned null (cannot verify worksharing/detach safety).";
                        return false;
                    }
                    isWorkshared = bfi.IsWorkshared;
                    if (isWorkshared)
                        opts.DetachFromCentralOption = DetachFromCentralOption.DetachAndPreserveWorksets;
                }

                string openPath = canonTarget;
                bool isolated = isWorkshared;
                // True read-only isolation for non-workshared .rvt and all .rfa files: copy to a read-only temp file so the original is NEVER locked or mutated!
                if (!isWorkshared)
                {
                    string ext = Path.GetExtension(canonTarget);
                    if (string.IsNullOrEmpty(ext)) ext = isRvt ? ".rvt" : ".rfa";
                    string tmpDir = Path.Combine(Path.GetTempPath(), "Revit2018Bridge_Readonly");
                    Directory.CreateDirectory(tmpDir);
                    tempCopy = Path.Combine(tmpDir, "ro_" + Guid.NewGuid().ToString("N") + ext);
                    File.Copy(canonTarget, tempCopy, true);
                    File.SetAttributes(tempCopy, FileAttributes.ReadOnly);
                    openPath = tempCopy;
                    isolated = true;
                }

                ModelPath mp = ModelPathUtils.ConvertUserVisiblePathToModelPath(openPath);
                openedDoc = uiapp.Application.OpenDocumentFile(mp, opts);
                if (openedDoc == null)
                {
                    error = "Revit returned null when opening document: " + canonTarget;
                    if (!string.IsNullOrEmpty(tempCopy) && File.Exists(tempCopy))
                    {
                        try { File.SetAttributes(tempCopy, FileAttributes.Normal); File.Delete(tempCopy); } catch { }
                    }
                    return false;
                }
                // Multi-signal identity check against pre-open snapshot: NEVER mark an already-open doc as openedByUs!
                Document docRef = openedDoc;
                bool wasAlreadyOpen = beforeDocs.Any(s => MatchesPriorDoc(s, docRef));
                openedByUs = !wasAlreadyOpen;
                handle = new ReadonlyDocHandle
                {
                    Doc = openedDoc,
                    OpenedByUs = openedByUs,
                    ReadonlyIsolated = isolated,
                    TempCopyPath = tempCopy
                };
                return true;
            }
            catch (Exception ex)
            {
                // Clean up any partially opened orphan document and temp copy!
                if (openedDoc != null)
                {
                    Document docRef = openedDoc;
                    bool wasAlreadyOpen = beforeDocs.Any(s => MatchesPriorDoc(s, docRef));
                    if (!wasAlreadyOpen)
                    {
                        try { if (openedDoc.IsValidObject) openedDoc.Close(false); } catch { }
                    }
                }
                if (!string.IsNullOrEmpty(tempCopy) && File.Exists(tempCopy))
                {
                    try { File.SetAttributes(tempCopy, FileAttributes.Normal); File.Delete(tempCopy); } catch { }
                }
                error = "Failed to open document read-only: " + ex.Message;
                return false;
            }
        }

        public static bool SetFloorTypeThicknessMM(FloorType ft, double thicknessMm)
        {
            if (ft == null || double.IsNaN(thicknessMm) || double.IsInfinity(thicknessMm) || thicknessMm <= 10.0) return false;
            CompoundStructure cs = ft.GetCompoundStructure();
            if (cs == null) return false;
            IList<CompoundStructureLayer> layers = cs.GetLayers();
            if (layers == null || layers.Count == 0) return false;

            var resizable = new List<int>();
            int targetIdx = -1;
            for (int i = 0; i < layers.Count; i++)
            {
                if (layers[i].Function == MaterialFunctionAssignment.Membrane) continue;
                resizable.Add(i);
                if (targetIdx < 0 && layers[i].Function == MaterialFunctionAssignment.Structure)
                    targetIdx = i;
            }
            if (resizable.Count == 0) return false;
            if (targetIdx < 0) targetIdx = resizable[0];

            double otherFt = 0.0;
            for (int i = 0; i < resizable.Count; i++)
            {
                int idx = resizable[i];
                if (idx != targetIdx) otherFt += layers[idx].Width;
            }

            double targetFt = MM(thicknessMm);
            double newStructFt = targetFt - otherFt;
            if (newStructFt <= MM(5.0))
            {
                double curTotal = 0.0;
                for (int i = 0; i < resizable.Count; i++) curTotal += layers[resizable[i]].Width;
                if (curTotal <= 1e-6)
                {
                    cs.SetLayerWidth(targetIdx, targetFt);
                }
                else
                {
                    double scale = targetFt / curTotal;
                    double assigned = 0.0;
                    for (int i = 0; i < resizable.Count; i++)
                    {
                        int idx = resizable[i];
                        if (idx == targetIdx) continue;
                        double w = Math.Max(MM(1.0), layers[idx].Width * scale);
                        cs.SetLayerWidth(idx, w);
                        assigned += w;
                    }
                    double rem = targetFt - assigned;
                    if (rem < MM(1.0)) return false;
                    cs.SetLayerWidth(targetIdx, rem);
                }
            }
            else
            {
                cs.SetLayerWidth(targetIdx, newStructFt);
            }

            ft.SetCompoundStructure(cs);
            // Read-back verification: ensure thickness actually took effect!
            CompoundStructure checkCs = ft.GetCompoundStructure();
            if (checkCs == null) return false;
            double actualMm = ToMM(checkCs.GetWidth());
            return Math.Abs(actualMm - thicknessMm) <= 2.0;
        }

        public static string FindFamilyTemplate(string kind)
        {
            string k = (kind ?? "generic").Trim().ToLowerInvariant();
            string[] preferred;
            if (k == "window" || k == "窗")
                preferred = new[] { "公制窗.rft", "Metric Window.rft" };
            else if (k == "door" || k == "门")
                preferred = new[] { "公制门.rft", "Metric Door.rft" };
            else if (k == "furniture" || k == "家具")
                preferred = new[] { "公制家具.rft", "Metric Furniture.rft" };
            else if (k == "planting" || k == "植物" || k == "tree")
                preferred = new[] { "公制植物.rft", "Metric Planting.rft", "公制RPC.rft" };
            else if (k == "wall_generic" || k == "基于墙")
                preferred = new[] { "基于墙的公制常规模型.rft", "Metric Generic Model wall based.rft" };
            else
                preferred = new[] { "公制常规模型.rft", "Metric Generic Model.rft" };

            string[] dirs = new[]
            {
                @"C:\ProgramData\Autodesk\RVT 2018\Family Templates\Chinese",
                @"C:\ProgramData\Autodesk\RVT 2018\Family Templates\China",
                @"C:\ProgramData\Autodesk\RVT 2018\Family Templates\English",
                @"C:\ProgramData\Autodesk\RVT 2018\Family Templates"
            };
            foreach (string fn in preferred)
            {
                foreach (string d in dirs)
                {
                    if (!Directory.Exists(d)) continue;
                    string exact = Path.Combine(d, fn);
                    if (File.Exists(exact)) return exact;
                }
            }
            string root = @"C:\ProgramData\Autodesk\RVT 2018\Family Templates";
            if (Directory.Exists(root))
            {
                var all = Directory.GetFiles(root, "*.rft", SearchOption.AllDirectories);
                foreach (string fn in preferred)
                {
                    string hit = all.FirstOrDefault(p => string.Equals(Path.GetFileName(p), fn, StringComparison.OrdinalIgnoreCase));
                    if (!string.IsNullOrEmpty(hit)) return hit;
                }
            }
            return null;
        }

        public static ElementId CreateFamilyMaterial(Document targetDoc, string name, int r, int g, int b, int transparency)
        {
            if (targetDoc == null || string.IsNullOrWhiteSpace(name)) return ElementId.InvalidElementId;
            Material m = new FilteredElementCollector(targetDoc).OfClass(typeof(Material)).Cast<Material>()
                .FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
            if (m == null)
            {
                ElementId mid = Material.Create(targetDoc, name);
                m = targetDoc.GetElement(mid) as Material;
            }
            if (m != null)
            {
                m.Color = new Color((byte)Math.Max(0, Math.Min(255, r)), (byte)Math.Max(0, Math.Min(255, g)), (byte)Math.Max(0, Math.Min(255, b)));
                m.Transparency = Math.Max(0, Math.Min(100, transparency));
                return m.Id;
            }
            return ElementId.InvalidElementId;
        }

        public static View FindView(Document doc, string viewName, string viewType, int viewId)
        {
            if (viewId > 0)
            {
                var v = doc.GetElement(new ElementId(viewId)) as View;
                if (v != null && !v.IsTemplate) return v;
            }
            if (!string.IsNullOrEmpty(viewName))
            {
                var views = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>()
                    .Where(v => !v.IsTemplate && string.Equals(v.Name, viewName, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (!string.IsNullOrEmpty(viewType))
                {
                    var exact = views.FirstOrDefault(v => string.Equals(v.ViewType.ToString(), viewType, StringComparison.OrdinalIgnoreCase));
                    if (exact != null) return exact;
                }
                if (views.Count > 0) return views[0];
            }
            return null;
        }

        /// <summary>
        /// Non-mutating lookup/duplication ONLY for callers that will NOT modify parameters on the returned symbol.
        /// Returns null if baseSymbolId does not exist or Duplicate() fails (never falls back to baseSym on duplicate failure).
        /// </summary>
        public static FamilySymbol GetOrDupReadOnly(Document doc, int baseSymbolId, string newName)
        {
            var baseSym = doc.GetElement(new ElementId(baseSymbolId)) as FamilySymbol;
            if (baseSym == null) return null;
            if (string.IsNullOrEmpty(newName) || string.Equals(baseSym.Name, newName, StringComparison.OrdinalIgnoreCase))
            {
                if (!baseSym.IsActive) baseSym.Activate();
                return baseSym;
            }
            foreach (ElementId sid in baseSym.Family.GetFamilySymbolIds())
            {
                var s = doc.GetElement(sid) as FamilySymbol;
                if (s != null && string.Equals(s.Name, newName, StringComparison.OrdinalIgnoreCase))
                {
                    if (!s.IsActive) s.Activate();
                    return s;
                }
            }
            var ns = baseSym.Duplicate(newName) as FamilySymbol;
            if (ns != null && !ns.IsActive) ns.Activate();
            return ns;
        }

        /// <summary>
        /// Safe duplicate-or-get for editing: NEVER returns an in-use shared FamilySymbol.
        /// If the target symbol name is already used by existing instances in the document, duplicates to a unique name.
        /// </summary>
        public static FamilySymbol DupOrGet(Document doc, int baseSymbolId, string newName)
        {
            var baseSym = doc.GetElement(new ElementId(baseSymbolId)) as FamilySymbol;
            if (baseSym == null) return null;
            string wantName = string.IsNullOrWhiteSpace(newName) ? (baseSym.Name + "_edit") : newName.Trim();
            bool createdNew;
            return DupOrGetForEdit(doc, baseSymbolId, wantName, null, out createdNew);
        }

        public static FamilySymbol DupOrGetForEdit(Document doc, int baseSymbolId, string desiredName, Func<FamilySymbol, bool> matchesDesired, out bool createdNew)
        {
            bool reusedInUse;
            return DupOrGetForEdit(doc, baseSymbolId, desiredName, matchesDesired, out createdNew, out reusedInUse);
        }

        public static FamilySymbol DupOrGetForEdit(Document doc, int baseSymbolId, string desiredName, Func<FamilySymbol, bool> matchesDesired, out bool createdNew, out bool reusedInUse)
        {
            createdNew = false;
            reusedInUse = false;
            var baseSym = doc.GetElement(new ElementId(baseSymbolId)) as FamilySymbol;
            if (baseSym == null) return null;

            string wantName = string.IsNullOrWhiteSpace(desiredName) ? (baseSym.Name + "_edit") : desiredName.Trim();
            var familySymbols = new List<FamilySymbol>();
            foreach (ElementId sid in baseSym.Family.GetFamilySymbolIds())
            {
                var s = doc.GetElement(sid) as FamilySymbol;
                if (s != null) familySymbols.Add(s);
            }

            FamilySymbol existing = familySymbols.FirstOrDefault(s => string.Equals(s.Name, wantName, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                bool inUse = IsSymbolInUse(doc, existing.Id);
                // Reuse existing symbol ONLY if it is unused OR already exactly matches desired parameters (caller must skip rewriting when reusedInUse==true!)
                if (!inUse || (matchesDesired != null && matchesDesired(existing)))
                {
                    if (!existing.IsActive) existing.Activate();
                    reusedInUse = inUse;
                    return existing;
                }
            }

            string uniqueName = wantName;
            int sfx = 2;
            while (familySymbols.Any(s => string.Equals(s.Name, uniqueName, StringComparison.OrdinalIgnoreCase)))
            {
                uniqueName = wantName + "_" + sfx;
                sfx++;
            }
            var ns = baseSym.Duplicate(uniqueName) as FamilySymbol;
            if (ns != null)
            {
                createdNew = true;
                if (!ns.IsActive) ns.Activate();
            }
            return ns;
        }

        public static bool SetMM(Element e, string paramName, double mm)
        {
            if (e == null || double.IsNaN(mm) || double.IsInfinity(mm)) return false;
            var p = e.LookupParameter(paramName);
            if (p != null && !p.IsReadOnly && p.StorageType == StorageType.Double)
            {
                return p.Set(mm / 304.8);
            }
            return false;
        }

        public static Dictionary<string, object> SolidBBoxMM(Element elem)
        {
            var opt = new Options { DetailLevel = ViewDetailLevel.Fine };
            GeometryElement ge = elem.get_Geometry(opt);
            if (ge == null) return null;

            double xmin = 1e9, ymin = 1e9, zmin = 1e9;
            double xmax = -1e9, ymax = -1e9, zmax = -1e9;
            int solids = 0;

            var stack = new Stack<GeometryElement>();
            stack.Push(ge);
            while (stack.Count > 0)
            {
                var cur = stack.Pop();
                if (cur == null) continue;
                foreach (GeometryObject obj in cur)
                {
                    var s = obj as Solid;
                    if (s != null && s.Volume > 1e-7)
                    {
                        solids++;
                        var bb = s.GetBoundingBox();
                        if (bb != null)
                        {
                            Transform tr = bb.Transform;
                            double[] xs = new double[] { bb.Min.X, bb.Max.X };
                            double[] ys = new double[] { bb.Min.Y, bb.Max.Y };
                            double[] zs = new double[] { bb.Min.Z, bb.Max.Z };
                            foreach (double x in xs)
                                foreach (double y in ys)
                                    foreach (double z in zs)
                                    {
                                        XYZ p = tr.OfPoint(new XYZ(x, y, z));
                                        if (p.X < xmin) xmin = p.X;
                                        if (p.Y < ymin) ymin = p.Y;
                                        if (p.Z < zmin) zmin = p.Z;
                                        if (p.X > xmax) xmax = p.X;
                                        if (p.Y > ymax) ymax = p.Y;
                                        if (p.Z > zmax) zmax = p.Z;
                                    }
                        }
                    }
                    else
                    {
                        var gi = obj as GeometryInstance;
                        if (gi != null) stack.Push(gi.GetInstanceGeometry());
                    }
                }
            }
            if (solids == 0) return null;
            return new Dictionary<string, object>
            {
                { "solids", solids },
                { "min", new double[] { ToMM(xmin), ToMM(ymin), ToMM(zmin) } },
                { "max", new double[] { ToMM(xmax), ToMM(ymax), ToMM(zmax) } },
                { "size", new double[] { ToMM(xmax - xmin), ToMM(ymax - ymin), ToMM(zmax - zmin) } }
            };
        }

        public static void RotateToFacing(Document doc, FamilyInstance fi, double tx, double ty)
        {
            if (fi == null || fi.FacingOrientation == null) return;
            var fo = fi.FacingOrientation;
            double curAng = Math.Atan2(fo.Y, fo.X);
            double tgtAng = Math.Atan2(ty, tx);
            double diff = tgtAng - curAng;
            while (diff > Math.PI) diff -= 2 * Math.PI;
            while (diff < -Math.PI) diff += 2 * Math.PI;
            if (Math.Abs(diff) > 0.01)
            {
                var lp = fi.Location as LocationPoint;
                XYZ p = lp != null ? lp.Point : XYZ.Zero;
                ElementTransformUtils.RotateElement(doc, fi.Id, Line.CreateBound(p, p + XYZ.BasisZ), diff);
                doc.Regenerate();
            }
        }

        public static void RotateDeg(Document doc, Element el, double deg)
        {
            if (el == null || Math.Abs(deg) < 0.01) return;
            XYZ p = XYZ.Zero;
            var lp = el.Location as LocationPoint;
            if (lp != null) p = lp.Point;
            else
            {
                var bb = el.get_BoundingBox(null);
                if (bb != null) p = 0.5 * (bb.Min + bb.Max);
            }
            ElementTransformUtils.RotateElement(doc, el.Id, Line.CreateBound(p, p + XYZ.BasisZ), deg * Math.PI / 180.0);
            doc.Regenerate();
        }

        public static void SnapBox(Document doc, Element el, double? minX, double? maxX, double? cx, double? minY, double? maxY, double? cy)
        {
            SnapBox3D(doc, el, minX, maxX, cx, minY, maxY, cy, null, null);
        }

        public static void SnapBox3D(Document doc, Element el, double? minX, double? maxX, double? cx, double? minY, double? maxY, double? cy, double? minZ, double? maxZ)
        {
            doc.Regenerate();
            double bMinX, bMaxX, bMinY, bMaxY, bMinZ, bMaxZ;
            var sbb = SolidBBoxMM(el);
            if (sbb != null && sbb.ContainsKey("min") && sbb.ContainsKey("max"))
            {
                double[] mn = (double[])sbb["min"];
                double[] mx = (double[])sbb["max"];
                bMinX = mn[0]; bMinY = mn[1]; bMinZ = mn[2];
                bMaxX = mx[0]; bMaxY = mx[1]; bMaxZ = mx[2];
            }
            else
            {
                var bb = el.get_BoundingBox(null);
                if (bb == null) return;
                bMinX = bb.Min.X * 304.8; bMinY = bb.Min.Y * 304.8; bMinZ = bb.Min.Z * 304.8;
                bMaxX = bb.Max.X * 304.8; bMaxY = bb.Max.Y * 304.8; bMaxZ = bb.Max.Z * 304.8;
            }

            double dx = 0, dy = 0, dz = 0;
            if (minX.HasValue) dx = minX.Value - bMinX;
            else if (maxX.HasValue) dx = maxX.Value - bMaxX;
            else if (cx.HasValue) dx = cx.Value - 0.5 * (bMinX + bMaxX);

            if (minY.HasValue) dy = minY.Value - bMinY;
            else if (maxY.HasValue) dy = maxY.Value - bMaxY;
            else if (cy.HasValue) dy = cy.Value - 0.5 * (bMinY + bMaxY);

            if (minZ.HasValue) dz = minZ.Value - bMinZ;
            else if (maxZ.HasValue) dz = maxZ.Value - bMaxZ;

            if (Math.Abs(dx) > 0.1 || Math.Abs(dy) > 0.1)
            {
                ElementTransformUtils.MoveElement(doc, el.Id, new XYZ(dx / 304.8, dy / 304.8, 0));
                doc.Regenerate();
            }
            if (Math.Abs(dz) > 0.1)
            {
                bool zDone = false;
                var fi = el as FamilyInstance;
                if (fi != null)
                {
                    Parameter ep = fi.get_Parameter(BuiltInParameter.INSTANCE_ELEVATION_PARAM)
                        ?? fi.get_Parameter(BuiltInParameter.INSTANCE_FREE_HOST_OFFSET_PARAM);
                    if (ep != null && !ep.IsReadOnly && ep.StorageType == StorageType.Double)
                    {
                        try
                        {
                            ep.Set(ep.AsDouble() + dz / 304.8);
                            zDone = true;
                        }
                        catch { }
                    }
                }
                if (!zDone)
                {
                    try { ElementTransformUtils.MoveElement(doc, el.Id, new XYZ(0, 0, dz / 304.8)); } catch { }
                }
                doc.Regenerate();
            }
        }

        public static void FlipWallKeepHosted(Document doc, Wall wall)
        {
            if (wall == null) return;
            var saved = new List<Tuple<FamilyInstance, double, double>>();
            var cats = new BuiltInCategory[] { BuiltInCategory.OST_Doors, BuiltInCategory.OST_Windows };
            foreach (var bic in cats)
            {
                foreach (FamilyInstance fi in new FilteredElementCollector(doc).OfCategory(bic).WhereElementIsNotElementType().Cast<FamilyInstance>())
                {
                    if (fi.Host != null && fi.Host.Id.IntegerValue == wall.Id.IntegerValue && fi.FacingOrientation != null)
                        saved.Add(Tuple.Create(fi, fi.FacingOrientation.X, fi.FacingOrientation.Y));
                }
            }
            wall.Flip();
            doc.Regenerate();
            foreach (var item in saved)
            {
                var cur = item.Item1.FacingOrientation;
                if (cur != null && (cur.X * item.Item2 + cur.Y * item.Item3) < 0.0)
                    item.Item1.flipFacing();
            }
            doc.Regenerate();
        }

        public static Family SafeLoadFamily(Document doc, string rfaPath, string symbolName, bool overwrite)
        {
            if (!File.Exists(rfaPath)) return null;
            string txtCatalog = Path.ChangeExtension(rfaPath, ".txt");
            var opts = new BridgeFamilyLoadOptions(overwrite);

            // If a sibling .txt type catalog exists, avoid loading 30+ types / modal warnings by loading one specific symbol!
            if (File.Exists(txtCatalog))
            {
                string targetSym = symbolName;
                if (string.IsNullOrEmpty(targetSym))
                {
                    try
                    {
                        var lines = File.ReadAllLines(txtCatalog, Encoding.Default);
                        if (lines.Length >= 2)
                        {
                            string firstRow = lines[1].Trim();
                            int comma = firstRow.IndexOf(',');
                            if (comma > 0) targetSym = firstRow.Substring(0, comma).Trim().Trim('"');
                        }
                    }
                    catch { }
                }
                if (!string.IsNullOrEmpty(targetSym))
                {
                    FamilySymbol loadedSym;
                    if (doc.LoadFamilySymbol(rfaPath, targetSym, opts, out loadedSym) && loadedSym != null)
                        return loadedSym.Family;
                }
            }

            Family fam;
            doc.LoadFamily(rfaPath, opts, out fam);
            if (fam == null)
            {
                string fname = Path.GetFileNameWithoutExtension(rfaPath);
                fam = new FilteredElementCollector(doc).OfClass(typeof(Family)).Cast<Family>()
                    .FirstOrDefault(f => f.Name == fname);
            }
            return fam;
        }
    }

    // =========================================================================
    // 3. Bridge Job & Main-Thread Dispatcher
    // =========================================================================
    public class BridgeJob
    {
        public string Route;
        public Dictionary<string, object> Payload;
        public ManualResetEventSlim Done = new ManualResetEventSlim(false);
        public Dictionary<string, object> Result;
        public int StatusCode = 200;
        public LinkedListNode<BridgeJob> QueueNode;
        // Atomic lifecycle state: 0=pending, 1=cancelled (rejected/timed out), 2=executing/done
        private int _state = 0;
        // 2-owner refcount (worker thread + executor thread) for race-free ManualResetEventSlim disposal
        private int _doneRefs = 2;

        public bool Cancel()
        {
            return Interlocked.CompareExchange(ref _state, 1, 0) == 0;
        }

        public bool TryBeginExecute()
        {
            return Interlocked.CompareExchange(ref _state, 2, 0) == 0;
        }

        public void ReleaseDone()
        {
            if (Interlocked.Decrement(ref _doneRefs) == 0)
            {
                try { Done.Dispose(); } catch { }
            }
        }

        public void DisposeIfCancelled()
        {
            // Called ONLY when Cancel() returned true (Execute will never touch Done)
            if (Interlocked.Exchange(ref _doneRefs, 0) > 0)
            {
                try { Done.Dispose(); } catch { }
            }
        }
    }

    public partial class BridgeEventHandler : IExternalEventHandler
    {
        private readonly object _queueLock = new object();
        private readonly LinkedList<BridgeJob> _queue = new LinkedList<BridgeJob>();

        public void EnqueueJob(BridgeJob job)
        {
            lock (_queueLock)
            {
                job.QueueNode = _queue.AddLast(job);
            }
        }

        public void RemoveCancelledJob(BridgeJob job)
        {
            lock (_queueLock)
            {
                if (job.QueueNode != null && job.QueueNode.List == _queue)
                {
                    _queue.Remove(job.QueueNode);
                }
                job.QueueNode = null;
            }
        }

        private bool TryDequeueJob(out BridgeJob job)
        {
            lock (_queueLock)
            {
                if (_queue.First == null)
                {
                    job = null;
                    return false;
                }
                job = _queue.First.Value;
                _queue.RemoveFirst();
                job.QueueNode = null;
                return true;
            }
        }
        private static readonly ConcurrentDictionary<string, Assembly> _execCache = new ConcurrentDictionary<string, Assembly>();
        private static readonly string[] DefaultUsings = new string[]
        {
            "System",
            "System.IO",
            "System.Linq",
            "System.Text",
            "System.Collections",
            "System.Collections.Generic",
            "Autodesk.Revit.DB",
            "Autodesk.Revit.DB.Architecture",
            "Autodesk.Revit.DB.Structure",
            "Autodesk.Revit.UI",
            "Autodesk.Revit.ApplicationServices",
            "Revit2018Bridge"
        };

        public string GetName() { return "Revit2018Bridge v" + BridgeApp.BridgeVersion + " ExternalEventHandler"; }

        private static void EnrichErrorResult(Document doc, string route, Dictionary<string, object> res)
        {
            if (res == null) return;
            object okObj;
            if (res.TryGetValue("ok", out okObj) && okObj is bool && (bool)okObj) return;
            string err = "";
            object errObj;
            if (res.TryGetValue("error", out errObj) && errObj != null) err = errObj.ToString();
            string errLow = err.ToLowerInvariant();

            if (!res.ContainsKey("hint"))
            {
                if (errLow.Contains("no active document"))
                {
                    res["hint"] = "Revit 2018 当前没有打开项目文档（可能停留在起始页）。请先调用 revit_new_document() 新建项目，或调用 revit_open_document(path=...) 打开已有 .rvt 文件。";
                }
                else if (errLow.Contains("unknown route"))
                {
                    res["hint"] = "Revit 2018 已加载的插件 DLL 版本落后于当前 MCP 脚本。请关闭 Revit 2018，重新运行 install.bat 编译更新后再重启 Revit。";
                }
                else if (errLow.Contains("level") && (errLow.Contains("not found") || errLow.Contains("no matching")))
                {
                    res["hint"] = "指定的标高名称在当前模型中不存在。请从 available_levels 中选择精确名称，或先调用 revit_create_levels_grids 创建所需标高。";
                }
                else if (errLow.Contains("view") && errLow.Contains("not found"))
                {
                    res["hint"] = "指定的视图名称在当前模型中不存在。请从 available_views 中选择精确视图名（注意区分 FloorPlan 与 EngineeringPlan）。";
                }
                else if (errLow.Contains("symbol") && errLow.Contains("not found"))
                {
                    res["hint"] = "未找到对应的族类型 ID。请先调用 revit_resolve_arch_family(role=..., load=true) 或 revit_load_family(path=...) 载入族，并使用返回的 symbol_id。";
                }
                else if (errLow.Contains("rebar") || errLow.Contains("no host elements matched"))
                {
                    res["hint"] = "仅结构构件可配筋：框架柱需用 revit_create_columns(structural=true)，楼板需用 revit_create_floor(structural=true)，梁用 revit_create_beams，基础用 revit_create_foundations。";
                }
                else if (errLow.Contains("batch not found"))
                {
                    res["hint"] = "请调用 revit_list_batches() 查看当前文档中已有的批次 ID，或传入 batch_id='latest'。";
                }
                else if (errLow.Contains("not been saved"))
                {
                    res["hint"] = "新建项目尚未保存到磁盘，请先调用 revit_save(path=...) 保存一次后再创建快照。";
                }
            }

            if (doc != null)
            {
                if (errLow.Contains("level") && !res.ContainsKey("available_levels"))
                {
                    try
                    {
                        var sorted = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>()
                            .OrderBy(l => l.Elevation).ToList();
                        // v5.2.0: keep available_levels as pure bare names (never "檐口 (6600mm)") so LLMs copy exact valid level names!
                        res["available_levels"] = sorted.Select(l => l.Name).ToList();
                        var elevMap = new Dictionary<string, double>();
                        foreach (Level l in sorted) elevMap[l.Name] = RevitHelpers.ToMM(l.Elevation);
                        res["available_levels_elevations_mm"] = elevMap;
                    }
                    catch { }
                }
                if (errLow.Contains("view") && !res.ContainsKey("available_views"))
                {
                    try
                    {
                        var views = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>()
                            .Where(v => !v.IsTemplate && v.CanBePrinted)
                            .Take(30).ToList();
                        res["available_views"] = views.Select(v => v.Name).Distinct().ToList();
                        res["available_views_typed"] = views.Select(v => new Dictionary<string, object> { { "name", v.Name }, { "type", v.ViewType.ToString() } }).ToList();
                    }
                    catch { }
                }
            }
        }

        public void Execute(UIApplication uiapp)
        {
            BridgeJob job;
            while (TryDequeueJob(out job))
            {
                if (!job.TryBeginExecute()) continue;
                var sw = Stopwatch.StartNew();
                Document doc = (uiapp != null && uiapp.ActiveUIDocument != null) ? uiapp.ActiveUIDocument.Document : null;
                bool docCommittedDuringJob = false;
                var globalDlgWarnings = new List<string>();
                bool isExecRoute = string.Equals(job.Route, "/exec", StringComparison.OrdinalIgnoreCase);
                ResetJobLedgerErrors();

                // Document-scoped & operation-scoped commit tracker (ignores Undo/Redo and background family/inspect docs!)
                EventHandler<DocumentChangedEventArgs> commitTracker = (s, e) =>
                {
                    try
                    {
                        if (e == null || e.Operation != UndoOperation.TransactionCommitted) return;
                        Document changedDoc = e.GetDocument();
                        if (changedDoc == null) return;
                        Document curActive = (uiapp != null && uiapp.ActiveUIDocument != null) ? uiapp.ActiveUIDocument.Document : doc;
                        if (doc != null && !changedDoc.Equals(doc) && (curActive == null || !changedDoc.Equals(curActive))) return;
                        if (changedDoc.IsFamilyDocument && (doc == null || !doc.IsFamilyDocument) && (curActive == null || !curActive.IsFamilyDocument)) return;
                        docCommittedDuringJob = true;
                    }
                    catch { }
                };
                EventHandler<DialogBoxShowingEventArgs> globalShield = (s, e) =>
                {
                    string note;
                    RevitHelpers.TryDismissModalDialogSafely(e, out note);
                    globalDlgWarnings.Add(note);
                };

                bool commitSub = false;
                bool dlgSub = false;
                try
                {
                    if (uiapp != null && uiapp.Application != null)
                    {
                        uiapp.Application.DocumentChanged += commitTracker;
                        commitSub = true;
                    }
                    // Apply non-destructive modal dialog shield across ALL routes (exec installs its own per-call shield)
                    if (uiapp != null && !isExecRoute)
                    {
                        uiapp.DialogBoxShowing += globalShield;
                        dlgSub = true;
                    }

                    job.Result = Dispatch(uiapp, job.Route, job.Payload ?? new Dictionary<string, object>());
                    if (job.Result == null) job.Result = new Dictionary<string, object>();
                    // Backfill ground-truth "committed" on EVERY response (including early returns & read-only routes)
                    if (!job.Result.ContainsKey("committed"))
                        job.Result["committed"] = docCommittedDuringJob;

                    // Propagate any batch ledger load/save/corruption errors so persistence failures NEVER silently return ok:true!
                    var ledgerErrs = TakeJobLedgerErrors();
                    if (ledgerErrs.Count > 0)
                    {
                        job.Result["ok"] = false;
                        job.Result["ledger_errors"] = ledgerErrs;
                        object existingFe;
                        if (job.Result.TryGetValue("failure_errors", out existingFe) && existingFe is List<string>)
                            ((List<string>)existingFe).AddRange(ledgerErrs);
                        else
                            job.Result["failure_errors"] = new List<string>(ledgerErrs);
                    }

                    if (globalDlgWarnings.Count > 0)
                    {
                        object existingW;
                        if (job.Result.TryGetValue("warnings", out existingW) && existingW is List<string>)
                            ((List<string>)existingW).AddRange(globalDlgWarnings);
                        else
                            job.Result["dialog_warnings"] = globalDlgWarnings;
                    }
                    EnrichErrorResult(doc, job.Route, job.Result);
                    job.Result["duration_ms"] = Math.Round(sw.Elapsed.TotalMilliseconds, 1);
                }
                catch (ArgumentException aex)
                {
                    job.StatusCode = 400;
                    job.Result = new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "committed", docCommittedDuringJob },
                        { "error", aex.Message },
                        { "duration_ms", Math.Round(sw.Elapsed.TotalMilliseconds, 1) }
                    };
                    if (globalDlgWarnings.Count > 0) job.Result["warnings"] = globalDlgWarnings;
                    EnrichErrorResult(doc, job.Route, job.Result);
                }
                catch (Exception ex)
                {
                    job.StatusCode = 500;
                    job.Result = new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "committed", docCommittedDuringJob },
                        { "error", ex.Message },
                        { "traceback", ex.ToString() },
                        { "duration_ms", Math.Round(sw.Elapsed.TotalMilliseconds, 1) }
                    };
                    if (globalDlgWarnings.Count > 0) job.Result["warnings"] = globalDlgWarnings;
                    EnrichErrorResult(doc, job.Route, job.Result);
                }
                finally
                {
                    if (dlgSub) { try { uiapp.DialogBoxShowing -= globalShield; } catch { } }
                    if (commitSub) { try { uiapp.Application.DocumentChanged -= commitTracker; } catch { } }
                    try { job.Done.Set(); } catch { }
                    job.ReleaseDone();
                }
            }
        }

        private Dictionary<string, object> Dispatch(UIApplication uiapp, string route, Dictionary<string, object> payload)
        {
            UIDocument uidoc = uiapp.ActiveUIDocument;
            Document doc = uidoc != null ? uidoc.Document : null;

            switch (route)
            {
                case "/health": return HandleHealth(uiapp, uidoc, doc);
                case "/summary": return HandleSummary(uidoc, doc);
                case "/new_doc": return HandleNewDoc(uiapp, payload);
                case "/open_doc": return HandleOpenDoc(uiapp, payload);
                case "/query_elements": return HandleQueryElements(doc, payload);
                case "/inspect_rfa": return HandleInspectRfa(uiapp, payload);
                case "/load_family": return HandleLoadFamily(doc, payload);
                case "/place_furniture": return HandlePlaceFurniture(doc, payload);
                case "/cut_floor_opening": return HandleCutFloorOpening(doc, payload);
                case "/export_view": return HandleExportView(uidoc, doc, payload);
                case "/switch_view": return HandleSwitchView(uidoc, doc, payload);
                case "/exec": return HandleExec(uiapp, uidoc, doc, payload);
                case "/save": return HandleSave(doc, payload);
                // v3.0 Native Batch Rollback & Checkpoint
                case "/list_batches": return HandleListBatches(doc);
                case "/rollback_batch": return HandleRollbackBatch(doc, payload);
                case "/checkpoint": return HandleCheckpoint(doc, payload);
                // v3.0 Native JSON Building Blocks (zero C# needed for LLMs)
                case "/create_levels_grids": return HandleCreateLevelsGrids(uidoc, doc, payload);
                case "/create_walls": return HandleCreateWalls(doc, payload);
                case "/create_floor": return HandleCreateFloor(doc, payload);
                case "/create_roof": return HandleCreateRoof(doc, payload);
                case "/place_openings": return HandlePlaceOpenings(doc, payload);
                case "/create_stair": return HandleCreateStair(doc, payload);
                // v3.1 Anti-Fool Site/Entrance Building Blocks
                case "/create_steps": return HandleCreateSteps(doc, payload);
                case "/place_trees": return HandlePlaceTrees(uiapp, doc, payload);
                // v3.2 Exact 3D Solid Alignment for Loadable Families
                case "/align_element": return HandleAlignElement(doc, payload);
                // v4.0 Full-Lifecycle Pro Tools (CAD Auto-Conversion, Columns, Railings, Sections, Rooms, Schedules, Sheets)
                case "/read_linked_cad": return HandleReadLinkedCad(doc, payload);
                case "/create_columns": return HandleCreateColumns(doc, payload);
                case "/create_railing": return HandleCreateRailing(doc, payload);
                case "/create_section": return HandleCreateSection(doc, payload);
                case "/create_rooms": return HandleCreateRooms(doc, payload);
                case "/create_schedule": return HandleCreateSchedule(doc, payload);
                case "/create_sheet": return HandleCreateSheet(doc, payload);
                // v4.5 Civil Structural Frame, 3D Clash Radar, Anti-Amnesia Spatial Summary & BOM CSV
                case "/create_beams": return HandleCreateBeams(doc, payload);
                case "/create_foundations": return HandleCreateFoundations(doc, payload);
                case "/copy_level_elements": return HandleCopyLevelElements(doc, payload);
                case "/clash_check": return HandleClashCheck(doc, payload);
                case "/spatial_summary": return HandleSpatialSummary(doc, payload);
                case "/export_bom_csv": return HandleExportBomCsv(doc, payload);
                // v5.0 16G101/22G101 Pingfa 3D Rebar Engine
                case "/create_rebar": return HandleCreateRebar(doc, payload);
                // v5.2 Granular CRUD & Native Parametric Custom Window RFA Builder
                case "/delete_elements": return HandleDeleteElements(doc, payload);
                case "/set_parameters": return HandleSetParameters(doc, payload);
                case "/create_custom_window_rfa": return HandleCreateCustomWindowRfa(uiapp, doc, payload);
                // v3.0 Promoted Native C# Routes (eliminating dynamic /exec compilation leaks)
                case "/audit_model": return HandleAuditModel(doc, payload);
                case "/fix_elevations": return HandleFixElevations(doc, payload);
                case "/create_sloped_ramp": return HandleCreateSlopedRamp(doc, payload);
                case "/load_arch_family": return HandleLoadArchFamily(doc, payload);
                case "/create_asymmetric_wall_type": return HandleCreateAsymmetricWallType(doc, payload);
                case "/auto_annotate_plan": return HandleAutoAnnotatePlan(doc, payload);
                case "/create_topography_and_pad": return HandleCreateTopographyAndPad(doc, payload);
                case "/inspect_rvt_readonly": return HandleInspectRvtReadonly(uiapp, payload);
                default:
                    return new Dictionary<string, object> { { "ok", false }, { "error", "Unknown route: " + route } };
            }
        }

        private Dictionary<string, object> HandleHealth(UIApplication uiapp, UIDocument uidoc, Document doc)
        {
            var res = new Dictionary<string, object>
            {
                { "ok", true },
                { "bridge", "Revit2018Bridge" },
                { "version", BridgeApp.BridgeVersion },
                { "auth_enabled", true },
                { "exec_cache_entries", _execCache.Count },
                { "revit_version", uiapp.Application.VersionName },
                { "revit_build", uiapp.Application.VersionBuild },
                { "has_document", doc != null }
            };
            if (doc != null)
            {
                res["doc_title"] = doc.Title;
                res["doc_path"] = doc.PathName;
                res["is_workshared"] = doc.IsWorkshared;
                res["is_family"] = doc.IsFamilyDocument;
                if (uidoc != null && uidoc.ActiveView != null)
                {
                    res["active_view"] = uidoc.ActiveView.Name;
                    res["active_view_id"] = uidoc.ActiveView.Id.IntegerValue;
                    res["active_view_type"] = uidoc.ActiveView.ViewType.ToString();
                }
            }
            return res;
        }

        private Dictionary<string, object> HandleNewDoc(UIApplication uiapp, Dictionary<string, object> payload)
        {
            string outPath = GetString(payload, "path", null);
            string tplPath = GetString(payload, "template_path", null);
            bool overwrite = GetBool(payload, "overwrite", true);

            if (string.IsNullOrEmpty(tplPath) || !File.Exists(tplPath))
            {
                string[] candidates = new string[]
                {
                    @"C:\ProgramData\Autodesk\RVT 2018\Templates\China\DefaultCHSCHS.rte",
                    @"C:\ProgramData\Autodesk\RVT 2018\Templates\China\Construction-DefaultCHSCHS.rte",
                    @"C:\ProgramData\Autodesk\RVT 2018\Templates\Generic\Default_M_CHS.rte",
                    @"C:\ProgramData\Autodesk\RVT 2018\Templates\Generic\Default_M_ENU.rte"
                };
                tplPath = candidates.FirstOrDefault(p => File.Exists(p));
                if (string.IsNullOrEmpty(tplPath))
                {
                    string tplRoot = @"C:\ProgramData\Autodesk\RVT 2018\Templates";
                    if (Directory.Exists(tplRoot))
                    {
                        var found = Directory.GetFiles(tplRoot, "*.rte", SearchOption.AllDirectories);
                        tplPath = found.FirstOrDefault();
                    }
                }
            }
            if (string.IsNullOrEmpty(tplPath) || !File.Exists(tplPath))
                return new Dictionary<string, object> { { "ok", false }, { "error", "No Revit 2018 .rte template found. Pass template_path explicitly." } };

            if (string.IsNullOrEmpty(outPath))
            {
                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
                outPath = Path.Combine(string.IsNullOrEmpty(desktop) ? Path.GetTempPath() : desktop,
                    "RevitProject_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".rvt");
            }
            string outDir = Path.GetDirectoryName(outPath);
            if (!string.IsNullOrEmpty(outDir)) Directory.CreateDirectory(outDir);

            Document created = uiapp.Application.NewProjectDocument(tplPath);
            try
            {
                SaveAsOptions sao = new SaveAsOptions { OverwriteExistingFile = overwrite };
                created.SaveAs(outPath, sao);
            }
            finally
            {
                created.Close(false);
            }

            UIDocument uid = uiapp.OpenAndActivateDocument(outPath);
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "doc_title", uid.Document.Title },
                { "doc_path", uid.Document.PathName },
                { "template_used", tplPath },
                { "active_view", uid.ActiveView != null ? uid.ActiveView.Name : null }
            };
        }

        private Dictionary<string, object> HandleOpenDoc(UIApplication uiapp, Dictionary<string, object> payload)
        {
            string path = GetString(payload, "path", null);
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return new Dictionary<string, object> { { "ok", false }, { "error", "File not found: " + (path ?? "") } };

            UIDocument uid = uiapp.OpenAndActivateDocument(path);
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "doc_title", uid.Document.Title },
                { "doc_path", uid.Document.PathName },
                { "active_view", uid.ActiveView != null ? uid.ActiveView.Name : null }
            };
        }

        private Dictionary<string, object> HandleSummary(UIDocument uidoc, Document doc)
        {
            if (doc == null)
                return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };

            var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>()
                .OrderBy(l => l.Elevation)
                .Select(l => new Dictionary<string, object>
                {
                    { "id", l.Id.IntegerValue },
                    { "name", l.Name },
                    { "elevation_mm", RevitHelpers.ToMM(l.Elevation) }
                }).ToList();

            var grids = new FilteredElementCollector(doc).OfClass(typeof(Grid)).Cast<Grid>()
                .Select(g =>
                {
                    var c = g.Curve;
                    var p0 = c.GetEndPoint(0);
                    var p1 = c.GetEndPoint(1);
                    return new Dictionary<string, object>
                    {
                        { "id", g.Id.IntegerValue },
                        { "name", g.Name },
                        { "p0_mm", new double[] { RevitHelpers.ToMM(p0.X), RevitHelpers.ToMM(p0.Y) } },
                        { "p1_mm", new double[] { RevitHelpers.ToMM(p1.X), RevitHelpers.ToMM(p1.Y) } }
                    };
                }).ToList();

            var views = new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>()
                .Where(v => !v.IsTemplate && v.CanBePrinted)
                .Select(v => new Dictionary<string, object>
                {
                    { "id", v.Id.IntegerValue },
                    { "name", v.Name },
                    { "type", v.ViewType.ToString() }
                }).ToList();

            var counts = new Dictionary<string, int>
            {
                { "walls", CountCat(doc, BuiltInCategory.OST_Walls) },
                { "floors", CountCat(doc, BuiltInCategory.OST_Floors) },
                { "doors", CountCat(doc, BuiltInCategory.OST_Doors) },
                { "windows", CountCat(doc, BuiltInCategory.OST_Windows) },
                { "stairs", CountCat(doc, BuiltInCategory.OST_Stairs) },
                { "railings", CountCat(doc, BuiltInCategory.OST_StairsRailing) },
                { "roofs", CountCat(doc, BuiltInCategory.OST_Roofs) },
                { "columns", CountCat(doc, BuiltInCategory.OST_Columns) + CountCat(doc, BuiltInCategory.OST_StructuralColumns) },
                { "structural_columns", CountCat(doc, BuiltInCategory.OST_StructuralColumns) },
                { "beams", CountCat(doc, BuiltInCategory.OST_StructuralFraming) },
                { "foundations", CountCat(doc, BuiltInCategory.OST_StructuralFoundation) },
                { "rebar", CountCat(doc, BuiltInCategory.OST_Rebar) },
                { "rooms", CountCat(doc, BuiltInCategory.OST_Rooms) },
                { "generic_models", CountCat(doc, BuiltInCategory.OST_GenericModel) },
                { "floor_openings", CountCat(doc, BuiltInCategory.OST_FloorOpening) },
                { "furniture", CountCat(doc, BuiltInCategory.OST_Furniture) },
                { "plumbing_fixtures", CountCat(doc, BuiltInCategory.OST_PlumbingFixtures) },
                { "lighting_fixtures", CountCat(doc, BuiltInCategory.OST_LightingFixtures) }
            };

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "doc_title", doc.Title },
                { "doc_path", doc.PathName },
                { "active_view", uidoc != null && uidoc.ActiveView != null ? uidoc.ActiveView.Name : null },
                { "active_view_type", uidoc != null && uidoc.ActiveView != null ? uidoc.ActiveView.ViewType.ToString() : null },
                { "levels", levels },
                { "grids", grids },
                { "views", views },
                { "counts", counts }
            };
        }

        private Dictionary<string, object> HandleQueryElements(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null)
                return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };

            string levelName = GetString(payload, "level", null);
            Level targetLevel = !string.IsNullOrEmpty(levelName) ? RevitHelpers.GetLevel(doc, levelName) : null;
            int targetLevelId = targetLevel != null ? targetLevel.Id.IntegerValue : -1;

            var catMap = new Dictionary<string, BuiltInCategory>(StringComparer.OrdinalIgnoreCase)
            {
                { "Walls", BuiltInCategory.OST_Walls },
                { "Floors", BuiltInCategory.OST_Floors },
                { "Doors", BuiltInCategory.OST_Doors },
                { "Windows", BuiltInCategory.OST_Windows },
                { "Stairs", BuiltInCategory.OST_Stairs },
                { "Railings", BuiltInCategory.OST_StairsRailing },
                { "Roofs", BuiltInCategory.OST_Roofs },
                { "Columns", BuiltInCategory.OST_Columns },
                { "StructuralColumns", BuiltInCategory.OST_StructuralColumns },
                { "Beams", BuiltInCategory.OST_StructuralFraming },
                { "StructuralFraming", BuiltInCategory.OST_StructuralFraming },
                { "Foundations", BuiltInCategory.OST_StructuralFoundation },
                { "StructuralFoundations", BuiltInCategory.OST_StructuralFoundation },
                { "Rebar", BuiltInCategory.OST_Rebar },
                { "Rooms", BuiltInCategory.OST_Rooms },
                { "GenericModels", BuiltInCategory.OST_GenericModel },
                { "FloorOpenings", BuiltInCategory.OST_FloorOpening },
                { "Furniture", BuiltInCategory.OST_Furniture },
                { "PlumbingFixtures", BuiltInCategory.OST_PlumbingFixtures },
                { "LightingFixtures", BuiltInCategory.OST_LightingFixtures }
            };

            var reqCats = new List<string>();
            if (payload.ContainsKey("categories") && payload["categories"] is System.Collections.IEnumerable)
            {
                foreach (var c in (System.Collections.IEnumerable)payload["categories"])
                    if (c != null) reqCats.Add(c.ToString());
            }
            if (reqCats.Count == 0)
                reqCats.AddRange(new[] { "Walls", "Floors", "Doors", "Windows", "Railings", "Furniture", "PlumbingFixtures" });

            var sortedLevels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>()
                .OrderBy(l => l.Elevation).ToList();

            var data = new Dictionary<string, object>();
            foreach (var cname in reqCats)
            {
                BuiltInCategory bic;
                if (!catMap.TryGetValue(cname, out bic)) continue;
                var list = new List<object>();
                foreach (Element e in new FilteredElementCollector(doc).OfCategory(bic).WhereElementIsNotElementType())
                {
                    // Level filter (uses ResolveElementLevel so deep beams h>400mm & stairs match Reference/Base level accurately!)
                    if (targetLevelId > 0)
                    {
                        Level elv = ResolveElementLevel(doc, e, sortedLevels);
                        if (elv == null || elv.Id.IntegerValue != targetLevelId)
                            continue;
                    }

                    var item = new Dictionary<string, object>
                    {
                        { "id", e.Id.IntegerValue },
                        { "name", e.Name }
                    };
                    var bb = e.get_BoundingBox(null);
                    if (bb != null)
                    {
                        item["min_mm"] = new double[] { RevitHelpers.ToMM(bb.Min.X), RevitHelpers.ToMM(bb.Min.Y), RevitHelpers.ToMM(bb.Min.Z) };
                        item["max_mm"] = new double[] { RevitHelpers.ToMM(bb.Max.X), RevitHelpers.ToMM(bb.Max.Y), RevitHelpers.ToMM(bb.Max.Z) };
                    }
                    var w = e as Wall;
                    if (w != null)
                    {
                        item["type"] = w.WallType.Name;
                        item["width_mm"] = RevitHelpers.ToMM(w.Width);
                        item["orientation"] = new double[] { Math.Round(w.Orientation.X, 2), Math.Round(w.Orientation.Y, 2) };
                        var lc = w.Location as LocationCurve;
                        if (lc != null)
                        {
                            var p0 = lc.Curve.GetEndPoint(0);
                            var p1 = lc.Curve.GetEndPoint(1);
                            item["p0_mm"] = new double[] { RevitHelpers.ToMM(p0.X), RevitHelpers.ToMM(p0.Y) };
                            item["p1_mm"] = new double[] { RevitHelpers.ToMM(p1.X), RevitHelpers.ToMM(p1.Y) };
                        }
                        var tp = w.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE);
                        item["top_level_id"] = tp != null ? tp.AsElementId().IntegerValue : -1;
                    }
                    var f = e as Floor;
                    if (f != null)
                    {
                        item["type"] = f.FloorType.Name;
                        var po = f.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM);
                        if (po != null) item["offset_mm"] = RevitHelpers.ToMM(po.AsDouble());
                        var pa = f.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED);
                        if (pa != null) item["area_m2"] = Math.Round(pa.AsDouble() * 0.092903, 3);
                    }
                    var fi = e as FamilyInstance;
                    if (fi != null)
                    {
                        item["family"] = fi.Symbol.FamilyName;
                        item["type"] = fi.Symbol.Name;
                        var tm = fi.Symbol.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK);
                        if (tm != null && !string.IsNullOrEmpty(tm.AsString())) item["type_mark"] = tm.AsString();
                        if (fi.Host != null) item["host_id"] = fi.Host.Id.IntegerValue;
                        if (fi.FacingOrientation != null)
                            item["facing"] = new double[] { Math.Round(fi.FacingOrientation.X, 2), Math.Round(fi.FacingOrientation.Y, 2) };
                        var lp = fi.Location as LocationPoint;
                        if (lp != null)
                            item["pt_mm"] = new double[] { RevitHelpers.ToMM(lp.Point.X), RevitHelpers.ToMM(lp.Point.Y), RevitHelpers.ToMM(lp.Point.Z) };
                        var flc = fi.Location as LocationCurve;
                        if (flc != null && flc.Curve != null)
                        {
                            var fp0 = flc.Curve.GetEndPoint(0);
                            var fp1 = flc.Curve.GetEndPoint(1);
                            item["p0_mm"] = new double[] { RevitHelpers.ToMM(fp0.X), RevitHelpers.ToMM(fp0.Y), RevitHelpers.ToMM(fp0.Z) };
                            item["p1_mm"] = new double[] { RevitHelpers.ToMM(fp1.X), RevitHelpers.ToMM(fp1.Y), RevitHelpers.ToMM(fp1.Z) };
                            item["length_mm"] = RevitHelpers.ToMM(flc.Curve.Length);
                        }
                        var ps = fi.get_Parameter(BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM);
                        if (ps != null) item["sill_mm"] = RevitHelpers.ToMM(ps.AsDouble());
                    }
                    list.Add(item);
                }
                data[cname] = list;
            }

            return new Dictionary<string, object> { { "ok", true }, { "level", levelName }, { "elements", data } };
        }

        private Dictionary<string, object> HandleInspectRfa(UIApplication uiapp, Dictionary<string, object> payload)
        {
            string path = GetString(payload, "path", null);
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return new Dictionary<string, object> { { "ok", false }, { "error", "RFA not found: " + (path ?? "") } };

            string txtCatalog = Path.ChangeExtension(path, ".txt");
            var forms = new List<object>();
            var fparams = new Dictionary<string, object>();
            string catName = "";
            string placement = "";
            double allMinX = 1e9, allMinY = 1e9, allMinZ = 1e9;
            double allMaxX = -1e9, allMaxY = -1e9, allMaxZ = -1e9;

            RevitHelpers.ReadonlyDocHandle roHandle;
            string openErr;
            if (!RevitHelpers.TryOpenReadonlyDocument(uiapp, path, false, out roHandle, out openErr))
                return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", openErr } };

            bool alreadyOpen = !roHandle.OpenedByUs;
            bool readonlyIsolated = roHandle.ReadonlyIsolated;
            using (roHandle)
            {
                Document fdoc = roHandle.Doc;
                if (!fdoc.IsFamilyDocument)
                    return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "Document is not a Revit Family (.rfa): " + path } };

                Family ofam = fdoc.OwnerFamily;
                catName = ofam != null && ofam.FamilyCategory != null ? ofam.FamilyCategory.Name : "";
                placement = ofam != null ? ofam.FamilyPlacementType.ToString() : "";

                foreach (Element e in new FilteredElementCollector(fdoc).WhereElementIsNotElementType())
                {
                    string cls = e.GetType().Name;
                    if (cls == "Extrusion" || cls == "Sweep" || cls == "Blend" || cls == "SweptBlend" || cls == "Revolution" || cls == "FreeFormElement")
                    {
                        var bb = e.get_BoundingBox(null);
                        if (bb != null)
                        {
                            allMinX = Math.Min(allMinX, RevitHelpers.ToMM(bb.Min.X)); allMaxX = Math.Max(allMaxX, RevitHelpers.ToMM(bb.Max.X));
                            allMinY = Math.Min(allMinY, RevitHelpers.ToMM(bb.Min.Y)); allMaxY = Math.Max(allMaxY, RevitHelpers.ToMM(bb.Max.Y));
                            allMinZ = Math.Min(allMinZ, RevitHelpers.ToMM(bb.Min.Z)); allMaxZ = Math.Max(allMaxZ, RevitHelpers.ToMM(bb.Max.Z));
                        }
                        string matName = null;
                        var pm = e.get_Parameter(BuiltInParameter.MATERIAL_ID_PARAM);
                        if (pm != null && pm.AsElementId().IntegerValue > 0)
                        {
                            var m = fdoc.GetElement(pm.AsElementId());
                            if (m != null) matName = m.Name;
                        }
                        forms.Add(new Dictionary<string, object>
                        {
                            { "id", e.Id.IntegerValue },
                            { "class", cls },
                            { "material", matName },
                            { "min_mm", bb != null ? new double[] { RevitHelpers.ToMM(bb.Min.X), RevitHelpers.ToMM(bb.Min.Y), RevitHelpers.ToMM(bb.Min.Z) } : null },
                            { "max_mm", bb != null ? new double[] { RevitHelpers.ToMM(bb.Max.X), RevitHelpers.ToMM(bb.Max.Y), RevitHelpers.ToMM(bb.Max.Z) } : null }
                        });
                    }
                }

                FamilyManager fm = fdoc.FamilyManager;
                foreach (FamilyParameter fp in fm.Parameters)
                {
                    if (fp.StorageType == StorageType.Double || fp.StorageType == StorageType.Integer)
                    {
                        object val = null;
                        if (fm.CurrentType != null)
                        {
                            try
                            {
                                if (fp.StorageType == StorageType.Double) val = RevitHelpers.ToMM(fm.CurrentType.AsDouble(fp).GetValueOrDefault());
                                else val = fm.CurrentType.AsInteger(fp);
                            }
                            catch { }
                        }
                        fparams[fp.Definition.Name] = new Dictionary<string, object>
                        {
                            { "instance", fp.IsInstance },
                            { "storage", fp.StorageType.ToString() },
                            { "val", val }
                        };
                    }
                }
            }

            Dictionary<string, object> overallSolid = null;
            string alignmentHint = "";
            if (allMinX < allMaxX)
            {
                overallSolid = new Dictionary<string, object>
                {
                    { "min_mm", new double[] { Math.Round(allMinX, 1), Math.Round(allMinY, 1), Math.Round(allMinZ, 1) } },
                    { "max_mm", new double[] { Math.Round(allMaxX, 1), Math.Round(allMaxY, 1), Math.Round(allMaxZ, 1) } },
                    { "size_mm", new double[] { Math.Round(allMaxX - allMinX, 1), Math.Round(allMaxY - allMinY, 1), Math.Round(allMaxZ - allMinZ, 1) } }
                };
                double midX = 0.5 * (allMinX + allMaxX), midY = 0.5 * (allMinY + allMaxY);
                if (Math.Abs(midY) > 40.0)
                    alignmentHint += string.Format("Protrudes toward {0}Y (local Y=[{1:F0}..{2:F0}]mm). ", midY > 0 ? "+" : "-", allMinY, allMaxY);
                if (Math.Abs(midX) > 40.0 || Math.Abs(allMinZ) > 20.0)
                    alignmentHint += string.Format("Origin (0,0,0) is offset from center/base (local X=[{0:F0}..{1:F0}], Z=[{2:F0}..{3:F0}]mm) — use revit_place_furniture/revit_align_element with snap={{max_y_mm/min_y_mm/cx_mm/min_z_mm}} for 0mm wall & ground alignment!", allMinX, allMaxX, allMinZ, allMaxZ);
            }

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "committed", false },
                { "path", path },
                { "already_open", alreadyOpen },
                { "readonly_isolated", readonlyIsolated },
                { "has_txt_catalog", File.Exists(txtCatalog) },
                { "category", catName },
                { "placement_type", placement },
                { "forms_count", forms.Count },
                { "overall_solid_bbox_mm", overallSolid },
                { "alignment_hint", alignmentHint.Trim() },
                { "forms", forms },
                { "params", fparams }
            };
        }

        private Dictionary<string, object> HandleLoadFamily(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null)
                return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };

            string path = GetString(payload, "path", null);
            string symName = GetString(payload, "symbol_name", null);
            bool overwrite = GetBool(payload, "overwrite", false);
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return new Dictionary<string, object> { { "ok", false }, { "error", "RFA file not found: " + (path ?? "") } };

            BridgeFailurePreprocessor pre;
            Family fam = null;
            TransactionStatus txStatus = TransactionStatus.Uninitialized;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Bridge LoadFamily", out pre))
            {
                fam = RevitHelpers.SafeLoadFamily(doc, path, symName, overwrite);
                if (tx.GetStatus() == TransactionStatus.Started)
                    txStatus = tx.Commit();
            }

            bool committed = (txStatus == TransactionStatus.Committed);
            if (!committed || fam == null || pre.Errors.Count > 0)
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "committed", committed },
                    { "tx_status", txStatus.ToString() },
                    { "error", fam == null ? "Failed to load family." : ("LoadFamily transaction failed: " + txStatus) },
                    { "warnings", pre.Warnings },
                    { "failure_errors", pre.Errors }
                };

            var syms = new List<object>();
            foreach (ElementId sid in fam.GetFamilySymbolIds())
            {
                var s = doc.GetElement(sid) as FamilySymbol;
                if (s == null) continue;
                var dp = new Dictionary<string, object>();
                foreach (Parameter p in s.Parameters)
                {
                    if (!p.IsReadOnly && (p.StorageType == StorageType.Double || p.StorageType == StorageType.Integer))
                        dp[p.Definition.Name] = p.StorageType == StorageType.Double ? (object)RevitHelpers.ToMM(p.AsDouble()) : p.AsInteger();
                }
                syms.Add(new Dictionary<string, object> { { "id", s.Id.IntegerValue }, { "name", s.Name }, { "writable_params", dp } });
            }

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "committed", true },
                { "succeeded_ids", fam.GetFamilySymbolIds().Select(x => x.IntegerValue).ToList() },
                { "tx_status", txStatus.ToString() },
                { "family", fam.Name },
                { "placement_type", fam.FamilyPlacementType.ToString() },
                { "category", fam.FamilyCategory != null ? fam.FamilyCategory.Name : "" },
                { "symbols", syms },
                { "warnings", pre.Warnings }
            };
        }

        private Dictionary<string, object> HandlePlaceFurniture(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null)
                return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };

            int symId = GetInt(payload, "symbol_id", -1);
            string levelName = GetString(payload, "level", "F2");
            string newTypeName = GetString(payload, "new_type_name", null);
            int hostWallId = GetInt(payload, "host_wall_id", -1);
            double elevMm = GetDouble(payload, "elevation_mm", 0.0);
            double rotateDeg = GetDouble(payload, "rotate_deg", 0.0);

            Level lvl = RevitHelpers.GetLevel(doc, levelName);
            if (lvl == null)
                return new Dictionary<string, object> { { "ok", false }, { "error", "Level not found: " + levelName } };

            var parsedParamsMm = new Dictionary<string, double>();
            Dictionary<string, object> rawParamsMm = GetOptionalDict(payload, "params_mm");
            if (rawParamsMm != null)
            {
                foreach (var kv in rawParamsMm)
                {
                    double v;
                    if (!RevitHelpers.TryParseFiniteDouble(kv.Value, out v))
                        return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "Invalid finite number for params_mm." + kv.Key } };
                    parsedParamsMm[kv.Key] = v;
                }
            }
            Dictionary<string, object> snapDict = GetOptionalDict(payload, "snap");
            double[] facingArr = GetDoubleArray(payload, "facing");

            BridgeFailurePreprocessor pre;
            FamilyInstance fi = null;
            TransactionStatus txStatus = TransactionStatus.Uninitialized;
            var failedParams = new List<string>();
            string batchId = MakeBatchId(doc, payload, "fam");
            using (var tx = RevitHelpers.StartSafeTx(doc, "Bridge PlaceFurniture", out pre))
            {
                FamilySymbol sym;
                bool reusedInUse = false;
                if (parsedParamsMm.Count > 0)
                {
                    bool createdNewSym;
                    Func<FamilySymbol, bool> matchesParams = (cand) =>
                    {
                        foreach (var kv in parsedParamsMm)
                        {
                            Parameter cp = cand.LookupParameter(kv.Key);
                            if (cp == null || cp.StorageType != StorageType.Double) return false;
                            if (Math.Abs(RevitHelpers.ToMM(cp.AsDouble()) - kv.Value) > 0.01) return false;
                        }
                        return true;
                    };
                    sym = RevitHelpers.DupOrGetForEdit(doc, symId, newTypeName, matchesParams, out createdNewSym, out reusedInUse);
                }
                else
                {
                    sym = RevitHelpers.GetOrDupReadOnly(doc, symId, newTypeName);
                }
                if (sym == null)
                {
                    tx.RollBack();
                    return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "Failed to resolve or duplicate FamilySymbol for symbol_id: " + symId } };
                }

                // Never rewrite parameters on an already-in-use reused exact-match symbol (prevents tiny drift on other instances!)
                if (!reusedInUse)
                {
                    foreach (var kv in parsedParamsMm)
                    {
                        if (!RevitHelpers.SetMM(sym, kv.Key, kv.Value))
                            failedParams.Add(kv.Key);
                    }
                }
                if (failedParams.Count > 0)
                {
                    tx.RollBack();
                    return new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "committed", false },
                        { "error", "Failed to set params_mm on FamilySymbol '" + sym.Name + "': " + string.Join(", ", failedParams) },
                        { "failed_params", failedParams }
                    };
                }
                doc.Regenerate();

                double initX = GetDouble(payload, "x_mm", 0.0);
                double initY = GetDouble(payload, "y_mm", 0.0);
                if (hostWallId > 0)
                {
                    var wall = doc.GetElement(new ElementId(hostWallId)) as Wall;
                    if (wall == null)
                    {
                        tx.RollBack();
                        return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "host_wall_id not found: " + hostWallId } };
                    }
                    fi = doc.Create.NewFamilyInstance(RevitHelpers.PT(initX, initY, lvl.Elevation * 304.8), sym, wall, lvl, StructuralType.NonStructural);
                }
                else
                {
                    fi = doc.Create.NewFamilyInstance(RevitHelpers.PT(initX, initY, 0.0), sym, lvl, StructuralType.NonStructural);
                }
                doc.Regenerate();

                if (Math.Abs(elevMm) > 0.01)
                {
                    var pe = fi.get_Parameter(BuiltInParameter.INSTANCE_ELEVATION_PARAM);
                    if (pe != null && !pe.IsReadOnly) pe.Set(RevitHelpers.MM(elevMm));
                }

                if (facingArr.Length >= 2 && hostWallId <= 0)
                    RevitHelpers.RotateToFacing(doc, fi, facingArr[0], facingArr[1]);

                if (Math.Abs(rotateDeg) > 0.01 && hostWallId <= 0)
                    RevitHelpers.RotateDeg(doc, fi, rotateDeg);

                if (snapDict != null)
                {
                    RevitHelpers.SnapBox3D(doc, fi,
                        GetNullableDouble(snapDict, "min_x") ?? GetNullableDouble(snapDict, "min_x_mm"),
                        GetNullableDouble(snapDict, "max_x") ?? GetNullableDouble(snapDict, "max_x_mm"),
                        GetNullableDouble(snapDict, "cx") ?? GetNullableDouble(snapDict, "cx_mm"),
                        GetNullableDouble(snapDict, "min_y") ?? GetNullableDouble(snapDict, "min_y_mm"),
                        GetNullableDouble(snapDict, "max_y") ?? GetNullableDouble(snapDict, "max_y_mm"),
                        GetNullableDouble(snapDict, "cy") ?? GetNullableDouble(snapDict, "cy_mm"),
                        GetNullableDouble(snapDict, "min_z") ?? GetNullableDouble(snapDict, "min_z_mm"),
                        GetNullableDouble(snapDict, "max_z") ?? GetNullableDouble(snapDict, "max_z_mm"));
                }

                TagBatch(doc, new[] { fi.Id }, batchId);

                if (tx.GetStatus() == TransactionStatus.Started)
                {
                    doc.Regenerate();
                    txStatus = tx.Commit();
                }
            }

            bool committed = (txStatus == TransactionStatus.Committed);
            if (committed && fi != null) RecordCommittedBatch(doc, batchId, new[] { fi.Id });
            bool alive = committed && fi != null && doc.GetElement(fi.Id) != null;
            if (!alive || pre.Errors.Count > 0)
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "committed", committed },
                    { "tx_status", txStatus.ToString() },
                    { "failure_errors", pre.Errors },
                    { "warnings", pre.Warnings }
                };

            var bb = fi.get_BoundingBox(null);
            var sbb = RevitHelpers.SolidBBoxMM(fi);
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "committed", true },
                { "succeeded_ids", new List<int> { fi.Id.IntegerValue } },
                { "tx_status", txStatus.ToString() },
                { "batch_id", batchId },
                { "id", fi.Id.IntegerValue },
                { "facing", fi.FacingOrientation != null ? new double[] { Math.Round(fi.FacingOrientation.X, 2), Math.Round(fi.FacingOrientation.Y, 2) } : null },
                { "min_mm", bb != null ? new double[] { RevitHelpers.ToMM(bb.Min.X), RevitHelpers.ToMM(bb.Min.Y), RevitHelpers.ToMM(bb.Min.Z) } : null },
                { "max_mm", bb != null ? new double[] { RevitHelpers.ToMM(bb.Max.X), RevitHelpers.ToMM(bb.Max.Y), RevitHelpers.ToMM(bb.Max.Z) } : null },
                { "size_mm", bb != null ? new double[] { RevitHelpers.ToMM(bb.Max.X - bb.Min.X), RevitHelpers.ToMM(bb.Max.Y - bb.Min.Y), RevitHelpers.ToMM(bb.Max.Z - bb.Min.Z) } : null },
                { "solid_bbox_mm", sbb },
                { "warnings", pre.Warnings }
            };
        }

        private Dictionary<string, object> HandleCutFloorOpening(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null)
                return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };

            int floorId = GetInt(payload, "floor_id", -1);
            var floor = doc.GetElement(new ElementId(floorId)) as Floor;
            if (floor == null)
                return new Dictionary<string, object> { { "ok", false }, { "error", "Floor not found: " + floorId } };

            double minX = GetDouble(payload, "min_x_mm", double.NaN);
            double maxX = GetDouble(payload, "max_x_mm", double.NaN);
            double minY = GetDouble(payload, "min_y_mm", double.NaN);
            double maxY = GetDouble(payload, "max_y_mm", double.NaN);
            if (double.IsNaN(minX) || double.IsNaN(maxX) || double.IsNaN(minY) || double.IsNaN(maxY) || minX >= maxX || minY >= maxY)
                return new Dictionary<string, object> { { "ok", false }, { "error", "Invalid finite opening bounds: require min_x_mm < max_x_mm and min_y_mm < max_y_mm." } };
            bool replace = GetBool(payload, "replace_existing", false);

            var pa0 = floor.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED);
            double areaBefore = pa0 != null ? Math.Round(pa0.AsDouble() * 0.092903, 3) : -1;

            BridgeFailurePreprocessor pre;
            Opening op = null;
            TransactionStatus txStatus = TransactionStatus.Uninitialized;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Bridge CutFloorOpening", out pre))
            {
                if (replace)
                {
                    var oldIds = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_FloorOpening)
                        .WhereElementIsNotElementType().Cast<Opening>()
                        .Where(o => o.Host != null && o.Host.Id.IntegerValue == floorId)
                        .Select(o => o.Id).ToList();
                    foreach (var oid in oldIds) doc.Delete(oid);
                    doc.Regenerate();
                }

                var bb = floor.get_BoundingBox(null);
                double zMm = bb != null ? bb.Max.Z * 304.8 : 0.0;
                var ca = new CurveArray();
                var p0 = RevitHelpers.PT(minX, minY, zMm);
                var p1 = RevitHelpers.PT(maxX, minY, zMm);
                var p2 = RevitHelpers.PT(maxX, maxY, zMm);
                var p3 = RevitHelpers.PT(minX, maxY, zMm);
                ca.Append(Line.CreateBound(p0, p1));
                ca.Append(Line.CreateBound(p1, p2));
                ca.Append(Line.CreateBound(p2, p3));
                ca.Append(Line.CreateBound(p3, p0));

                op = doc.Create.NewOpening(floor, ca, true);
                if (tx.GetStatus() == TransactionStatus.Started)
                {
                    doc.Regenerate();
                    txStatus = tx.Commit();
                }
            }

            bool committed = (txStatus == TransactionStatus.Committed);
            bool alive = committed && op != null && doc.GetElement(op.Id) != null;
            var pa1 = floor.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED);
            double areaAfter = pa1 != null ? Math.Round(pa1.AsDouble() * 0.092903, 3) : -1;

            return new Dictionary<string, object>
            {
                { "ok", alive && pre.Errors.Count == 0 },
                { "committed", committed },
                { "tx_status", txStatus.ToString() },
                { "opening_id", alive ? op.Id.IntegerValue : -1 },
                { "area_before_m2", areaBefore },
                { "area_after_m2", areaAfter },
                { "area_cut_m2", Math.Round(areaBefore - areaAfter, 3) },
                { "warnings", pre.Warnings },
                { "failure_errors", pre.Errors }
            };
        }

        private Dictionary<string, object> HandleSwitchView(UIDocument uidoc, Document doc, Dictionary<string, object> payload)
        {
            if (doc == null || uidoc == null)
                return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };

            View target = RevitHelpers.FindView(doc, GetString(payload, "view_name", null), GetString(payload, "view_type", null), GetInt(payload, "view_id", -1));
            if (target == null)
                return new Dictionary<string, object> { { "ok", false }, { "error", "View not found." } };

            uidoc.ActiveView = target;
            return new Dictionary<string, object>
            {
                { "ok", true },
                { "active_view", target.Name },
                { "active_view_id", target.Id.IntegerValue },
                { "active_view_type", target.ViewType.ToString() }
            };
        }

        private Dictionary<string, object> ExportOneView(UIDocument uidoc, Document doc, string viewName, string viewType, int viewId, string outPath, int widthPx)
        {
            bool callerSpecifiedView = !string.IsNullOrWhiteSpace(viewName) || !string.IsNullOrWhiteSpace(viewType) || viewId > 0;
            View target = RevitHelpers.FindView(doc, viewName, viewType, viewId);
            // Only default to ActiveView when the caller did NOT specify any view_name / view_type / view_id!
            if (target == null && !callerSpecifiedView && uidoc != null) target = uidoc.ActiveView;
            if (target == null)
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "committed", false },
                    { "error", callerSpecifiedView
                        ? string.Format("View not found (view_name='{0}', view_type='{1}', view_id={2}).", viewName ?? "", viewType ?? "", viewId)
                        : "No active view found to export." }
                };
            }

            if (string.IsNullOrEmpty(outPath))
            {
                string tmpDir = Path.Combine(Path.GetTempPath(), "Revit2018Bridge_Views");
                Directory.CreateDirectory(tmpDir);
                outPath = Path.Combine(tmpDir, SanitizeFileName(target.Name) + "_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + ".png");
            }
            else
            {
                string dir = Path.GetDirectoryName(outPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            }

            string dirPath = Path.GetDirectoryName(outPath);
            if (string.IsNullOrEmpty(dirPath)) dirPath = Path.GetTempPath();
            // Export to a fresh unique temp prefix so pre-existing stale PNGs can NEVER masquerade as newly exported images!
            string tempPrefix = "__mcp_exp_" + Guid.NewGuid().ToString("N");
            string tempBaseNoExt = Path.Combine(dirPath, tempPrefix);
            var opts = new ImageExportOptions
            {
                FilePath = tempBaseNoExt,
                HLRandWFViewsFileType = ImageFileType.PNG,
                ShadowViewsFileType = ImageFileType.PNG,
                ImageResolution = ImageResolution.DPI_150,
                FitDirection = FitDirectionType.Horizontal,
                PixelSize = widthPx,
                ZoomType = ZoomFitType.FitToPage,
                ExportRange = ExportRange.SetOfViews
            };
            opts.SetViewsAndSheets(new List<ElementId> { target.Id });

            string exported = null;
            try
            {
                doc.ExportImage(opts);
                var freshFiles = Directory.GetFiles(dirPath, tempPrefix + "*.png")
                    .OrderByDescending(f => File.GetLastWriteTimeUtc(f)).ToList();
                string fresh = freshFiles.FirstOrDefault();
                if (!string.IsNullOrEmpty(fresh) && File.Exists(fresh) && new FileInfo(fresh).Length > 0)
                {
                    if (File.Exists(outPath)) File.Delete(outPath);
                    File.Move(fresh, outPath);
                    exported = outPath;
                }
            }
            finally
            {
                try
                {
                    foreach (string leftover in Directory.GetFiles(dirPath, tempPrefix + "*.png"))
                    {
                        try { File.Delete(leftover); } catch { }
                    }
                }
                catch { }
            }

            bool exportOk = !string.IsNullOrEmpty(exported) && File.Exists(exported) && new FileInfo(exported).Length > 0;
            var res = new Dictionary<string, object>
            {
                { "ok", exportOk },
                { "committed", false },
                { "view_name", target.Name },
                { "view_id", target.Id.IntegerValue },
                { "view_type", target.ViewType.ToString() },
                { "file_path", exportOk ? exported : null }
            };
            if (!exportOk)
                res["error"] = "Revit ExportImage did not produce a new PNG file for view '" + target.Name + "'.";
            return res;
        }

        private Dictionary<string, object> HandleExportView(UIDocument uidoc, Document doc, Dictionary<string, object> payload)
        {
            if (doc == null)
                return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "No active document." } };

            int widthPx = GetInt(payload, "width_px", 1600);
            if (widthPx < 100 || widthPx > 16000)
                throw new ArgumentException("width_px must be in [100, 16000], got " + widthPx + ".");

            if (payload.ContainsKey("views"))
            {
                object rawViews = payload["views"];
                if (rawViews == null || rawViews is string || !(rawViews is System.Collections.IEnumerable))
                    throw new ArgumentException("views must be a non-empty array of view names or {view_name/view_id} objects.");
                string outDir = GetString(payload, "out_dir", Path.Combine(Path.GetTempPath(), "Revit2018Bridge_Views"));
                Directory.CreateDirectory(outDir);
                var results = new List<object>();
                var succeededIds = new List<int>();
                var failedViews = new List<object>();
                int vIdx = 0;
                foreach (var item in (System.Collections.IEnumerable)rawViews)
                {
                    string vn = null, vt = null, op = null;
                    int vid = -1;
                    if (item is string)
                    {
                        vn = ((string)item).Trim();
                        if (string.IsNullOrEmpty(vn))
                        {
                            var f = new Dictionary<string, object> { { "ok", false }, { "index", vIdx }, { "error", "views[" + vIdx + "] is an empty string." } };
                            results.Add(f); failedViews.Add(f); vIdx++; continue;
                        }
                        op = Path.Combine(outDir, SanitizeFileName(vn) + ".png");
                    }
                    else if (item is Dictionary<string, object>)
                    {
                        var d = (Dictionary<string, object>)item;
                        vn = GetString(d, "view_name", null);
                        vt = GetString(d, "view_type", null);
                        vid = GetInt(d, "view_id", -1);
                        op = GetString(d, "out_path", null);
                        if (string.IsNullOrWhiteSpace(vn) && vid <= 0)
                        {
                            var f = new Dictionary<string, object> { { "ok", false }, { "index", vIdx }, { "error", "views[" + vIdx + "] object requires view_name or positive view_id." } };
                            results.Add(f); failedViews.Add(f); vIdx++; continue;
                        }
                        if (string.IsNullOrEmpty(op))
                        {
                            View resolved = RevitHelpers.FindView(doc, vn, vt, vid);
                            string stem;
                            ViewSheet vs = resolved as ViewSheet;
                            if (vs != null)
                                stem = SanitizeFileName(vs.SheetNumber + "_" + vs.Name);
                            else if (resolved != null)
                                stem = SanitizeFileName(resolved.Name + "_" + resolved.ViewType.ToString());
                            else
                                stem = SanitizeFileName((vn ?? ("view_" + vid)) + (vt != null ? "_" + vt : ""));
                            op = Path.Combine(outDir, stem + ".png");
                        }
                    }
                    else
                    {
                        throw new ArgumentException("views[" + vIdx + "] must be a view name string or {view_name/view_id} object.");
                    }
                    var one = ExportOneView(uidoc, doc, vn, vt, vid, op, widthPx);
                    results.Add(one);
                    bool oneOk = one.ContainsKey("ok") && one["ok"] is bool && (bool)one["ok"];
                    if (oneOk)
                    {
                        if (one.ContainsKey("view_id") && one["view_id"] is int)
                            succeededIds.Add((int)one["view_id"]);
                    }
                    else
                    {
                        failedViews.Add(one);
                    }
                    vIdx++;
                }
                if (results.Count == 0)
                    return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "views array is empty." }, { "exported", results }, { "succeeded_ids", succeededIds } };
                return new Dictionary<string, object>
                {
                    { "ok", failedViews.Count == 0 && succeededIds.Count == results.Count },
                    { "committed", false },
                    { "exported_count", succeededIds.Count },
                    { "failed_count", failedViews.Count },
                    { "succeeded_ids", succeededIds },
                    { "exported", results },
                    { "failed_views", failedViews }
                };
            }

            var singleRes = ExportOneView(uidoc, doc,
                GetString(payload, "view_name", null),
                GetString(payload, "view_type", null),
                GetInt(payload, "view_id", -1),
                GetString(payload, "out_path", null),
                widthPx);
            singleRes["committed"] = false;
            bool singleOk = singleRes.ContainsKey("ok") && singleRes["ok"] is bool && (bool)singleRes["ok"];
            singleRes["succeeded_ids"] = (singleOk && singleRes.ContainsKey("view_id") && singleRes["view_id"] is int)
                ? new List<int> { (int)singleRes["view_id"] }
                : new List<int>();
            return singleRes;
        }

        private Dictionary<string, object> HandleSave(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null)
                return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };

            string savePath = GetString(payload, "path", null);
            if (!string.IsNullOrEmpty(savePath))
                doc.SaveAs(savePath, new SaveAsOptions { OverwriteExistingFile = true });
            else
                doc.Save();

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "path", doc.PathName },
                { "saved_at", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") }
            };
        }

        private static bool IsCriticalElement(Element e)
        {
            return (e is Level) || (e is Grid) || (e is View) || (e is ElementType)
                || (e is Family) || (e is ProjectInfo) || (e is Phase) || (e is Material)
                || (e is ReferencePlane) || (e is Dimension) || (e is Autodesk.Revit.DB.Group)
                || (e is RevitLinkInstance) || (e is ImportInstance);
        }

        private Dictionary<string, object> HandleDeleteElements(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };
            bool dryRun = GetBool(payload, "dry_run", false);
            bool allowCritical = GetBool(payload, "allow_critical", false);
            bool forceBulk = GetBool(payload, "force", false);
            bool ignoreMissing = GetBool(payload, "ignore_missing", false);
            var ids = new List<ElementId>();
            int singleId = GetInt(payload, "element_id", -1);
            if (singleId > 0) ids.Add(new ElementId(singleId));
            if (payload.ContainsKey("element_ids"))
            {
                object rawIds = payload["element_ids"];
                if (rawIds == null || !(rawIds is System.Collections.IEnumerable) || rawIds is string)
                    throw new ArgumentException("element_ids must be an array of positive integer ElementIds.");
                int idx = 0;
                foreach (object it in (System.Collections.IEnumerable)rawIds)
                {
                    int v;
                    if (!RevitHelpers.TryParseStrictInt(it, out v) || v <= 0)
                        throw new ArgumentException(string.Format("element_ids[{0}] must be a positive integer ElementId (got '{1}').", idx, it ?? "null"));
                    if (!ids.Any(x => x.IntegerValue == v))
                        ids.Add(new ElementId(v));
                    idx++;
                }
            }
            if (ids.Count == 0)
                return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "Provide element_id or non-empty element_ids=[...]." } };

            var valid = new List<Element>();
            var missing = new List<int>();
            var blockedCritical = new List<string>();
            foreach (ElementId id in ids)
            {
                Element e = doc.GetElement(id);
                if (e == null) { missing.Add(id.IntegerValue); continue; }
                if (!allowCritical && IsCriticalElement(e))
                {
                    blockedCritical.Add(string.Format("#{0} ({1}: {2})", e.Id.IntegerValue, e.GetType().Name, e.Name));
                    continue;
                }
                valid.Add(e);
            }
            if (dryRun)
            {
                var preview = valid.Take(30).Select(e => new Dictionary<string, object>
                {
                    { "id", e.Id.IntegerValue },
                    { "category", e.Category != null ? e.Category.Name : e.GetType().Name },
                    { "name", e.Name }
                }).ToList();

                // Simulate cascade inside a rolled-back transaction so dry_run previews REAL cascaded deletions & delete errors!
                var dryRequestedSet = new HashSet<int>(valid.Select(e => e.Id.IntegerValue));
                var dryTotalDeleted = new HashSet<int>();
                var dryCascadedCritical = new List<string>();
                var dryFailed = new List<string>();
                if (valid.Count > 0)
                {
                    BridgeFailurePreprocessor preDry;
                    using (var txDry = RevitHelpers.StartSafeTx(doc, "DryRun Delete Cascade Preview", out preDry))
                    {
                        foreach (Element e in valid)
                        {
                            if (doc.GetElement(e.Id) == null) continue;
                            try
                            {
                                ICollection<ElementId> rem = doc.Delete(e.Id);
                                if (rem != null && rem.Count > 0)
                                {
                                    foreach (ElementId rid in rem) dryTotalDeleted.Add(rid.IntegerValue);
                                }
                                else
                                {
                                    dryFailed.Add(string.Format("#{0}: doc.Delete returned 0 elements in dry-run", e.Id.IntegerValue));
                                }
                            }
                            catch (Exception exDry)
                            {
                                dryFailed.Add(string.Format("#{0}: {1}", e.Id.IntegerValue, exDry.Message));
                            }
                        }
                        txDry.RollBack();
                    }
                    foreach (int cid in dryTotalDeleted)
                    {
                        if (dryRequestedSet.Contains(cid)) continue;
                        Element ce = doc.GetElement(new ElementId(cid));
                        if (ce != null && IsCriticalElement(ce))
                            dryCascadedCritical.Add(string.Format("#{0} ({1}: {2})", ce.Id.IntegerValue, ce.GetType().Name, ce.Name));
                    }
                }
                var dryCascadedIds = dryTotalDeleted.Where(idInt => !dryRequestedSet.Contains(idInt)).Take(50).ToList();
                var dryBlockReasons = new List<string>();
                if (blockedCritical.Count > 0) dryBlockReasons.Add("requested critical elements blocked (allow_critical=false)");
                if (!allowCritical && dryCascadedCritical.Count > 0) dryBlockReasons.Add("cascaded deletion includes critical elements (allow_critical=false)");
                if (!forceBulk && dryTotalDeleted.Count > 100) dryBlockReasons.Add("total deletion including cascade exceeds 100 (force=false)");
                if (!ignoreMissing && missing.Count > 0) dryBlockReasons.Add("some requested element_ids do not exist (ignore_missing=false)");
                if (valid.Count == 0) dryBlockReasons.Add("none of the specified element_ids exist");
                if (dryFailed.Count > 0) dryBlockReasons.Add("one or more elements failed to delete in dry-run simulation");
                bool dryOk = dryBlockReasons.Count == 0;
                var dryRes = new Dictionary<string, object>
                {
                    { "ok", dryOk }, { "dry_run", true }, { "committed", false },
                    { "would_delete_count", valid.Count },
                    { "would_delete_total_count", dryTotalDeleted.Count },
                    { "would_cascade_count", Math.Max(0, dryTotalDeleted.Count - valid.Count) },
                    { "would_cascade_ids", dryCascadedIds },
                    { "would_cascade_critical", dryCascadedCritical },
                    { "dry_run_failed", dryFailed },
                    { "exceeds_bulk_limit_100", dryTotalDeleted.Count > 100 },
                    { "missing_ids", missing },
                    { "blocked_critical", blockedCritical },
                    { "succeeded_ids", new List<int>() },
                    { "preview", preview }
                };
                if (dryBlockReasons.Count > 0) dryRes["would_block_reasons"] = dryBlockReasons;
                return dryRes;
            }
            if (blockedCritical.Count > 0)
            {
                return new Dictionary<string, object>
                {
                    { "ok", false }, { "committed", false },
                    { "error", "Refusing to delete critical infrastructure elements (Level/Grid/View/ElementType/Family/ProjectInfo/Phase/Material) without allow_critical=true." },
                    { "blocked_critical", blockedCritical }
                };
            }
            if (missing.Count > 0 && !ignoreMissing)
            {
                return new Dictionary<string, object>
                {
                    { "ok", false }, { "committed", false },
                    { "error", string.Format("Some specified element_ids do not exist ({0} missing). No elements were deleted. Pass ignore_missing=true to delete only existing IDs.", missing.Count) },
                    { "missing_ids", missing }
                };
            }
            if (valid.Count == 0)
                return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "None of the specified element_ids exist." }, { "missing_ids", missing } };
            if (valid.Count > 100 && !forceBulk)
            {
                return new Dictionary<string, object>
                {
                    { "ok", false }, { "committed", false },
                    { "error", string.Format("Safety guard: refusing to delete {0} elements (>100) without force=true. Preview with dry_run=true first.", valid.Count) },
                    { "requested_count", valid.Count }
                };
            }

            // Snapshot critical elements BEFORE deleting so we catch cascaded critical deletions even when total <= 100!
            var criticalSnapshot = new Dictionary<int, string>();
            if (!allowCritical)
            {
                foreach (Element ce in new FilteredElementCollector(doc).WhereElementIsNotElementType())
                {
                    if (IsCriticalElement(ce))
                        criticalSnapshot[ce.Id.IntegerValue] = string.Format("#{0} ({1}: {2})", ce.Id.IntegerValue, ce.GetType().Name, ce.Name);
                }
                foreach (Element ce in new FilteredElementCollector(doc).WhereElementIsElementType())
                {
                    if (IsCriticalElement(ce))
                        criticalSnapshot[ce.Id.IntegerValue] = string.Format("#{0} ({1}: {2})", ce.Id.IntegerValue, ce.GetType().Name, ce.Name);
                }
            }

            BridgeFailurePreprocessor pre;
            int deletedRequested = 0;
            var allDeletedIds = new HashSet<int>();
            var requestedSet = new HashSet<int>(valid.Select(e => e.Id.IntegerValue));
            var cascadedCritical = new List<string>();
            var failed = new List<string>();
            string abortReason = null;
            TransactionStatus txStatus = TransactionStatus.Uninitialized;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Bridge DeleteElements", out pre))
            {
                foreach (Element e in valid)
                {
                    if (doc.GetElement(e.Id) == null) continue;
                    try
                    {
                        ICollection<ElementId> removed = doc.Delete(e.Id);
                        if (removed != null && removed.Count > 0)
                        {
                            deletedRequested++;
                            foreach (ElementId rid in removed) allDeletedIds.Add(rid.IntegerValue);
                        }
                        else
                        {
                            failed.Add(string.Format("#{0}: doc.Delete returned 0 removed elements", e.Id.IntegerValue));
                        }
                    }
                    catch (Exception ex)
                    {
                        failed.Add(string.Format("#{0}: {1}", e.Id.IntegerValue, ex.Message));
                    }
                }
                if (!allowCritical)
                {
                    foreach (int cid in allDeletedIds)
                    {
                        if (requestedSet.Contains(cid)) continue;
                        string desc;
                        if (criticalSnapshot.TryGetValue(cid, out desc)) cascadedCritical.Add(desc);
                    }
                }

                if (!allowCritical && cascadedCritical.Count > 0)
                {
                    abortReason = string.Format("Safety guard: deletion cascaded into {0} critical element(s) without allow_critical=true; rolled back cleanly. Preview with dry_run=true or pass allow_critical=true.", cascadedCritical.Count);
                    tx.RollBack();
                }
                else if (allDeletedIds.Count > 100 && !forceBulk)
                {
                    abortReason = string.Format("Safety guard: deletion cascaded to {0} total elements (>100) without force=true; rolled back cleanly. Preview with dry_run=true or pass force=true.", allDeletedIds.Count);
                    tx.RollBack();
                }
                else if (failed.Count > 0)
                {
                    abortReason = "One or more elements failed to delete; rolled back transaction cleanly so no partial deletion occurred.";
                    tx.RollBack();
                }
                else
                {
                    doc.Regenerate();
                    txStatus = tx.Commit();
                }
            }
            bool committed = (txStatus == TransactionStatus.Committed);
            int totalCascadeSnapshot = allDeletedIds.Count;
            var snapshotCascadedIds = allDeletedIds.Where(idInt => !requestedSet.Contains(idInt)).Take(50).ToList();
            var committedDeletedIds = committed ? allDeletedIds.ToList() : new List<int>();
            if (!committed)
            {
                deletedRequested = 0;
                allDeletedIds.Clear();
            }
            var delOut = new Dictionary<string, object>
            {
                { "ok", committed && pre.Errors.Count == 0 && failed.Count == 0 && cascadedCritical.Count == 0 && deletedRequested > 0 && (ignoreMissing || missing.Count == 0) },
                { "committed", committed },
                { "tx_status", txStatus.ToString() },
                { "requested_deleted_count", deletedRequested },
                { "deleted_count", allDeletedIds.Count },
                { "succeeded_ids", committedDeletedIds },
                { "cascaded_deleted_count", committed ? Math.Max(0, allDeletedIds.Count - deletedRequested) : 0 },
                { "cascaded_deleted_ids", committed ? snapshotCascadedIds : new List<int>() },
                { "cascaded_critical", cascadedCritical },
                { "missing_ids", missing },
                { "failed", failed },
                { "warnings", pre.Warnings },
                { "failure_errors", pre.Errors }
            };
            if (!committed && snapshotCascadedIds.Count > 0)
            {
                delOut["would_cascade_count"] = Math.Max(0, totalCascadeSnapshot - valid.Count);
                delOut["would_cascade_ids"] = snapshotCascadedIds;
            }
            if (!string.IsNullOrEmpty(abortReason)) delOut["error"] = abortReason;
            return delOut;
        }

        private Dictionary<string, object> HandleSetParameters(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };
            int elemId = GetInt(payload, "element_id", -1);
            Element el = elemId > 0 ? doc.GetElement(new ElementId(elemId)) : null;
            if (el == null)
                return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "Element not found: " + elemId } };

            Element elType = (el.GetTypeId() != null && el.GetTypeId() != ElementId.InvalidElementId) ? doc.GetElement(el.GetTypeId()) : null;
            bool applyToSharedType = GetBool(payload, "apply_to_shared_type", false);
            var instParams = GetOptionalDict(payload, "params");
            var instParamsMm = GetOptionalDict(payload, "params_mm");
            var typeParams = GetOptionalDict(payload, "type_params");
            var typeParamsMm = GetOptionalDict(payload, "type_params_mm");
            bool hasTypeParams = (typeParams != null && typeParams.Count > 0) || (typeParamsMm != null && typeParamsMm.Count > 0);

            double? thicknessOpt = null;
            if (payload.ContainsKey("thickness_mm"))
            {
                double tv;
                if (payload["thickness_mm"] == null || !RevitHelpers.TryParseFiniteDouble(payload["thickness_mm"], out tv) || tv <= 10.0)
                    return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "Invalid thickness_mm: must be a finite number > 10mm." } };
                thicknessOpt = tv;
            }

            var updated = new List<string>();
            var skipped = new List<string>();
            var warnings = new List<string>();
            double? actualThicknessMm = null;
            string finalFloorTypeName = null;

            Action<Element, Dictionary<string, object>, bool, string> applyMap = (target, map, isMm, scope) =>
            {
                if (map == null) return;
                if (target == null)
                {
                    foreach (var kv in map) skipped.Add(scope + "." + kv.Key + " (element has no ElementType)");
                    return;
                }
                foreach (var kv in map)
                {
                    Parameter p = target.LookupParameter(kv.Key);
                    if (p == null) { skipped.Add(scope + "." + kv.Key + " (not found)"); continue; }
                    if (p.IsReadOnly) { skipped.Add(scope + "." + kv.Key + " (read-only)"); continue; }
                    try
                    {
                        bool setOk = false;
                        if (p.StorageType == StorageType.Double)
                        {
                            double dv;
                            if (!RevitHelpers.TryParseFiniteDouble(kv.Value, out dv))
                            {
                                skipped.Add(scope + "." + kv.Key + " (must be a finite number, got '" + (kv.Value == null ? "null" : kv.Value.ToString()) + "')");
                                continue;
                            }
                            setOk = p.Set(isMm ? RevitHelpers.MM(dv) : dv);
                        }
                        else if (p.StorageType == StorageType.Integer)
                        {
                            if (kv.Value is bool) setOk = p.Set((bool)kv.Value ? 1 : 0);
                            else
                            {
                                int iv;
                                if (!RevitHelpers.TryParseStrictInt(kv.Value, out iv))
                                {
                                    skipped.Add(scope + "." + kv.Key + " (must be an integer, got '" + (kv.Value == null ? "null" : kv.Value.ToString()) + "')");
                                    continue;
                                }
                                setOk = p.Set(iv);
                            }
                        }
                        else if (p.StorageType == StorageType.String)
                        {
                            setOk = p.Set(kv.Value == null ? "" : kv.Value.ToString());
                        }
                        else if (p.StorageType == StorageType.ElementId)
                        {
                            int eid;
                            if (!RevitHelpers.TryParseStrictInt(kv.Value, out eid))
                            {
                                skipped.Add(scope + "." + kv.Key + " (must be an integer ElementId)");
                                continue;
                            }
                            if (eid != -1 && doc.GetElement(new ElementId(eid)) == null)
                            {
                                skipped.Add(scope + "." + kv.Key + " (target ElementId " + eid + " does not exist)");
                                continue;
                            }
                            setOk = p.Set(new ElementId(eid));
                        }
                        else
                        {
                            skipped.Add(scope + "." + kv.Key + " (unsupported StorageType " + p.StorageType + ")");
                            continue;
                        }
                        if (setOk) updated.Add(scope + "." + kv.Key);
                        else skipped.Add(scope + "." + kv.Key + " (Parameter.Set returned false)");
                    }
                    catch (Exception ex) { skipped.Add(scope + "." + kv.Key + " (" + ex.Message + ")"); }
                }
            };

            BridgeFailurePreprocessor pre;
            TransactionStatus txStatus = TransactionStatus.Uninitialized;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Bridge SetParameters", out pre))
            {
                bool typeAlreadyIsolated = false;

                // 1. Run thickness_mm & shared-FloorType duplication FIRST inside an atomic SubTransaction
                if (thicknessOpt.HasValue)
                {
                    Floor fl = el as Floor;
                    FloorType directFt = el as FloorType;
                    FloorType ft = (fl != null ? fl.FloorType : directFt) ?? (elType as FloorType);
                    if (ft == null)
                    {
                        skipped.Add("thickness_mm (only supported on Floor / FloorType)");
                    }
                    else
                    {
                        if (directFt != null)
                        {
                            int directShared = new FilteredElementCollector(doc).OfClass(typeof(Floor)).Cast<Floor>()
                                .Count(f => f.FloorType != null && f.FloorType.Id.IntegerValue == directFt.Id.IntegerValue);
                            if (directShared > 0)
                                warnings.Add(string.Format("Direct edit on FloorType '{0}' affects all {1} floor instance(s) using this type.", directFt.Name, directShared));
                        }

                        using (SubTransaction stThick = new SubTransaction(doc))
                        {
                            stThick.Start();
                            FloorType targetFt = ft;
                            bool reusedExactSharedFt = false;
                            if (fl != null && !applyToSharedType)
                            {
                                var allFloors = new FilteredElementCollector(doc).OfClass(typeof(Floor)).Cast<Floor>().ToList();
                                int sharedCount = allFloors.Count(f => f.FloorType != null && f.FloorType.Id.IntegerValue == ft.Id.IntegerValue);
                                if (sharedCount > 1)
                                {
                                    var allDocFts = new FilteredElementCollector(doc).OfClass(typeof(FloorType)).Cast<FloorType>().ToList();
                                    string baseName = Regex.Replace(ft.Name, @"_\d+(?:\.\d+)?mm$", "", RegexOptions.IgnoreCase);
                                    string candName = string.Format(CultureInfo.InvariantCulture, "{0}_{1:0.##}mm", baseName, thicknessOpt.Value);
                                    // Reuse an in-use FloorType ONLY if thickness is ALREADY exact (<= 0.01mm) AND no type_params will be mutated — and NEVER rewrite its thickness!
                                    FloorType reuseFt = allDocFts.FirstOrDefault(x =>
                                    {
                                        if (x.IsFoundationSlab || !string.Equals(x.Name, candName, StringComparison.OrdinalIgnoreCase)) return false;
                                        CompoundStructure xcs = x.GetCompoundStructure();
                                        if (xcs == null) return false;
                                        int otherUsersOnCand = allFloors.Count(f => f.Id != fl.Id && f.FloorType != null && f.FloorType.Id.IntegerValue == x.Id.IntegerValue);
                                        if (otherUsersOnCand > 0 && hasTypeParams) return false;
                                        double tol = otherUsersOnCand > 0 ? 0.01 : 0.5;
                                        return Math.Abs(RevitHelpers.ToMM(xcs.GetWidth()) - thicknessOpt.Value) <= tol;
                                    });
                                    if (reuseFt != null)
                                    {
                                        int otherUsersOnReuse = allFloors.Count(f => f.Id != fl.Id && f.FloorType != null && f.FloorType.Id.IntegerValue == reuseFt.Id.IntegerValue);
                                        fl.FloorType = reuseFt;
                                        targetFt = reuseFt;
                                        reusedExactSharedFt = (otherUsersOnReuse > 0);
                                    }
                                    else
                                    {
                                        string uniqueName = candName;
                                        int sfx = 2;
                                        while (allDocFts.Any(x => string.Equals(x.Name, uniqueName, StringComparison.OrdinalIgnoreCase)))
                                        {
                                            uniqueName = candName + "_" + sfx;
                                            sfx++;
                                        }
                                        FloorType dup = ft.Duplicate(uniqueName) as FloorType;
                                        if (dup == null)
                                        {
                                            skipped.Add("thickness_mm (failed to duplicate shared FloorType)");
                                            targetFt = null;
                                        }
                                        else
                                        {
                                            fl.FloorType = dup;
                                            targetFt = dup;
                                            warnings.Add(string.Format("FloorType '{0}' was shared by {1} floors; duplicated to '{2}' to avoid affecting other slabs.", ft.Name, sharedCount, dup.Name));
                                        }
                                    }
                                }
                            }

                            bool thickApplied = (targetFt != null) && (reusedExactSharedFt || RevitHelpers.SetFloorTypeThicknessMM(targetFt, thicknessOpt.Value));
                            if (thickApplied)
                            {
                                if (stThick.Commit() == TransactionStatus.Committed)
                                {
                                    CompoundStructure csOut = targetFt.GetCompoundStructure();
                                    if (csOut != null) actualThicknessMm = Math.Round(RevitHelpers.ToMM(csOut.GetWidth()), 2);
                                    finalFloorTypeName = targetFt.Name;
                                    elType = targetFt;
                                    if (fl != null && !applyToSharedType && !reusedExactSharedFt) typeAlreadyIsolated = true;
                                    updated.Add(string.Format(CultureInfo.InvariantCulture, "FloorType[{0}].thickness_mm={1}", targetFt.Name, actualThicknessMm ?? thicknessOpt.Value));
                                }
                                else
                                {
                                    skipped.Add("thickness_mm (SubTransaction did not commit)");
                                }
                            }
                            else
                            {
                                if (stThick.GetStatus() == TransactionStatus.Started) stThick.RollBack();
                                if (targetFt != null)
                                    skipped.Add("thickness_mm (FloorType CompoundStructure could not be updated or readback mismatch; rolled back type switch)");
                            }
                        }
                    }
                }

                // 2. Guard type_params-only calls on shared ElementTypes when apply_to_shared_type=false!
                if (hasTypeParams && !applyToSharedType && !typeAlreadyIsolated && !(el is ElementType) && elType is ElementType)
                {
                    ElementType et = (ElementType)elType;
                    int otherUsers = new FilteredElementCollector(doc).WhereElementIsNotElementType()
                        .Count(other => other.Id.IntegerValue != el.Id.IntegerValue && other.GetTypeId() != null && other.GetTypeId().IntegerValue == et.Id.IntegerValue);
                    if (otherUsers > 0)
                    {
                        var sameClassNames = new HashSet<string>(
                            new FilteredElementCollector(doc).OfClass(et.GetType()).Cast<ElementType>().Select(x => x.Name),
                            StringComparer.OrdinalIgnoreCase);
                        string baseNm = et.Name + "_el" + el.Id.IntegerValue;
                        string uniqNm = baseNm;
                        int sfx = 2;
                        while (sameClassNames.Contains(uniqNm)) { uniqNm = baseNm + "_" + sfx; sfx++; }
                        ElementType dupEt = null;
                        try { dupEt = et.Duplicate(uniqNm); } catch { dupEt = null; }
                        if (dupEt != null && el.IsValidType(dupEt.Id))
                        {
                            el.ChangeTypeId(dupEt.Id);
                            elType = dupEt;
                            warnings.Add(string.Format("ElementType '{0}' was shared with {1} other instance(s); duplicated to '{2}' before applying type_params (pass apply_to_shared_type=true to edit shared type).", et.Name, otherUsers, dupEt.Name));
                        }
                        else
                        {
                            skipped.Add(string.Format("type_params refused: ElementType '{0}' is shared with {1} other instance(s) and could not be safely duplicated (pass apply_to_shared_type=true to confirm shared edit).", et.Name, otherUsers));
                            typeParams = null;
                            typeParamsMm = null;
                        }
                    }
                }

                if (el is ElementType && ((instParams != null && instParams.Count > 0) || (instParamsMm != null && instParamsMm.Count > 0) || hasTypeParams))
                {
                    int directUsers = new FilteredElementCollector(doc).WhereElementIsNotElementType()
                        .Count(other => other.GetTypeId() != null && other.GetTypeId().IntegerValue == el.Id.IntegerValue);
                    if (directUsers > 0)
                        warnings.Add(string.Format("Direct parameter edit on ElementType '{0}' affects all {1} instance(s) using this type.", el.Name, directUsers));
                }
                if (instParams != null) applyMap(el, instParams, false, "instance");
                if (instParamsMm != null) applyMap(el, instParamsMm, true, "instance");
                if (typeParams != null || typeParamsMm != null)
                {
                    if (typeParams != null) applyMap(elType, typeParams, false, "type");
                    if (typeParamsMm != null) applyMap(elType, typeParamsMm, true, "type");
                }

                // Roll back cleanly if any parameter failed or nothing was updated so ok:false never leaves partial side effects!
                if (skipped.Count > 0 || updated.Count == 0)
                {
                    tx.RollBack();
                }
                else
                {
                    doc.Regenerate();
                    txStatus = tx.Commit();
                }
            }

            warnings.AddRange(pre.Warnings);
            bool committed = (txStatus == TransactionStatus.Committed);
            Dictionary<string, object> bboxDict = null;
            try
            {
                Element elAfter = doc.GetElement(new ElementId(elemId));
                BoundingBoxXYZ bb = elAfter != null ? elAfter.get_BoundingBox(null) : null;
                if (bb != null)
                {
                    bboxDict = new Dictionary<string, object>
                    {
                        { "min", new double[] { RevitHelpers.ToMM(bb.Min.X), RevitHelpers.ToMM(bb.Min.Y), RevitHelpers.ToMM(bb.Min.Z) } },
                        { "max", new double[] { RevitHelpers.ToMM(bb.Max.X), RevitHelpers.ToMM(bb.Max.Y), RevitHelpers.ToMM(bb.Max.Z) } }
                    };
                }
            }
            catch { }

            var resOut = new Dictionary<string, object>
            {
                { "ok", committed && pre.Errors.Count == 0 && updated.Count > 0 && skipped.Count == 0 },
                { "committed", committed },
                { "tx_status", txStatus.ToString() },
                { "element_id", elemId },
                { "updated", committed ? updated : new List<string>() },
                { "skipped", skipped },
                { "bbox_mm", bboxDict },
                { "warnings", warnings },
                { "failure_errors", pre.Errors }
            };
            if (!committed && updated.Count > 0) resOut["rolled_back_updates"] = updated;
            if (committed && actualThicknessMm.HasValue) resOut["actual_thickness_mm"] = actualThicknessMm.Value;
            if (committed && !string.IsNullOrEmpty(finalFloorTypeName)) resOut["floor_type"] = finalFloorTypeName;
            return resOut;
        }

        private static List<string> BuildCSharp5Hints(string code, List<string> compileErrors)
        {
            var hints = new List<string>();
            string joined = string.Join("\n", compileErrors);
            if (code.Contains("$\"") || joined.Contains("CS1056"))
                hints.Add("C# 5 不支持字符串插值 $\"...\"，请改用 string.Format(...)。");
            if (code.Contains("?."))
                hints.Add("C# 5 不支持空条件运算符 ?.，请改用显式 (x != null ? x.Prop : ...)。");
            if (code.Contains("new Plane(") || joined.Contains("Plane"))
                hints.Add("Revit 2018 的 Plane 没有两参数构造函数，请改用 Plane.CreateByNormalAndOrigin(normal, origin)。");
            if (code.Contains("SetLayerThickness") || code.Contains("GetLayer("))
                hints.Add("Revit 2018 的 CompoundStructure 没有 GetLayer/SetLayerThickness，请用 cs.GetLayers() + cs.SetLayerWidth(idx, MM(mm)) + ft.SetCompoundStructure(cs)，或直接调用助手 SetFloorTypeThicknessMM(ft, mm)。");
            if (code.Contains("SetCategoryHidden") && code.Contains("BuiltInCategory"))
                hints.Add("View.SetCategoryHidden 需要 ElementId，请传 new ElementId(BuiltInCategory.OST_...)。");
            if (code.Contains("getBoundingBox") || code.Contains("GetBoundingBox"))
                hints.Add("Element 包围盒请调用 elem.get_BoundingBox(null) 或直接用助手 SolidBBoxMM(elem)。");
            if (code.Contains("GetNumFamilyTemplates"))
                hints.Add("Revit 2018 没有 GetNumFamilyTemplates，请直接用内置助手 CreateFamilyDoc(\"window\"|\"door\"|\"generic\")。");
            return hints;
        }

        private Dictionary<string, object> HandleExec(UIApplication uiapp, UIDocument uidoc, Document doc, Dictionary<string, object> payload)
        {
            if (string.Equals(Environment.GetEnvironmentVariable("REVIT_BRIDGE_DISABLE_EXEC"), "1", StringComparison.OrdinalIgnoreCase))
                return new Dictionary<string, object> { { "ok", false }, { "error", "revit_exec is disabled by REVIT_BRIDGE_DISABLE_EXEC=1. Use native JSON tools instead." } };

            string code = GetString(payload, "code", null);
            if (string.IsNullOrEmpty(code))
                return new Dictionary<string, object> { { "ok", false }, { "error", "Missing 'code' field." } };

            string txMode = (GetString(payload, "transaction", "none") ?? "none").Trim().ToLowerInvariant();
            if (txMode != "none" && txMode != "auto")
                throw new ArgumentException("transaction must be 'none' or 'auto', got '" + txMode + "'.");
            string txName = GetString(payload, "transaction_name", "Revit2018Bridge Exec");
            Dictionary<string, object> args = GetOptionalDict(payload, "args") ?? new Dictionary<string, object>();

            var usings = new List<string>(DefaultUsings);
            if (payload.ContainsKey("extra_usings"))
            {
                object rawUsings = payload["extra_usings"];
                if (rawUsings == null || rawUsings is string || !(rawUsings is System.Collections.IEnumerable))
                    throw new ArgumentException("extra_usings must be an array of namespace strings.");
                int ui = 0;
                foreach (var u in (System.Collections.IEnumerable)rawUsings)
                {
                    if (!(u is string) || string.IsNullOrWhiteSpace((string)u))
                        throw new ArgumentException("extra_usings[" + ui + "] must be a non-empty namespace string.");
                    string us = ((string)u).Trim();
                    if (!usings.Contains(us)) usings.Add(us);
                    ui++;
                }
            }
            string extraClasses = GetString(payload, "extra_classes", "");

            var sb = new StringBuilder();
            foreach (var u in usings) sb.AppendLine("using " + u + ";");
            sb.AppendLine("namespace Revit2018BridgeDynamic {");
            if (!string.IsNullOrEmpty(extraClasses)) sb.AppendLine(extraClasses);
            sb.AppendLine("  public class ScriptRunner {");
            sb.AppendLine("    public List<string> Logs = new List<string>();");
            sb.AppendLine("    private Document _doc;");
            sb.AppendLine("    private UIApplication _uiapp;");
            sb.AppendLine("    public void Log(object msg) { Logs.Add(msg == null ? \"null\" : msg.ToString()); }");
            sb.AppendLine("    public double MM(double mm) { return RevitHelpers.MM(mm); }");
            sb.AppendLine("    public double ToMM(double ft) { return RevitHelpers.ToMM(ft); }");
            sb.AppendLine("    public XYZ PT(double x_mm, double y_mm, double z_mm = 0.0) { return RevitHelpers.PT(x_mm, y_mm, z_mm); }");
            sb.AppendLine("    public Level GetLevel(string name) { return RevitHelpers.GetLevel(_doc, name); }");
            sb.AppendLine("    public View GetView(string name, string viewType = null) { return RevitHelpers.FindView(_doc, name, viewType, -1); }");
            sb.AppendLine("    public FamilySymbol DupOrGet(int baseId, string newName) { return RevitHelpers.DupOrGet(_doc, baseId, newName); }");
            sb.AppendLine("    public FamilySymbol DupOrGetForEdit(int baseId, string newName, Func<FamilySymbol, bool> match, out bool created) { return RevitHelpers.DupOrGetForEdit(_doc, baseId, newName, match, out created); }");
            sb.AppendLine("    public bool SetMM(Element e, string p, double mm) { return RevitHelpers.SetMM(e, p, mm); }");
            sb.AppendLine("    public bool SetFloorTypeThicknessMM(FloorType ft, double mm) { return RevitHelpers.SetFloorTypeThicknessMM(ft, mm); }");
            sb.AppendLine("    public Transaction StartSafeTx(Document targetDoc, string name) { BridgeFailurePreprocessor _p; return RevitHelpers.StartSafeTx(targetDoc, name, out _p); }");
            sb.AppendLine("    public Document CreateFamilyDoc(string kind) { string tpl = RevitHelpers.FindFamilyTemplate(kind); if (string.IsNullOrEmpty(tpl)) throw new Exception(\"Family template not found for kind: \" + kind); return _uiapp.Application.NewFamilyDocument(tpl); }");
            sb.AppendLine("    public ElementId CreateFamilyMaterial(Document fdoc, string name, int r, int g, int b, int transparency = 0) { return RevitHelpers.CreateFamilyMaterial(fdoc, name, r, g, b, transparency); }");
            sb.AppendLine("    public Dictionary<string, object> SolidBBoxMM(Element e) { return RevitHelpers.SolidBBoxMM(e); }");
            sb.AppendLine("    public void RotateToFacing(FamilyInstance fi, double tx, double ty) { RevitHelpers.RotateToFacing(_doc, fi, tx, ty); }");
            sb.AppendLine("    public void RotateDeg(Element el, double deg) { RevitHelpers.RotateDeg(_doc, el, deg); }");
            sb.AppendLine("    public void SnapBox(Element el, double? minX, double? maxX, double? cx, double? minY, double? maxY, double? cy) { RevitHelpers.SnapBox(_doc, el, minX, maxX, cx, minY, maxY, cy); }");
            sb.AppendLine("    public void FlipWallKeepHosted(Wall w) { RevitHelpers.FlipWallKeepHosted(_doc, w); }");
            sb.AppendLine("    public Family SafeLoadFamily(string path, string sym = null, bool overwrite = false) { return RevitHelpers.SafeLoadFamily(_doc, path, sym, overwrite); }");
            sb.AppendLine("    public object Run(UIApplication uiapp, UIDocument uidoc, Document doc, Dictionary<string, object> args) {");
            sb.AppendLine("      _uiapp = uiapp; _doc = doc;");
            sb.AppendLine(code);
            sb.AppendLine("      return null;");
            sb.AppendLine("    }");
            sb.AppendLine("  }");
            sb.AppendLine("}");

            string fullSource = sb.ToString();
            string cacheKey = ComputeSha256(fullSource);
            Assembly compiledAsm;
            bool cacheHit = _execCache.TryGetValue(cacheKey, out compiledAsm);

            if (!cacheHit)
            {
                var providerOpts = new Dictionary<string, string> { { "CompilerVersion", "v4.0" } };
                using (var provider = new CSharpCodeProvider(providerOpts))
                {
                    var cp = new CompilerParameters { GenerateInMemory = true, GenerateExecutable = false, TreatWarningsAsErrors = false };
                    cp.ReferencedAssemblies.Add("System.dll");
                    cp.ReferencedAssemblies.Add("System.Core.dll");
                    cp.ReferencedAssemblies.Add("Microsoft.CSharp.dll");
                    cp.ReferencedAssemblies.Add("System.Web.Extensions.dll");
                    cp.ReferencedAssemblies.Add(typeof(Document).Assembly.Location);
                    cp.ReferencedAssemblies.Add(typeof(UIApplication).Assembly.Location);
                    cp.ReferencedAssemblies.Add(typeof(RevitHelpers).Assembly.Location);

                    CompilerResults cr = provider.CompileAssemblyFromSource(cp, fullSource);
                    if (cr.Errors.HasErrors)
                    {
                        var errs = new List<string>();
                        foreach (CompilerError ce in cr.Errors)
                            if (!ce.IsWarning) errs.Add(string.Format("Line {0}: [{1}] {2}", ce.Line, ce.ErrorNumber, ce.ErrorText));
                        var hints = BuildCSharp5Hints(code, errs);
                        var failOut = new Dictionary<string, object> { { "ok", false }, { "compile_errors", errs }, { "error", "C# 5 compilation failed." } };
                        if (hints.Count > 0) failOut["csharp5_hints"] = hints;
                        return failOut;
                    }
                    compiledAsm = cr.CompiledAssembly;
                    if (_execCache.Count >= 64) _execCache.Clear();
                    _execCache.TryAdd(cacheKey, compiledAsm);
                }
            }

            {
                Type runnerType = compiledAsm.GetType("Revit2018BridgeDynamic.ScriptRunner");
                object runner = Activator.CreateInstance(runnerType);
                MethodInfo runMethod = runnerType.GetMethod("Run");
                FieldInfo logsField = runnerType.GetField("Logs");

                object retVal = null;
                var warnings = new List<string>();
                var failureErrors = new List<string>();

                // v5.2.0+ Global FailuresProcessing + DialogBoxShowing dual shield: intercepts modal warning/error
                // dialogs AND TaskDialog/MessageBox popups (family load, duplicate type) — ZERO modal freezes!
                EventHandler<FailuresProcessingEventArgs> globalFailShield = (sender, e) =>
                {
                    try
                    {
                        FailuresAccessor fa = e.GetFailuresAccessor();
                        IList<FailureMessageAccessor> msgs = fa.GetFailureMessages();
                        if (msgs == null || msgs.Count == 0) return;
                        bool hasError = false;
                        foreach (FailureMessageAccessor f in msgs)
                        {
                            string desc = f.GetDescriptionText();
                            if (f.GetSeverity() == FailureSeverity.Warning)
                            {
                                warnings.Add(desc);
                                fa.DeleteWarning(f);
                            }
                            else
                            {
                                failureErrors.Add(desc);
                                hasError = true;
                            }
                        }
                        if (hasError) e.SetProcessingResult(FailureProcessingResult.ProceedWithRollBack);
                    }
                    catch { }
                };

                EventHandler<DialogBoxShowingEventArgs> globalDialogShield = (sender, e) =>
                {
                    string note;
                    RevitHelpers.TryDismissModalDialogSafely(e, out note);
                    warnings.Add(note);
                };

                bool isAutoTx = string.Equals(txMode, "auto", StringComparison.OrdinalIgnoreCase) && doc != null;
                bool autoTxCommitted = !isAutoTx; // Must become true ONLY when auto transaction actually commits!
                int execCommitCount = 0;
                int execRollbackCount = 0;
                EventHandler<DocumentChangedEventArgs> execCommitTracker = (s, e) =>
                {
                    try
                    {
                        if (e == null) return;
                        Document changedDoc = e.GetDocument();
                        if (doc != null && changedDoc != null && !changedDoc.Equals(doc)) return;
                        if (e.Operation == UndoOperation.TransactionCommitted) execCommitCount++;
                        else if (e.Operation == UndoOperation.TransactionRolledBack || e.Operation == UndoOperation.TransactionGroupRolledBack) execRollbackCount++;
                    }
                    catch { }
                };
                bool failSub = false;
                bool dlgSub = false;
                bool chgSub = false;
                try
                {
                    uiapp.Application.DocumentChanged += execCommitTracker;
                    chgSub = true;
                    uiapp.Application.FailuresProcessing += globalFailShield;
                    failSub = true;
                    uiapp.DialogBoxShowing += globalDialogShield;
                    dlgSub = true;

                    if (isAutoTx)
                    {
                        BridgeFailurePreprocessor pre;
                        using (var tx = RevitHelpers.StartSafeTx(doc, txName, out pre))
                        {
                            try
                            {
                                retVal = runMethod.Invoke(runner, new object[] { uiapp, uidoc, doc, args });
                                TransactionStatus curSt = tx.GetStatus();
                                if (curSt == TransactionStatus.Started)
                                {
                                    doc.Regenerate();
                                    autoTxCommitted = (tx.Commit() == TransactionStatus.Committed);
                                }
                                else if (curSt == TransactionStatus.Committed)
                                {
                                    autoTxCommitted = true;
                                }
                                else
                                {
                                    autoTxCommitted = false;
                                    failureErrors.Add("Auto transaction was not committed (final status=" + curSt + ").");
                                }
                                warnings.AddRange(pre.Warnings);
                                failureErrors.AddRange(pre.Errors);
                            }
                            catch (TargetInvocationException tie)
                            {
                                if (tx.GetStatus() == TransactionStatus.Started) tx.RollBack();
                                var inner = tie.InnerException ?? tie;
                                warnings.AddRange(pre.Warnings);
                                failureErrors.AddRange(pre.Errors);
                                return new Dictionary<string, object>
                                {
                                    { "ok", false },
                                    { "committed", execCommitCount > 0 },
                                    { "tx_commits", execCommitCount },
                                    { "tx_rollbacks", execRollbackCount },
                                    { "error", inner.Message },
                                    { "traceback", inner.ToString() },
                                    { "logs", logsField.GetValue(runner) },
                                    { "warnings", warnings },
                                    { "failure_errors", failureErrors }
                                };
                            }
                        }
                    }
                    else
                    {
                        try
                        {
                            retVal = runMethod.Invoke(runner, new object[] { uiapp, uidoc, doc, args });
                            if (execRollbackCount > 0 && execCommitCount == 0)
                                failureErrors.Add(string.Format("Manual transaction rolled back during exec without committing (rollbacks={0}, commits=0).", execRollbackCount));
                        }
                        catch (TargetInvocationException tie)
                        {
                            var inner = tie.InnerException ?? tie;
                            return new Dictionary<string, object>
                            {
                                { "ok", false },
                                { "committed", execCommitCount > 0 },
                                { "tx_commits", execCommitCount },
                                { "tx_rollbacks", execRollbackCount },
                                { "error", inner.Message },
                                { "traceback", inner.ToString() },
                                { "logs", logsField.GetValue(runner) },
                                { "warnings", warnings },
                                { "failure_errors", failureErrors }
                            };
                        }
                    }
                }
                finally
                {
                    if (dlgSub) uiapp.DialogBoxShowing -= globalDialogShield;
                    if (failSub) uiapp.Application.FailuresProcessing -= globalFailShield;
                    if (chgSub) uiapp.Application.DocumentChanged -= execCommitTracker;
                }

                // v5.2.0 Post-exec anti-lazy family template check
                if ((code.Contains("公制常规模型") || code.IndexOf("Generic Model", StringComparison.OrdinalIgnoreCase) >= 0) &&
                    Regex.IsMatch(code, @"(外窗|飘窗|推拉门|平开门|窗C\d|门M\d|BIM_C\d|Window|Door).*\.rfa", RegexOptions.IgnoreCase) &&
                    !code.Contains("门头") && !code.Contains("门廊"))
                {
                    warnings.Add("警告：检测到用「公制常规模型.rft」创建门/窗族！门窗必须用 revit_create_custom_window_rfa、revit_resolve_arch_family 或 公制窗.rft/公制门.rft，否则无法切墙洞且门窗明细表为空。");
                }

                return new Dictionary<string, object>
                {
                    { "ok", autoTxCommitted && failureErrors.Count == 0 },
                    { "committed", isAutoTx ? autoTxCommitted : (execCommitCount > 0) },
                    { "tx_commits", execCommitCount },
                    { "tx_rollbacks", execRollbackCount },
                    { "cache_hit", cacheHit },
                    { "result", SanitizeForJson(retVal) },
                    { "logs", logsField.GetValue(runner) },
                    { "warnings", warnings },
                    { "failure_errors", failureErrors }
                };
            }
        }

        private static string ComputeSha256(string text)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(text ?? ""));
                var hex = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++) hex.Append(hash[i].ToString("x2"));
                return hex.ToString();
            }
        }

        private int CountCat(Document doc, BuiltInCategory bic)
        {
            return new FilteredElementCollector(doc).OfCategory(bic).WhereElementIsNotElementType().GetElementCount();
        }

        private object SanitizeForJson(object obj)
        {
            if (obj == null) return null;
            if (obj is string || obj is bool || obj is int || obj is long || obj is double || obj is float || obj is decimal) return obj;
            if (obj is ElementId) return ((ElementId)obj).IntegerValue;
            if (obj is XYZ)
            {
                var p = (XYZ)obj;
                return new double[] { RevitHelpers.ToMM(p.X), RevitHelpers.ToMM(p.Y), RevitHelpers.ToMM(p.Z) };
            }
            if (obj is IDictionary<string, object>)
            {
                var d = new Dictionary<string, object>();
                foreach (var kv in (IDictionary<string, object>)obj) d[kv.Key] = SanitizeForJson(kv.Value);
                return d;
            }
            if (obj is System.Collections.IDictionary)
            {
                var d = new Dictionary<string, object>();
                foreach (System.Collections.DictionaryEntry de in (System.Collections.IDictionary)obj) d[de.Key.ToString()] = SanitizeForJson(de.Value);
                return d;
            }
            if (obj is System.Collections.IEnumerable)
            {
                var list = new List<object>();
                foreach (var item in (System.Collections.IEnumerable)obj) list.Add(SanitizeForJson(item));
                return list;
            }
            return obj.ToString();
        }

        private static Dictionary<string, object> GetOptionalDict(Dictionary<string, object> d, string key)
        {
            object val;
            if (d == null || !d.TryGetValue(key, out val)) return null;
            if (val == null)
                throw new ArgumentException(string.Format("Parameter '{0}' cannot be null; omit the key if unused.", key));
            var dict = val as Dictionary<string, object>;
            if (dict == null)
                throw new ArgumentException(string.Format("Parameter '{0}' must be a JSON object, got {1}.", key, val.GetType().Name));
            return dict;
        }

        private static string GetString(Dictionary<string, object> d, string key, string def)
        {
            object val;
            if (d == null || !d.TryGetValue(key, out val)) return def;
            if (val == null)
                throw new ArgumentException(string.Format("Parameter '{0}' cannot be null; omit the key to use default.", key));
            if (val is System.Collections.IDictionary || (val is System.Collections.IEnumerable && !(val is string)))
                throw new ArgumentException(string.Format("Parameter '{0}' must be a scalar string, got {1}.", key, val.GetType().Name));
            return val.ToString();
        }

        private static int GetInt(Dictionary<string, object> d, string key, int def)
        {
            object val;
            if (d == null || !d.TryGetValue(key, out val)) return def;
            if (val == null)
                throw new ArgumentException(string.Format("Parameter '{0}' cannot be null; omit the key to use default.", key));
            int res;
            if (RevitHelpers.TryParseStrictInt(val, out res)) return res;
            throw new ArgumentException(string.Format("Invalid integer value for parameter '{0}': '{1}'", key, val));
        }

        private static double GetDouble(Dictionary<string, object> d, string key, double def)
        {
            object val;
            if (d == null || !d.TryGetValue(key, out val)) return def;
            if (val == null)
                throw new ArgumentException(string.Format("Parameter '{0}' cannot be null; omit the key to use default.", key));
            double res;
            if (RevitHelpers.TryParseFiniteDouble(val, out res)) return res;
            throw new ArgumentException(string.Format("Invalid finite number for parameter '{0}': '{1}'", key, val));
        }

        private static double? GetNullableDouble(Dictionary<string, object> d, string key)
        {
            object val;
            if (d == null || !d.TryGetValue(key, out val)) return null;
            if (val == null)
                throw new ArgumentException(string.Format("Parameter '{0}' cannot be null; omit the key if unused.", key));
            double res;
            if (RevitHelpers.TryParseFiniteDouble(val, out res)) return res;
            throw new ArgumentException(string.Format("Invalid finite number for parameter '{0}': '{1}'", key, val));
        }

        private static bool GetBool(Dictionary<string, object> d, string key, bool def)
        {
            object val;
            if (d == null || !d.TryGetValue(key, out val)) return def;
            if (val == null)
                throw new ArgumentException(string.Format("Parameter '{0}' cannot be null; omit the key to use default.", key));
            if (val is bool) return (bool)val;
            bool res;
            if (bool.TryParse(val.ToString(), out res)) return res;
            throw new ArgumentException(string.Format("Invalid boolean value for parameter '{0}': '{1}'", key, val));
        }

        private static string SanitizeFileName(string name)
        {
            foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            return name;
        }
    }

    // =========================================================================
    // 4. Pure-TCP HTTP Server (127.0.0.1:48884, zero admin / URLACL required)
    // =========================================================================
    public class BridgeApp : IExternalApplication
    {
        private TcpListener _listener;
        private Thread _serverThread;
        private volatile bool _running;
        private BridgeEventHandler _handler;
        private ExternalEvent _externalEvent;
        private string _authToken;
        public const string BridgeVersion = "5.2.3";
        private const int Port = 48884;

        private static string LoadOrCreateAuthToken()
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Revit2018Bridge");
            Directory.CreateDirectory(dir);
            string tokenFile = Path.Combine(dir, "bridge.token");
            try
            {
                if (File.Exists(tokenFile))
                {
                    string existing = File.ReadAllText(tokenFile, Encoding.UTF8).Trim();
                    if (existing.Length >= 16) return existing;
                }
            }
            catch { }

            byte[] raw = new byte[16];
            using (var rng = new RNGCryptoServiceProvider()) { rng.GetBytes(raw); }
            var sb = new StringBuilder(32);
            for (int i = 0; i < raw.Length; i++) sb.Append(raw[i].ToString("x2"));
            string created = sb.ToString();
            try { File.WriteAllText(tokenFile, created, new UTF8Encoding(false)); } catch { }
            return created;
        }

        public Result OnStartup(UIControlledApplication application)
        {
            try
            {
                var selfAsm = Assembly.GetExecutingAssembly();
                AppDomain.CurrentDomain.AssemblyResolve += (s, e) =>
                {
                    if (e.Name != null && e.Name.StartsWith("Revit2018Bridge")) return selfAsm;
                    return null;
                };
                _authToken = LoadOrCreateAuthToken();
                _handler = new BridgeEventHandler();
                _externalEvent = ExternalEvent.Create(_handler);
                _running = true;

                _listener = new TcpListener(IPAddress.Loopback, Port);
                _listener.Start();

                _serverThread = new Thread(ListenLoop) { IsBackground = true, Name = "Revit2018Bridge_HTTP" };
                _serverThread.Start();

                WriteLog("Started Revit2018Bridge v" + BridgeVersion + " (token-auth enabled) on http://127.0.0.1:" + Port + "/");
                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                WriteLog("Startup error: " + ex.ToString());
                return Result.Succeeded;
            }
        }

        public Result OnShutdown(UIControlledApplication application)
        {
            _running = false;
            try { if (_listener != null) _listener.Stop(); } catch { }
            WriteLog("Stopped Revit2018Bridge v" + BridgeVersion + ".");
            return Result.Succeeded;
        }

        private void ListenLoop()
        {
            while (_running)
            {
                TcpClient client = null;
                try { client = _listener.AcceptTcpClient(); }
                catch { if (!_running) break; continue; }
                ThreadPool.QueueUserWorkItem(_ => HandleClient(client));
            }
        }

        private void HandleClient(TcpClient client)
        {
            var serializer = new JavaScriptSerializer { MaxJsonLength = 32 * 1024 * 1024 };
            using (client)
            {
                client.ReceiveTimeout = 20000;
                client.SendTimeout = 20000;
                using (var stream = client.GetStream())
                {
                    try
                    {
                        string method, route, body;
                        Dictionary<string, string> headers;
                        if (!ReadHttpRequest(stream, out method, out route, out headers, out body))
                        {
                            WriteHttpResponse(stream, 400, "{\"ok\":false,\"error\":\"Malformed HTTP request\"}");
                            return;
                        }

                        // Security Gate #1: Block cross-origin browser requests completely
                        if (headers.ContainsKey("origin") || string.Equals(method, "OPTIONS", StringComparison.OrdinalIgnoreCase))
                        {
                            WriteHttpResponse(stream, 403, "{\"ok\":false,\"error\":\"Cross-origin browser requests are blocked by Revit2018Bridge security gate.\"}");
                            return;
                        }

                        route = route.Split('?')[0].TrimEnd('/').ToLowerInvariant();
                        if (string.IsNullOrEmpty(route)) route = "/health";

                        if (route == "/ping")
                        {
                            WriteHttpResponse(stream, 200, serializer.Serialize(new Dictionary<string, object>
                            {
                                { "ok", true }, { "bridge", "Revit2018Bridge" }, { "version", BridgeVersion }, { "port", Port }, { "auth_required", true }
                            }));
                            return;
                        }

                        // Security Gate #2: Require matching local X-Bridge-Token
                        string reqToken;
                        headers.TryGetValue("x-bridge-token", out reqToken);
                        if (!string.IsNullOrEmpty(_authToken) && !ConstantTimeEquals(reqToken ?? "", _authToken))
                        {
                            WriteHttpResponse(stream, 401, "{\"ok\":false,\"error\":\"Unauthorized: missing or invalid X-Bridge-Token. Check %LOCALAPPDATA%\\\\Revit2018Bridge\\\\bridge.token or re-run install.bat.\"}");
                            return;
                        }

                        Dictionary<string, object> payload = new Dictionary<string, object>();
                        if (!string.IsNullOrWhiteSpace(body))
                        {
                            var parsed = serializer.DeserializeObject(body) as Dictionary<string, object>;
                            if (parsed != null) payload = parsed;
                        }

                        int timeoutMs = 120000;
                        if (payload.ContainsKey("timeout_ms") && payload["timeout_ms"] != null)
                        {
                            int t;
                            if (int.TryParse(payload["timeout_ms"].ToString(), out t) && t > 1000) timeoutMs = t;
                        }

                        var job = new BridgeJob { Route = route, Payload = payload };
                        _handler.EnqueueJob(job);
                        ExternalEventRequest req = _externalEvent.Raise();

                        if (req == ExternalEventRequest.Denied)
                        {
                            bool cancelled = job.Cancel();
                            if (cancelled)
                            {
                                _handler.RemoveCancelledJob(job);
                                job.DisposeIfCancelled();
                                WriteHttpResponse(stream, 503, serializer.Serialize(new Dictionary<string, object>
                                {
                                    { "ok", false },
                                    { "job_cancelled", true },
                                    { "may_have_executed", false },
                                    { "error", "Revit rejected ExternalEvent (busy or shutting down). Job cancelled and removed from queue before execution." }
                                }));
                            }
                            else
                            {
                                // A prior ExternalEvent cycle already dequeued and started executing this job!
                                job.ReleaseDone();
                                WriteHttpResponse(stream, 503, serializer.Serialize(new Dictionary<string, object>
                                {
                                    { "ok", false },
                                    { "job_cancelled", false },
                                    { "may_have_executed", true },
                                    { "error", "Revit returned ExternalEventRequest.Denied, but this job was already dequeued and started by a prior ExternalEvent cycle (side effects may have executed)." }
                                }));
                            }
                            return;
                        }

                        if (!job.Done.Wait(timeoutMs))
                        {
                            bool cancelled = job.Cancel();
                            if (cancelled)
                            {
                                _handler.RemoveCancelledJob(job);
                                job.DisposeIfCancelled();
                            }
                            else
                            {
                                job.ReleaseDone();
                            }
                            string msg = cancelled
                                ? "Timed out waiting for Revit main thread (job cancelled and removed from queue before execution)."
                                : "Timed out waiting for Revit main thread (job had already begun executing on main thread; side effects may commit).";
                            WriteHttpResponse(stream, 504, serializer.Serialize(new Dictionary<string, object>
                            {
                                { "ok", false },
                                { "error", msg },
                                { "job_cancelled", cancelled },
                                { "may_have_executed", !cancelled }
                            }));
                            return;
                        }

                        int code = job.StatusCode;
                        Dictionary<string, object> result = job.Result;
                        job.ReleaseDone();
                        WriteHttpResponse(stream, code, serializer.Serialize(result));
                    }
                    catch (Exception ex)
                    {
                        try
                        {
                            WriteHttpResponse(stream, 500, serializer.Serialize(new Dictionary<string, object>
                            {
                                { "ok", false }, { "error", ex.Message }, { "traceback", ex.ToString() }
                            }));
                        }
                        catch { }
                    }
                }
            }
        }

        private static bool ConstantTimeEquals(string a, string b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= (a[i] ^ b[i]);
            return diff == 0;
        }

        private bool ReadHttpRequest(NetworkStream stream, out string method, out string route, out Dictionary<string, string> headers, out string body)
        {
            method = "GET"; route = "/"; body = "";
            headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var ms = new MemoryStream();
            var buf = new byte[4096];
            int headerEnd = -1;
            while (headerEnd < 0)
            {
                int n = stream.Read(buf, 0, buf.Length);
                if (n <= 0) break;
                ms.Write(buf, 0, n);
                byte[] arr = ms.ToArray();
                headerEnd = FindHeaderEnd(arr);
                if (arr.Length > 64 * 1024 && headerEnd < 0) return false;
            }
            if (headerEnd < 0) return false;

            byte[] all = ms.ToArray();
            string headerText = Encoding.ASCII.GetString(all, 0, headerEnd);
            string[] lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length == 0) return false;
            string[] reqLine = lines[0].Split(' ');
            if (reqLine.Length < 2) return false;
            method = reqLine[0].Trim().ToUpperInvariant();
            route = reqLine[1];

            int contentLength = 0;
            for (int i = 1; i < lines.Length; i++)
            {
                int idx = lines[i].IndexOf(':');
                if (idx > 0)
                {
                    string hKey = lines[i].Substring(0, idx).Trim().ToLowerInvariant();
                    string hVal = lines[i].Substring(idx + 1).Trim();
                    headers[hKey] = hVal;
                    if (hKey == "content-length") int.TryParse(hVal, out contentLength);
                }
            }

            int bodyStart = headerEnd + 4;
            int alreadyHave = all.Length - bodyStart;
            if (contentLength > 0)
            {
                byte[] bodyBytes = new byte[contentLength];
                int copyLen = Math.Min(alreadyHave, contentLength);
                if (copyLen > 0) Buffer.BlockCopy(all, bodyStart, bodyBytes, 0, copyLen);
                int offset = copyLen;
                while (offset < contentLength)
                {
                    int n = stream.Read(bodyBytes, offset, contentLength - offset);
                    if (n <= 0) break;
                    offset += n;
                }
                body = Encoding.UTF8.GetString(bodyBytes, 0, offset);
            }
            return true;
        }

        private static int FindHeaderEnd(byte[] arr)
        {
            for (int i = 0; i <= arr.Length - 4; i++)
                if (arr[i] == 13 && arr[i + 1] == 10 && arr[i + 2] == 13 && arr[i + 3] == 10) return i;
            return -1;
        }

        private void WriteHttpResponse(NetworkStream stream, int statusCode, string json)
        {
            byte[] bodyBytes = Encoding.UTF8.GetBytes(json);
            string reason = statusCode == 200 ? "OK" : (statusCode == 401 ? "Unauthorized" : (statusCode == 403 ? "Forbidden" : (statusCode == 503 ? "Service Unavailable" : (statusCode == 504 ? "Gateway Timeout" : "Error"))));
            string header =
                "HTTP/1.1 " + statusCode + " " + reason + "\r\n" +
                "Content-Type: application/json; charset=utf-8\r\n" +
                "Content-Length: " + bodyBytes.Length + "\r\n" +
                "Connection: close\r\n\r\n";
            byte[] headerBytes = Encoding.ASCII.GetBytes(header);
            stream.Write(headerBytes, 0, headerBytes.Length);
            stream.Write(bodyBytes, 0, bodyBytes.Length);
            stream.Flush();
        }

        internal static void WriteLog(string msg)
        {
            try
            {
                string logDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Revit2018Bridge");
                Directory.CreateDirectory(logDir);
                File.AppendAllText(Path.Combine(logDir, "bridge.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + msg + Environment.NewLine,
                    Encoding.UTF8);
            }
            catch { }
        }
    }
}

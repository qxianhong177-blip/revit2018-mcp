using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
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
        private class DocBatchLedger
        {
            public List<string> Order = new List<string>();
            // batchId -> (elementId -> UniqueId) for crash-safe & SaveAs-safe verification
            public Dictionary<string, Dictionary<int, string>> Batches = new Dictionary<string, Dictionary<int, string>>(StringComparer.OrdinalIgnoreCase);
        }

        private static readonly object _batchLock = new object();
        private static int _batchSeq = 0;
        private static readonly Dictionary<string, DocBatchLedger> _memOnlyLedgers = new Dictionary<string, DocBatchLedger>(StringComparer.OrdinalIgnoreCase);
        private static List<string> _activeJobLedgerErrors = new List<string>();

        private static void ResetJobLedgerErrors()
        {
            lock (_batchLock) { _activeJobLedgerErrors = new List<string>(); }
        }

        private static void AddJobLedgerError(string msg)
        {
            if (string.IsNullOrWhiteSpace(msg)) return;
            lock (_batchLock) { _activeJobLedgerErrors.Add(msg); }
            try { BridgeApp.WriteLog("[LedgerError] " + msg); } catch { }
        }

        private static List<string> TakeJobLedgerErrors()
        {
            lock (_batchLock)
            {
                var copy = new List<string>(_activeJobLedgerErrors);
                _activeJobLedgerErrors.Clear();
                return copy;
            }
        }

        /// <summary>
        /// Collision-free, bijective percent-encoding for batch IDs so "a b", "a|b", "a_b" NEVER collide!
        /// </summary>
        private static string SanitizeBatchId(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string trimmed = raw.Trim();
            var sb = new StringBuilder(trimmed.Length + 8);
            for (int i = 0; i < trimmed.Length; i++)
            {
                char ch = trimmed[i];
                if (ch == '%' || ch == '|' || ch == ';' || ch == ':' || char.IsWhiteSpace(ch) || char.IsControl(ch))
                {
                    sb.AppendFormat(CultureInfo.InvariantCulture, "%{0:X2}", (int)ch);
                }
                else
                {
                    sb.Append(ch);
                }
            }
            return sb.ToString();
        }

        /// <summary>
        /// Document fingerprint combining ProjectInformation.UniqueId AND canonical file path hash
        /// so two copies of the same .rvt file NEVER share/collide ledgers!
        /// </summary>
        private static string GetDocFingerprint(Document doc)
        {
            if (doc == null) return "__null__";
            string piUid = "";
            try
            {
                if (doc.ProjectInformation != null && !string.IsNullOrEmpty(doc.ProjectInformation.UniqueId))
                    piUid = SanitizeFileName(doc.ProjectInformation.UniqueId);
            }
            catch { }

            string pathName = "";
            try { pathName = doc.PathName ?? ""; } catch { }
            if (!string.IsNullOrEmpty(piUid) && !string.IsNullOrEmpty(pathName))
            {
                string canon = RevitHelpers.TryGetCanonicalPath(pathName).ToLowerInvariant();
                string pathHash = ComputeSha256(canon).Substring(0, 16);
                return "pi_" + piUid + "_" + pathHash;
            }
            return "mem_" + doc.GetHashCode().ToString(CultureInfo.InvariantCulture) + "_" + (string.IsNullOrEmpty(piUid) ? SanitizeFileName(doc.Title ?? "doc") : piUid);
        }

        private static string GetDocShortTag(Document doc)
        {
            return ComputeSha256(GetDocFingerprint(doc)).Substring(0, 12);
        }

        private static string GetLedgerPath(string fingerprint)
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Revit2018Bridge", "batch_ledgers");
            return Path.Combine(dir, fingerprint + ".json");
        }

        private static bool IsPersistedFingerprint(string fp)
        {
            return !string.IsNullOrEmpty(fp) && fp.StartsWith("pi_", StringComparison.Ordinal);
        }

        private static Mutex AcquireLedgerMutex(string fp, out bool acquired)
        {
            acquired = false;
            string mutexName = @"Local\Revit2018Bridge_Ledger_" + ComputeSha256(fp).Substring(0, 24);
            var mtx = new Mutex(false, mutexName);
            try
            {
                acquired = mtx.WaitOne(5000);
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }
            catch
            {
                acquired = false;
            }
            return mtx;
        }

        /// <summary>
        /// Always re-reads from disk under cross-process mutex (zero stale cache lost updates).
        /// On corruption, quarantines the corrupt file to .corrupt_TIMESTAMP and records an explicit ledger error!
        /// </summary>
        private static DocBatchLedger ReadLedgerUnderMutex(string fp, out bool okRead)
        {
            okRead = true;
            if (!IsPersistedFingerprint(fp))
            {
                DocBatchLedger mem;
                if (!_memOnlyLedgers.TryGetValue(fp, out mem))
                {
                    mem = new DocBatchLedger();
                    _memOnlyLedgers[fp] = mem;
                }
                return mem;
            }

            var ledger = new DocBatchLedger();
            string path = GetLedgerPath(fp);
            if (!File.Exists(path)) return ledger;

            try
            {
                string raw = File.ReadAllText(path, Encoding.UTF8);
                var ser = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
                var root = ser.DeserializeObject(raw) as Dictionary<string, object>;
                if (root == null || !root.ContainsKey("order") || !root.ContainsKey("batches"))
                    throw new InvalidDataException("Batch ledger JSON is missing required 'order' or 'batches' fields.");

                if (root["order"] is IEnumerable && !(root["order"] is string))
                {
                    foreach (object o in (IEnumerable)root["order"])
                    {
                        string s = o == null ? "" : o.ToString();
                        if (!string.IsNullOrEmpty(s)) ledger.Order.Add(s);
                    }
                }
                else
                {
                    throw new InvalidDataException("Batch ledger 'order' field is not a JSON array.");
                }

                var bDict = root["batches"] as Dictionary<string, object>;
                if (bDict == null)
                    throw new InvalidDataException("Batch ledger 'batches' field is not a JSON object.");

                foreach (var kv in bDict)
                {
                    var inner = kv.Value as Dictionary<string, object>;
                    if (inner == null) continue;
                    var elemMap = new Dictionary<int, string>();
                    foreach (var ekv in inner)
                    {
                        int eid;
                        if (int.TryParse(ekv.Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out eid) && ekv.Value != null)
                            elemMap[eid] = ekv.Value.ToString();
                    }
                    if (elemMap.Count > 0) ledger.Batches[kv.Key] = elemMap;
                }
                return ledger;
            }
            catch (Exception ex)
            {
                okRead = false;
                string quarantine = path + ".corrupt_" + DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture);
                try { File.Copy(path, quarantine, true); } catch { quarantine = "(backup failed)"; }
                AddJobLedgerError(string.Format("Corrupt batch ledger '{0}' ({1}); preserved backup at '{2}' and refused to overwrite silently.", path, ex.Message, quarantine));
                return new DocBatchLedger();
            }
        }

        /// <summary>
        /// Atomic cross-process-safe write: size-capped JSON -> unique .tmp -> FileStream.Flush(true) (fsync) -> File.Replace!
        /// </summary>
        private static void WriteLedgerUnderMutex(string fp, DocBatchLedger ledger)
        {
            if (!IsPersistedFingerprint(fp)) return;
            string path = GetLedgerPath(fp);
            string tmp = null;
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                var ser = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
                string json = null;
                const int MaxLedgerBytes = 4 * 1024 * 1024;
                while (true)
                {
                    var batchesOut = new Dictionary<string, object>();
                    foreach (var kv in ledger.Batches)
                    {
                        var inner = new Dictionary<string, object>();
                        foreach (var ekv in kv.Value) inner[ekv.Key.ToString(CultureInfo.InvariantCulture)] = ekv.Value;
                        batchesOut[kv.Key] = inner;
                    }
                    var payload = new Dictionary<string, object>
                    {
                        { "fingerprint", fp },
                        { "order", ledger.Order },
                        { "batches", batchesOut }
                    };
                    json = ser.Serialize(payload);
                    if (Encoding.UTF8.GetByteCount(json) <= MaxLedgerBytes || ledger.Order.Count <= 1)
                        break;
                    string evicted = ledger.Order[0];
                    ledger.Order.RemoveAt(0);
                    ledger.Batches.Remove(evicted);
                }

                byte[] bytes = new UTF8Encoding(false).GetBytes(json);
                tmp = string.Format(CultureInfo.InvariantCulture, "{0}.{1}.{2}.tmp", path, Process.GetCurrentProcess().Id, Guid.NewGuid().ToString("N"));
                using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(true); // Win32 FlushFileBuffers (fsync) before atomic replace!
                }

                if (File.Exists(path))
                {
                    string bak = path + ".bak";
                    File.Replace(tmp, path, bak, true);
                }
                else
                {
                    File.Move(tmp, path);
                }
                tmp = null;
            }
            catch (Exception ex)
            {
                AddJobLedgerError(string.Format("Failed to persist batch ledger '{0}': {1}", path, ex.Message));
            }
            finally
            {
                if (!string.IsNullOrEmpty(tmp) && File.Exists(tmp))
                {
                    try { File.Delete(tmp); } catch { }
                }
            }
        }

        private static string MakeBatchId(Dictionary<string, object> payload, string prefix)
        {
            return MakeBatchId(null, payload, prefix);
        }

        private static string MakeBatchId(Document doc, Dictionary<string, object> payload, string prefix)
        {
            string userBatch = GetString(payload, "batch_id", null);
            string bid;
            if (!string.IsNullOrEmpty(userBatch))
            {
                bid = SanitizeBatchId(userBatch);
                if (string.IsNullOrEmpty(bid)) bid = prefix;
            }
            else
            {
                int seq;
                lock (_batchLock) { _batchSeq++; seq = _batchSeq; }
                bid = string.Format(CultureInfo.InvariantCulture, "{0}_{1:D3}_{2}", DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture), seq, prefix);
            }
            return bid;
        }

        private static void RecordCommittedBatch(Document doc, string batchId, IEnumerable<ElementId> ids)
        {
            if (doc == null || string.IsNullOrEmpty(batchId)) return;
            string fp = GetDocFingerprint(doc);
            var idUniquePairs = new List<KeyValuePair<int, string>>();
            if (ids != null)
            {
                foreach (ElementId id in ids)
                {
                    if (id == null || id == ElementId.InvalidElementId) continue;
                    Element el = doc.GetElement(id);
                    if (el != null && !string.IsNullOrEmpty(el.UniqueId))
                        idUniquePairs.Add(new KeyValuePair<int, string>(id.IntegerValue, el.UniqueId));
                }
            }
            lock (_batchLock)
            {
                bool acquired = false;
                using (Mutex mtx = IsPersistedFingerprint(fp) ? AcquireLedgerMutex(fp, out acquired) : null)
                {
                    if (IsPersistedFingerprint(fp) && !acquired)
                    {
                        AddJobLedgerError("Timed out acquiring cross-process mutex for batch ledger '" + fp + "'.");
                        return;
                    }
                    try
                    {
                        bool okRead;
                        DocBatchLedger ledger = ReadLedgerUnderMutex(fp, out okRead);
                        if (!okRead) return; // Refuse to overwrite a corrupt ledger!
                        if (!ledger.Order.Any(x => string.Equals(x, batchId, StringComparison.OrdinalIgnoreCase)))
                        {
                            ledger.Order.Add(batchId);
                            while (ledger.Order.Count > 256)
                            {
                                string evicted = ledger.Order[0];
                                ledger.Order.RemoveAt(0);
                                ledger.Batches.Remove(evicted);
                            }
                        }
                        if (idUniquePairs.Count > 0)
                        {
                            Dictionary<int, string> elemMap;
                            if (!ledger.Batches.TryGetValue(batchId, out elemMap))
                            {
                                elemMap = new Dictionary<int, string>();
                                ledger.Batches[batchId] = elemMap;
                            }
                            foreach (var pair in idUniquePairs) elemMap[pair.Key] = pair.Value;
                        }
                        WriteLedgerUnderMutex(fp, ledger);
                    }
                    finally
                    {
                        if (mtx != null && acquired) { try { mtx.ReleaseMutex(); } catch { } }
                    }
                }
            }
        }

        private static void ForgetBatch(Document doc, string batchId)
        {
            if (doc == null || string.IsNullOrEmpty(batchId)) return;
            string fp = GetDocFingerprint(doc);
            lock (_batchLock)
            {
                bool acquired = false;
                using (Mutex mtx = IsPersistedFingerprint(fp) ? AcquireLedgerMutex(fp, out acquired) : null)
                {
                    if (IsPersistedFingerprint(fp) && !acquired)
                    {
                        AddJobLedgerError("Timed out acquiring cross-process mutex to forget batch '" + batchId + "'.");
                        return;
                    }
                    try
                    {
                        bool okRead;
                        DocBatchLedger ledger = ReadLedgerUnderMutex(fp, out okRead);
                        if (!okRead) return;
                        ledger.Order.RemoveAll(x => string.Equals(x, batchId, StringComparison.OrdinalIgnoreCase));
                        ledger.Batches.Remove(batchId);
                        WriteLedgerUnderMutex(fp, ledger);
                    }
                    finally
                    {
                        if (mtx != null && acquired) { try { mtx.ReleaseMutex(); } catch { } }
                    }
                }
            }
        }

        private static Dictionary<string, List<Element>> CollectBatchesForDoc(Document doc)
        {
            var map = new Dictionary<string, List<Element>>(StringComparer.OrdinalIgnoreCase);
            var seenPerBatch = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
            Action<string, Element> addElem = (bid, el) =>
            {
                if (string.IsNullOrEmpty(bid) || el == null) return;
                HashSet<int> seen;
                if (!seenPerBatch.TryGetValue(bid, out seen))
                {
                    seen = new HashSet<int>();
                    seenPerBatch[bid] = seen;
                }
                if (!seen.Add(el.Id.IntegerValue)) return;
                List<Element> bucket;
                if (!map.TryGetValue(bid, out bucket))
                {
                    bucket = new List<Element>();
                    map[bid] = bucket;
                }
                bucket.Add(el);
            };

            // Only trust comment markers whose embedded document fingerprint matches THIS document (blocks foreign/copied-file deletions!)
            string curDocTag = GetDocShortTag(doc);
            foreach (Element el in new FilteredElementCollector(doc).WhereElementIsNotElementType())
            {
                Parameter p = el.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS);
                if (p == null) continue;
                string tag;
                string bid = ExtractMcpBatchId(p.AsString(), out tag);
                if (!string.IsNullOrEmpty(bid) && string.Equals(tag, curDocTag, StringComparison.OrdinalIgnoreCase))
                    addElem(bid, el);
            }

            // Merge disk-persisted, path+PI-fingerprinted ledger with strict UniqueId verification!
            string fp = GetDocFingerprint(doc);
            var snapshot = new List<KeyValuePair<string, List<KeyValuePair<int, string>>>>();
            lock (_batchLock)
            {
                bool acquired = false;
                using (Mutex mtx = IsPersistedFingerprint(fp) ? AcquireLedgerMutex(fp, out acquired) : null)
                {
                    if (IsPersistedFingerprint(fp) && !acquired)
                    {
                        AddJobLedgerError("Timed out acquiring cross-process mutex to read batch ledger '" + fp + "'.");
                    }
                    else
                    {
                        try
                        {
                            bool okRead;
                            DocBatchLedger ledger = ReadLedgerUnderMutex(fp, out okRead);
                            if (okRead)
                            {
                                foreach (var kv in ledger.Batches)
                                    snapshot.Add(new KeyValuePair<string, List<KeyValuePair<int, string>>>(kv.Key, kv.Value.ToList()));
                            }
                        }
                        finally
                        {
                            if (mtx != null && acquired) { try { mtx.ReleaseMutex(); } catch { } }
                        }
                    }
                }
            }
            foreach (var kv in snapshot)
            {
                foreach (var pair in kv.Value)
                {
                    Element el = doc.GetElement(new ElementId(pair.Key));
                    if (el != null && string.Equals(el.UniqueId, pair.Value, StringComparison.Ordinal))
                        addElem(kv.Key, el);
                }
            }
            return map;
        }

        private static string ExtractMcpBatchId(string comment, out string docTag)
        {
            docTag = null;
            if (string.IsNullOrEmpty(comment)) return null;
            // New fingerprinted marker format: MCP:<12-hex-tag>:<encoded_batch_id>
            Match m = Regex.Match(comment, @"(?:^|\|\s*)MCP:([0-9a-fA-F]{12}):([^\s|]+)");
            if (m.Success)
            {
                docTag = m.Groups[1].Value;
                return m.Groups[2].Value.Trim();
            }
            return null;
        }

        private static int TagBatch(Document doc, IEnumerable<ElementId> ids, string batchId)
        {
            if (doc == null || string.IsNullOrEmpty(batchId) || ids == null) return 0;
            string marker = "MCP:" + GetDocShortTag(doc) + ":" + batchId;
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
            object raw;
            if (payload == null || !payload.TryGetValue(key, out raw)) return list;
            if (raw == null)
                throw new ArgumentException(string.Format("Parameter '{0}' cannot be null; omit the key or pass a JSON array of objects.", key));
            if (raw is string || !(raw is IEnumerable))
                throw new ArgumentException(string.Format("Parameter '{0}' must be a JSON array of objects, got {1}.", key, raw.GetType().Name));
            int idx = 0;
            foreach (object item in (IEnumerable)raw)
            {
                var d = item as Dictionary<string, object>;
                if (d == null)
                    throw new ArgumentException(string.Format("Invalid item at {0}[{1}]: expected JSON object, got {2}.", key, idx, item == null ? "null" : item.GetType().Name));
                list.Add(d);
                idx++;
            }
            return list;
        }

        private static List<double[]> GetPoints2D(Dictionary<string, object> payload, string key)
        {
            var pts = new List<double[]>();
            object raw;
            if (payload == null || !payload.TryGetValue(key, out raw)) return pts;
            if (raw == null)
                throw new ArgumentException("Parameter '" + key + "' cannot be null; omit the key or pass an array of [x, y] pairs.");
            if (raw is string || !(raw is IEnumerable))
                throw new ArgumentException("Parameter '" + key + "' must be an array of [x, y] coordinate pairs.");
            var en = (IEnumerable)raw;
            int idx = 0;
            foreach (object item in en)
            {
                if (item == null || item is string || !(item is IEnumerable))
                    throw new ArgumentException(string.Format("Invalid coordinate entry at {0}[{1}]: expected [x, y] array.", key, idx));
                var vals = new List<double>();
                int cidx = 0;
                foreach (object v in (IEnumerable)item)
                {
                    double dv;
                    if (!RevitHelpers.TryParseFiniteDouble(v, out dv))
                        throw new ArgumentException(string.Format("Invalid non-finite coordinate at {0}[{1}][{2}]: '{3}'", key, idx, cidx, v == null ? "null" : v.ToString()));
                    vals.Add(dv);
                    cidx++;
                }
                if (vals.Count < 2)
                    throw new ArgumentException(string.Format("Coordinate at {0}[{1}] must have at least 2 finite numbers [x, y] (got {2}).", key, idx, vals.Count));
                pts.Add(new double[] { vals[0], vals[1] });
                idx++;
            }
            return pts;
        }

        private static double[] GetDoubleArray(Dictionary<string, object> payload, string key)
        {
            object raw;
            if (payload == null || !payload.TryGetValue(key, out raw)) return new double[0];
            if (raw == null)
                throw new ArgumentException("Parameter '" + key + "' cannot be null; omit the key or pass an array of finite numbers.");
            if (raw is string || !(raw is IEnumerable))
                throw new ArgumentException("Parameter '" + key + "' must be an array of finite numbers.");
            var vals = new List<double>();
            int idx = 0;
            foreach (object v in (IEnumerable)raw)
            {
                double dv;
                if (!RevitHelpers.TryParseFiniteDouble(v, out dv))
                    throw new ArgumentException(string.Format("Invalid non-finite number at {0}[{1}]: '{2}' (refusing to drop/shift array elements).", key, idx, v == null ? "null" : v.ToString()));
                vals.Add(dv);
                idx++;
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
            var map = CollectBatchesForDoc(doc);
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
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "No active document." } };
            string target = GetString(payload, "batch_id", "latest");
            bool dryRun = GetBool(payload, "dry_run", false);
            bool allowCritical = GetBool(payload, "allow_critical", false);
            bool forceBulk = GetBool(payload, "force", false);
            var rawMap = CollectBatchesForDoc(doc);
            var byBatch = new Dictionary<string, List<ElementId>>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in rawMap)
                byBatch[kv.Key] = kv.Value.Select(e => e.Id).ToList();
            if (byBatch.Count == 0)
                return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "No MCP-tagged batches exist in this document." } };

            if (string.Equals(target, "latest", StringComparison.OrdinalIgnoreCase))
            {
                string picked = null;
                string fp = GetDocFingerprint(doc);
                lock (_batchLock)
                {
                    bool acquired = false;
                    using (Mutex mtx = IsPersistedFingerprint(fp) ? AcquireLedgerMutex(fp, out acquired) : null)
                    {
                        if (!IsPersistedFingerprint(fp) || acquired)
                        {
                            try
                            {
                                bool okRead;
                                DocBatchLedger ledger = ReadLedgerUnderMutex(fp, out okRead);
                                if (okRead)
                                {
                                    for (int i = ledger.Order.Count - 1; i >= 0; i--)
                                    {
                                        if (byBatch.ContainsKey(ledger.Order[i]))
                                        {
                                            picked = ledger.Order[i];
                                            break;
                                        }
                                    }
                                }
                            }
                            finally
                            {
                                if (mtx != null && acquired) { try { mtx.ReleaseMutex(); } catch { } }
                            }
                        }
                    }
                }
                // Cross-restart / custom-name fallback: batch with highest monotonic Revit ElementId
                if (string.IsNullOrEmpty(picked))
                    picked = byBatch.OrderBy(kv => kv.Value.Max(id => id.IntegerValue)).Last().Key;
                target = picked;
            }
            else if (!byBatch.ContainsKey(target))
            {
                string normTarget = SanitizeBatchId(target);
                if (!string.IsNullOrEmpty(normTarget) && byBatch.ContainsKey(normTarget))
                    target = normTarget;
            }
            List<ElementId> toDelete;
            if (!byBatch.TryGetValue(target, out toDelete) || toDelete.Count == 0)
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "committed", false },
                    { "error", "Batch not found: " + target },
                    { "available_batches", byBatch.OrderBy(kv => kv.Value.Max(id => id.IntegerValue)).Select(kv => kv.Key).ToList() }
                };
            }

            var batchIdSet = new HashSet<int>(toDelete.Select(id => id.IntegerValue));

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

                // Simulate rollback cascade inside rolled-back tx so dry_run previews real cascaded criticals & failures!
                var dryTotalDeleted = new HashSet<int>();
                var dryCascadedCritical = new List<string>();
                var dryFailed = new List<string>();
                BridgeFailurePreprocessor preDry;
                using (var txDry = RevitHelpers.StartSafeTx(doc, "DryRun Rollback Cascade Preview", out preDry))
                {
                    foreach (ElementId id in toDelete)
                    {
                        if (doc.GetElement(id) == null) continue;
                        try
                        {
                            ICollection<ElementId> rem = doc.Delete(id);
                            if (rem != null && rem.Count > 0)
                            {
                                foreach (ElementId rid in rem) dryTotalDeleted.Add(rid.IntegerValue);
                            }
                            else dryFailed.Add("#" + id.IntegerValue + ": doc.Delete returned 0 elements in dry-run");
                        }
                        catch (Exception exD) { dryFailed.Add("#" + id.IntegerValue + ": " + exD.Message); }
                    }
                    txDry.RollBack();
                }
                foreach (int cid in dryTotalDeleted)
                {
                    if (batchIdSet.Contains(cid)) continue;
                    Element ce = doc.GetElement(new ElementId(cid));
                    if (ce != null && IsCriticalElement(ce))
                        dryCascadedCritical.Add(string.Format("#{0} ({1}: {2})", ce.Id.IntegerValue, ce.GetType().Name, ce.Name));
                }
                int dryCascadeCnt = Math.Max(0, dryTotalDeleted.Count - toDelete.Count);
                var dryBlockReasons = new List<string>();
                if (!allowCritical && dryCascadedCritical.Count > 0)
                    dryBlockReasons.Add("rollback cascades into critical elements outside batch (allow_critical=false)");
                if (!forceBulk && dryCascadeCnt > 0 && dryTotalDeleted.Count > 100)
                    dryBlockReasons.Add("rollback cascade total exceeds 100 elements (force=false)");
                if (dryFailed.Count > 0)
                    dryBlockReasons.Add("one or more batch elements failed to delete in dry-run");

                var dryRes = new Dictionary<string, object>
                {
                    { "ok", dryBlockReasons.Count == 0 },
                    { "dry_run", true },
                    { "committed", false },
                    { "target_batch", target },
                    { "would_delete_count", toDelete.Count },
                    { "would_delete_total_count", dryTotalDeleted.Count },
                    { "would_cascade_count", dryCascadeCnt },
                    { "would_cascade_ids", dryTotalDeleted.Where(x => !batchIdSet.Contains(x)).Take(50).ToList() },
                    { "would_cascade_critical", dryCascadedCritical },
                    { "dry_run_failed", dryFailed },
                    { "by_category", catCounts },
                    { "sample_ids", sampleIds },
                    { "hint", "预览模式未删除任何构件。确认无误后请传 dry_run=false 执行撤回。" }
                };
                if (dryBlockReasons.Count > 0) dryRes["would_block_reasons"] = dryBlockReasons;
                return dryRes;
            }

            // Snapshot critical elements BEFORE deleting so rollback NEVER silently cascade-deletes unrelated critical elements!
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
            var allDeleted = new HashSet<int>();
            var cascadedCritical = new List<string>();
            var failed = new List<string>();
            string abortReason = null;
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
                if (!allowCritical)
                {
                    foreach (int cid in allDeleted)
                    {
                        if (batchIdSet.Contains(cid)) continue;
                        string desc;
                        if (criticalSnapshot.TryGetValue(cid, out desc)) cascadedCritical.Add(desc);
                    }
                }
                int cascadeCnt = Math.Max(0, allDeleted.Count - toDelete.Count);
                if (!allowCritical && cascadedCritical.Count > 0)
                {
                    abortReason = string.Format("Safety guard: rollback of batch '{0}' cascaded into {1} critical element(s) outside the batch; rolled back cleanly. Preview with dry_run=true or pass allow_critical=true.", target, cascadedCritical.Count);
                    tx.RollBack();
                }
                else if (!forceBulk && cascadeCnt > 0 && allDeleted.Count > 100)
                {
                    abortReason = string.Format("Safety guard: rollback of batch '{0}' cascaded to {1} total elements (>100) without force=true; rolled back cleanly.", target, allDeleted.Count);
                    tx.RollBack();
                }
                else if (failed.Count > 0)
                {
                    abortReason = "One or more batch elements failed to delete; rolled back cleanly.";
                    tx.RollBack();
                }
                else
                {
                    doc.Regenerate();
                    txStatus = tx.Commit();
                }
            }
            bool committed = (txStatus == TransactionStatus.Committed);
            var snapshotCascaded = allDeleted.Where(x => !batchIdSet.Contains(x)).Take(50).ToList();
            var committedIds = committed ? allDeleted.ToList() : new List<int>();
            if (committed) ForgetBatch(doc, target);
            else allDeleted.Clear();
            var rbOut = new Dictionary<string, object>
            {
                { "ok", committed && pre.Errors.Count == 0 && failed.Count == 0 && cascadedCritical.Count == 0 && allDeleted.Count > 0 },
                { "committed", committed },
                { "tx_status", txStatus.ToString() },
                { "rolled_back_batch", target },
                { "deleted_count", allDeleted.Count },
                { "succeeded_ids", committedIds },
                { "cascaded_deleted_ids", committed ? snapshotCascaded : new List<int>() },
                { "cascaded_critical", cascadedCritical },
                { "failed", failed },
                { "warnings", pre.Warnings },
                { "failure_errors", pre.Errors }
            };
            if (!committed && snapshotCascaded.Count > 0) rbOut["would_cascade_ids"] = snapshotCascaded;
            if (!string.IsNullOrEmpty(abortReason)) rbOut["error"] = abortReason;
            return rbOut;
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
            string batchId = MakeBatchId(doc, payload, "lvgrid");
            var createdIds = new List<ElementId>();
            var lvOut = new List<object>();
            var gridOut = new List<object>();
            var gridsSkipped = new List<object>();
            var sideWarnings = new List<string>();

            var reqLevels = GetDictList(payload, "levels");
            var reqXGrids = GetDictList(payload, "x_grids");
            var reqYGrids = GetDictList(payload, "y_grids");
            double extMm = GetDouble(payload, "grid_extension_mm", 3000.0);
            bool cleanupDefault = GetBool(payload, "cleanup_default_levels", false);
            bool updateExistingLevels = GetBool(payload, "update_existing_levels", false);
            bool updateExistingGrids = GetBool(payload, "update_existing_grids", false);
            bool stretchExistingGrids = GetBool(payload, "stretch_existing_grids", false);
            bool stretchLevelDatums = GetBool(payload, "stretch_level_datums", false);
            bool createPlansForExisting = GetBool(payload, "create_plans_for_existing", false);
            bool deleteEmptyDefaultViews = GetBool(payload, "delete_empty_default_views", false);
            bool allowPartial = GetBool(payload, "allow_partial", false);
            var cleanedDefaults = new List<string>();
            var deletedDefaultViews = new List<string>();
            var skippedMismatches = new List<string>();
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
                    double? elevOpt = GetNullableDouble(item, "elevation_mm");
                    bool explicitCreatePlan = item.ContainsKey("create_plan");
                    bool createPlan = explicitCreatePlan ? GetBool(item, "create_plan", true) : true;
                    if (string.IsNullOrEmpty(name) || !elevOpt.HasValue)
                    {
                        skippedMismatches.Add("Invalid level entry (missing name or elevation_mm).");
                        continue;
                    }
                    double elevMm = elevOpt.Value;

                    Level lv = RevitHelpers.GetLevel(doc, name);
                    bool isNew = false;
                    double? prevElevMm = null;
                    bool updatedElev = false;
                    bool skippedElevUpdate = false;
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
                            if (updateExistingLevels)
                            {
                                lv.Elevation = RevitHelpers.MM(elevMm);
                                updatedElev = true;
                            }
                            else
                            {
                                skippedElevUpdate = true;
                                string msg = string.Format(CultureInfo.InvariantCulture,
                                    "Existing level '{0}' is at {1}mm (requested {2}mm); pass update_existing_levels=true to move or allow_partial=true to skip.",
                                    lv.Name, prevElevMm.Value, elevMm);
                                sideWarnings.Add(msg);
                                skippedMismatches.Add(msg);
                            }
                        }
                    }
                    // Auto-create FloorPlan for NEW levels, or for EXISTING levels ONLY when explicitly opted in!
                    bool shouldCreatePlan = createPlan && (isNew || explicitCreatePlan || createPlansForExisting);
                    if (shouldCreatePlan)
                    {
                        bool hasPlan = new FilteredElementCollector(doc).OfClass(typeof(ViewPlan)).Cast<ViewPlan>()
                            .Any(v => !v.IsTemplate && v.ViewType == ViewType.FloorPlan && v.GenLevel != null && v.GenLevel.Id == lv.Id);
                        if (!hasPlan)
                        {
                            if (fpVft == null)
                            {
                                skippedMismatches.Add("Cannot create FloorPlan for level '" + lv.Name + "': no FloorPlan ViewFamilyType found in document.");
                            }
                            else
                            {
                                try
                                {
                                    ViewPlan vp = ViewPlan.Create(doc, fpVft.Id, lv.Id);
                                    if (vp == null)
                                    {
                                        skippedMismatches.Add("ViewPlan.Create returned null for level '" + lv.Name + "'.");
                                    }
                                    else
                                    {
                                        try { vp.Name = name; }
                                        catch (Exception exNm) { sideWarnings.Add("Created FloorPlan for '" + lv.Name + "' but could not rename to '" + name + "': " + exNm.Message); }
                                        createdIds.Add(vp.Id);
                                    }
                                }
                                catch (Exception exPlan)
                                {
                                    skippedMismatches.Add("Failed to create FloorPlan for level '" + lv.Name + "': " + exPlan.Message);
                                }
                            }
                        }
                    }
                    var lvEntry = new Dictionary<string, object>
                    {
                        { "id", lv.Id.IntegerValue },
                        { "name", lv.Name },
                        { "elevation_mm", Math.Round(RevitHelpers.ToMM(lv.Elevation), 2) },
                        { "created", isNew }
                    };
                    if (updatedElev) { lvEntry["updated_elevation"] = true; lvEntry["previous_elevation_mm"] = prevElevMm; }
                    if (skippedElevUpdate) { lvEntry["skipped_elevation_update"] = true; lvEntry["requested_elevation_mm"] = elevMm; }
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
                    double? xOpt = GetNullableDouble(gx, "x_mm");
                    if (string.IsNullOrEmpty(gname) || !xOpt.HasValue)
                    {
                        skippedMismatches.Add("Invalid x_grid entry (missing name or x_mm).");
                        continue;
                    }
                    double xMm = xOpt.Value;
                    Grid exG;
                    if (existingGrids.TryGetValue(gname, out exG))
                    {
                        double exPosMm = exG.Curve != null ? Math.Round(RevitHelpers.ToMM(exG.Curve.GetEndPoint(0).X), 2) : 0.0;
                        double deltaMm = xMm - exPosMm;
                        if (updateExistingGrids && Math.Abs(deltaMm) > 0.5)
                        {
                            ElementTransformUtils.MoveElement(doc, exG.Id, new XYZ(RevitHelpers.MM(deltaMm), 0, 0));
                            gridOut.Add(new Dictionary<string, object> { { "id", exG.Id.IntegerValue }, { "name", exG.Name }, { "axis", "X" }, { "pos_mm", xMm }, { "updated", true }, { "previous_pos_mm", exPosMm } });
                        }
                        else
                        {
                            gridsSkipped.Add(new Dictionary<string, object> { { "id", exG.Id.IntegerValue }, { "name", exG.Name }, { "axis", "X" }, { "existing_pos_mm", exPosMm }, { "requested_pos_mm", xMm }, { "reason", Math.Abs(deltaMm) > 0.5 ? "already_exists_different_pos (pass update_existing_grids=true to move)" : "already_exists_same_pos" } });
                            if (Math.Abs(deltaMm) > 0.5)
                            {
                                string msg = string.Format(CultureInfo.InvariantCulture, "Existing X grid '{0}' is at {1}mm (requested {2}mm); pass update_existing_grids=true to move or allow_partial=true to skip.", exG.Name, exPosMm, xMm);
                                sideWarnings.Add(msg);
                                skippedMismatches.Add(msg);
                            }
                        }
                        continue;
                    }
                    Grid g = Grid.Create(doc, Line.CreateBound(RevitHelpers.PT(xMm, minY - extMm, 0), RevitHelpers.PT(xMm, maxY + extMm, 0)));
                    g.Name = gname;
                    createdIds.Add(g.Id);
                    createdGridIds.Add(g.Id.IntegerValue);
                    gridOut.Add(new Dictionary<string, object> { { "id", g.Id.IntegerValue }, { "name", g.Name }, { "axis", "X" }, { "pos_mm", xMm }, { "created", true } });
                }
                foreach (var gy in reqYGrids)
                {
                    string gname = GetString(gy, "name", null);
                    double? yOpt = GetNullableDouble(gy, "y_mm");
                    if (string.IsNullOrEmpty(gname) || !yOpt.HasValue)
                    {
                        skippedMismatches.Add("Invalid y_grid entry (missing name or y_mm).");
                        continue;
                    }
                    double yMm = yOpt.Value;
                    Grid exG;
                    if (existingGrids.TryGetValue(gname, out exG))
                    {
                        double exPosMm = exG.Curve != null ? Math.Round(RevitHelpers.ToMM(exG.Curve.GetEndPoint(0).Y), 2) : 0.0;
                        double deltaMm = yMm - exPosMm;
                        if (updateExistingGrids && Math.Abs(deltaMm) > 0.5)
                        {
                            ElementTransformUtils.MoveElement(doc, exG.Id, new XYZ(0, RevitHelpers.MM(deltaMm), 0));
                            gridOut.Add(new Dictionary<string, object> { { "id", exG.Id.IntegerValue }, { "name", exG.Name }, { "axis", "Y" }, { "pos_mm", yMm }, { "updated", true }, { "previous_pos_mm", exPosMm } });
                        }
                        else
                        {
                            gridsSkipped.Add(new Dictionary<string, object> { { "id", exG.Id.IntegerValue }, { "name", exG.Name }, { "axis", "Y" }, { "existing_pos_mm", exPosMm }, { "requested_pos_mm", yMm }, { "reason", Math.Abs(deltaMm) > 0.5 ? "already_exists_different_pos (pass update_existing_grids=true to move)" : "already_exists_same_pos" } });
                            if (Math.Abs(deltaMm) > 0.5)
                            {
                                string msg = string.Format(CultureInfo.InvariantCulture, "Existing Y grid '{0}' is at {1}mm (requested {2}mm); pass update_existing_grids=true to move or allow_partial=true to skip.", exG.Name, exPosMm, yMm);
                                sideWarnings.Add(msg);
                                skippedMismatches.Add(msg);
                            }
                        }
                        continue;
                    }
                    Grid g = Grid.Create(doc, Line.CreateBound(RevitHelpers.PT(minX - extMm, yMm, 0), RevitHelpers.PT(maxX + extMm, yMm, 0)));
                    g.Name = gname;
                    createdIds.Add(g.Id);
                    createdGridIds.Add(g.Id.IntegerValue);
                    gridOut.Add(new Dictionary<string, object> { { "id", g.Id.IntegerValue }, { "name", g.Name }, { "axis", "Y" }, { "pos_mm", yMm }, { "created", true } });
                }

                if (skippedMismatches.Count > 0 && !allowPartial)
                {
                    tx.RollBack();
                }
                else
                {
                    // Auto-stretch Grids vertically: always stretch newly created grids; stretch existing grids ONLY with stretch_existing_grids=true!
                    var allDocLevels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().ToList();
                    if (allDocLevels.Count > 0 && (createdGridIds.Count > 0 || stretchExistingGrids))
                    {
                        double minElevFt = allDocLevels.Min(l => l.Elevation) - RevitHelpers.MM(3000.0);
                        double maxElevFt = allDocLevels.Max(l => l.Elevation) + RevitHelpers.MM(5000.0);
                        if (maxElevFt > minElevFt + RevitHelpers.MM(500.0))
                        {
                            foreach (Grid g in new FilteredElementCollector(doc).OfClass(typeof(Grid)).Cast<Grid>())
                            {
                                if (!stretchExistingGrids && !createdGridIds.Contains(g.Id.IntegerValue)) continue;
                                try { g.SetVerticalExtents(minElevFt, maxElevFt); } catch { }
                            }
                        }
                    }

                    // Opt-in only: stretch Level datum curves in existing Elevations/Sections ONLY when stretch_level_datums=true!
                    if (stretchLevelDatums && (reqXGrids.Count > 0 || reqYGrids.Count > 0))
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
            }

            bool committed = (txStatus == TransactionStatus.Committed);
            if (committed && createdIds.Count > 0) RecordCommittedBatch(doc, batchId, createdIds);

            var cleanErrors = new List<string>();
            bool cleanupRan = false;
            TransactionStatus cleanTxStatus = TransactionStatus.Uninitialized;
            if (committed && cleanupDefault && reqLevelNames.Count > 0)
            {
                cleanupRan = true;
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
                var viewSnapshot = new Dictionary<int, string>();
                foreach (View vSnap in new FilteredElementCollector(doc).OfClass(typeof(View)).Cast<View>())
                    viewSnapshot[vSnap.Id.IntegerValue] = vSnap.ViewType + ": " + vSnap.Name;

                using (var txClean = RevitHelpers.StartSafeTx(doc, "Cleanup Default Template Levels", out cleanPre))
                {
                    // Collect ALL level references (including ViewSchedule SCHEDULE_LEVEL_PARAM — NO early 'continue' on Views!)
                    var usedLevelIds = new HashSet<int>();
                    var protectedOnlyByEmptyDefaultView = new HashSet<int>();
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
                            if (vEl.GenLevel != null)
                            {
                                bool isEmptyDefaultPlanCandidate = defaultNames.Contains(vEl.Name)
                                    && (vEl.ViewType == ViewType.FloorPlan || vEl.ViewType == ViewType.CeilingPlan || vEl.ViewType == ViewType.EngineeringPlan)
                                    && !viewsOnSheets.Contains(vEl.Id.IntegerValue)
                                    && !(uidoc != null && uidoc.ActiveView != null && uidoc.ActiveView.Id == vEl.Id)
                                    && (vEl.ViewTemplateId == null || vEl.ViewTemplateId == ElementId.InvalidElementId)
                                    && (vEl.GetPrimaryViewId() == null || vEl.GetPrimaryViewId() == ElementId.InvalidElementId)
                                    && (vEl.GetDependentViewIds() == null || vEl.GetDependentViewIds().Count == 0);
                                if (isEmptyDefaultPlanCandidate)
                                {
                                    try
                                    {
                                        var viewContentFilter = new ElementMulticategoryFilter(new BuiltInCategory[]
                                        {
                                            BuiltInCategory.OST_Dimensions, BuiltInCategory.OST_TextNotes, BuiltInCategory.OST_Lines,
                                            BuiltInCategory.OST_DetailComponents, BuiltInCategory.OST_DoorTags, BuiltInCategory.OST_WindowTags,
                                            BuiltInCategory.OST_RoomTags, BuiltInCategory.OST_ImportObjectStyles
                                        });
                                        if (new FilteredElementCollector(doc, vEl.Id).WherePasses(viewContentFilter).GetElementCount() > 0)
                                            isEmptyDefaultPlanCandidate = false;
                                    }
                                    catch { isEmptyDefaultPlanCandidate = false; }
                                }
                                // Protect ALL views' GenLevel by default; only allow cascade-deleting truly empty default plans with explicit opt-in!
                                if (!isEmptyDefaultPlanCandidate || !deleteEmptyDefaultViews)
                                {
                                    usedLevelIds.Add(vEl.GenLevel.Id.IntegerValue);
                                    if (isEmptyDefaultPlanCandidate && !deleteEmptyDefaultViews)
                                        protectedOnlyByEmptyDefaultView.Add(vEl.GenLevel.Id.IntegerValue);
                                }
                            }
                            // Fall through to scan lvRefParams on Views too (captures ViewSchedule SCHEDULE_LEVEL_PARAM!)
                        }
                        else if (el.LevelId != null && el.LevelId.IntegerValue > 0)
                        {
                            usedLevelIds.Add(el.LevelId.IntegerValue);
                        }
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
                        if (defaultNames.Contains(dlv.Name) && !reqLevelNames.Contains(dlv.Name))
                        {
                            if (usedLevelIds.Contains(dlv.Id.IntegerValue))
                            {
                                if (protectedOnlyByEmptyDefaultView.Contains(dlv.Id.IntegerValue))
                                    sideWarnings.Add("Preserved default level '" + dlv.Name + "' because empty default plan view(s) reference its GenLevel (pass delete_empty_default_views=true to also delete empty default plan views).");
                                continue;
                            }
                            string dname = dlv.Name;
                            ElementId did = dlv.Id;
                            try
                            {
                                ICollection<ElementId> delRes = doc.Delete(did);
                                if (delRes != null && delRes.Count > 0)
                                {
                                    pendingClean.Add(Tuple.Create(did, dname));
                                    foreach (ElementId rid in delRes)
                                    {
                                        string vdesc;
                                        if (viewSnapshot.TryGetValue(rid.IntegerValue, out vdesc)) deletedDefaultViews.Add(vdesc);
                                    }
                                }
                                else cleanErrors.Add("Failed to delete unused default level '" + dname + "' (0 elements removed).");
                            }
                            catch (Exception exClean)
                            {
                                cleanErrors.Add("Failed to delete default level '" + dname + "': " + exClean.Message);
                            }
                        }
                    }
                    doc.Regenerate();
                    cleanTxStatus = txClean.Commit();
                }
                sideWarnings.AddRange(cleanPre.Warnings);
                cleanErrors.AddRange(cleanPre.Errors);
                if (cleanTxStatus != TransactionStatus.Committed)
                {
                    deletedDefaultViews.Clear();
                    cleanErrors.Add("Cleanup default levels transaction failed: " + cleanTxStatus);
                }
                else
                {
                    foreach (var pc in pendingClean)
                    {
                        if (doc.GetElement(pc.Item1) == null) cleanedDefaults.Add(pc.Item2);
                        else cleanErrors.Add("Default level '" + pc.Item2 + "' still exists after cleanup commit.");
                    }
                }
            }

            var allWarns = new List<string>(pre.Warnings);
            allWarns.AddRange(sideWarnings);
            var allErrors = new List<string>(pre.Errors);
            allErrors.AddRange(cleanErrors);
            bool cleanOk = !cleanupRan || (cleanTxStatus == TransactionStatus.Committed && cleanErrors.Count == 0);
            bool mismatchOk = allowPartial || skippedMismatches.Count == 0;

            var aliveCreatedLvGrids = committed ? createdIds.Where(id => doc.GetElement(id) != null).Select(id => id.IntegerValue).ToList() : new List<int>();
            var lvGridRes = new Dictionary<string, object>
            {
                { "ok", committed && cleanOk && mismatchOk && allErrors.Count == 0 },
                { "committed", committed },
                { "tx_status", txStatus.ToString() },
                { "batch_id", batchId },
                { "succeeded_ids", aliveCreatedLvGrids },
                { "levels", committed ? lvOut : new List<object>() },
                { "cleaned_default_levels", cleanedDefaults },
                { "deleted_default_views", deletedDefaultViews },
                { "grids_created", committed ? gridOut : new List<object>() },
                { "grids_skipped", gridsSkipped },
                { "skipped_mismatches", skippedMismatches },
                { "warnings", allWarns },
                { "failure_errors", allErrors }
            };
            if (!committed && skippedMismatches.Count > 0)
                lvGridRes["error"] = "Existing level/grid positions differed from requested values and transaction was rolled back (pass update_existing_levels=true / update_existing_grids=true or allow_partial=true).";
            return lvGridRes;
        }

        private Dictionary<string, object> HandleCreateWalls(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };
            var specs = GetDictList(payload, "walls");
            if (specs.Count == 0) return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "walls array is empty." } };

            string batchId = MakeBatchId(doc, payload, "walls");
            string defBaseLv = GetString(payload, "base_level", "F1");
            string defTopLv = GetString(payload, "top_level", null);
            string defWallType = GetString(payload, "wall_type", null);
            double defHeightMm = GetDouble(payload, "height_mm", 3600.0);
            string defLocLine = GetString(payload, "location_line", "WallCenterline");
            bool allowPartial = GetBool(payload, "allow_partial", false);

            var allWallTypes = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>()
                .Where(wt => wt.Kind == WallKind.Basic || wt.Kind == WallKind.Curtain).ToList();
            WallType fallbackWt = allWallTypes.FirstOrDefault(wt => wt.Kind == WallKind.Basic) ?? allWallTypes.FirstOrDefault();
            if (fallbackWt == null) return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "No Basic or Curtain WallType found." } };

            var createdIds = new List<ElementId>();
            var createdInfo = new List<object>();
            var skippedWalls = new List<object>();

            BridgeFailurePreprocessor pre;
            TransactionStatus txStatus = TransactionStatus.Uninitialized;
            string preErr = null;
            List<string> availTypes = null;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Create Walls Batch", out pre))
            {
                for (int wIdx = 0; wIdx < specs.Count; wIdx++)
                {
                    var w = specs[wIdx];
                    double[] p0 = GetDoubleArray(w, "p0");
                    double[] p1 = GetDoubleArray(w, "p1");
                    double[] mid = GetDoubleArray(w, "mid");
                    if (p0.Length < 2 || p1.Length < 2)
                    {
                        skippedWalls.Add(new Dictionary<string, object> { { "index", wIdx }, { "reason", "Missing p0 or p1 [x, y] coordinates." } });
                        continue;
                    }

                    string baseLvName = GetString(w, "base_level", defBaseLv);
                    string topLvName = GetString(w, "top_level", defTopLv);
                    string wtName = GetString(w, "wall_type", defWallType);
                    double hMm = GetDouble(w, "height_mm", defHeightMm);
                    double baseOffMm = GetDouble(w, "base_offset_mm", 0.0);
                    bool flip = GetBool(w, "flip", false);
                    bool structural = GetBool(w, "structural", false);
                    string locLine = GetString(w, "location_line", defLocLine);

                    Level lvBase = RevitHelpers.GetLevel(doc, baseLvName);
                    if (lvBase == null) { preErr = "Base level not found: " + baseLvName; tx.RollBack(); break; }
                    Level lvTop = !string.IsNullOrEmpty(topLvName) ? RevitHelpers.GetLevel(doc, topLvName) : null;
                    if (!string.IsNullOrEmpty(topLvName) && lvTop == null) { preErr = "Top level not found: " + topLvName; tx.RollBack(); break; }
                    if (lvTop != null) hMm = Math.Max(100.0, (lvTop.Elevation - lvBase.Elevation) * 304.8 - baseOffMm);

                    WallType wt;
                    if (!string.IsNullOrEmpty(wtName))
                    {
                        wt = allWallTypes.FirstOrDefault(x => string.Equals(x.Name, wtName, StringComparison.OrdinalIgnoreCase));
                        if (wt == null)
                        {
                            preErr = "WallType not found (exact match required): " + wtName;
                            availTypes = allWallTypes.Select(x => x.Name).ToList();
                            tx.RollBack();
                            break;
                        }
                    }
                    else
                    {
                        wt = fallbackWt;
                    }

                    Curve curve;
                    XYZ pt0 = RevitHelpers.PT(p0[0], p0[1], 0);
                    XYZ pt1 = RevitHelpers.PT(p1[0], p1[1], 0);
                    if (pt0.DistanceTo(pt1) < RevitHelpers.MM(10.0))
                    {
                        skippedWalls.Add(new Dictionary<string, object> { { "index", wIdx }, { "reason", "Wall length < 10mm (p0 and p1 too close)." } });
                        continue;
                    }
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
                    WallLocationLine wll;
                    if (string.Equals(locLine, "WallCenterline", StringComparison.OrdinalIgnoreCase)) wll = WallLocationLine.WallCenterline;
                    else if (string.Equals(locLine, "CoreCenterline", StringComparison.OrdinalIgnoreCase)) wll = WallLocationLine.CoreCenterline;
                    else if (string.Equals(locLine, "FinishFaceExterior", StringComparison.OrdinalIgnoreCase)) wll = WallLocationLine.FinishFaceExterior;
                    else if (string.Equals(locLine, "FinishFaceInterior", StringComparison.OrdinalIgnoreCase)) wll = WallLocationLine.FinishFaceInterior;
                    else
                    {
                        preErr = "Unsupported wall location_line '" + locLine + "'. Allowed: WallCenterline, CoreCenterline, FinishFaceExterior, FinishFaceInterior.";
                        tx.RollBack();
                        break;
                    }
                    Parameter locP = wall.get_Parameter(BuiltInParameter.WALL_KEY_REF_PARAM);
                    if (locP != null && !locP.IsReadOnly)
                    {
                        locP.Set((int)wll);
                    }
                    createdIds.Add(wall.Id);
                    createdInfo.Add(new Dictionary<string, object> { { "id", wall.Id.IntegerValue }, { "wall_type", wt.Name }, { "base_level", lvBase.Name } });
                }

                if (string.IsNullOrEmpty(preErr))
                {
                    if ((skippedWalls.Count > 0 && !allowPartial) || createdIds.Count == 0)
                    {
                        preErr = skippedWalls.Count > 0
                            ? string.Format("Rolled back wall batch because {0} wall spec(s) were invalid/too short (pass allow_partial=true to skip invalid specs).", skippedWalls.Count)
                            : "No valid walls created.";
                        tx.RollBack();
                    }
                    else
                    {
                        TagBatch(doc, createdIds, batchId);
                        doc.Regenerate();
                        txStatus = tx.Commit();
                    }
                }
            }

            if (!string.IsNullOrEmpty(preErr))
            {
                var errRes = new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", preErr }, { "skipped_walls", skippedWalls } };
                if (availTypes != null) errRes["available_wall_types"] = availTypes;
                return errRes;
            }

            bool committed = (txStatus == TransactionStatus.Committed);
            var aliveIds = committed ? createdIds.Where(id => doc.GetElement(id) != null).ToList() : new List<ElementId>();
            if (committed && aliveIds.Count > 0) RecordCommittedBatch(doc, batchId, aliveIds);
            var aliveIntIds = aliveIds.Select(x => x.IntegerValue).ToList();

            return new Dictionary<string, object>
            {
                { "ok", committed && pre.Errors.Count == 0 && aliveIds.Count > 0 && (allowPartial || skippedWalls.Count == 0) },
                { "committed", committed },
                { "tx_status", txStatus.ToString() },
                { "batch_id", batchId },
                { "created_count", aliveIds.Count },
                { "created_ids", aliveIntIds },
                { "succeeded_ids", aliveIntIds },
                { "skipped_walls", skippedWalls },
                { "walls", committed ? createdInfo : new List<object>() },
                { "warnings", pre.Warnings },
                { "failure_errors", pre.Errors }
            };
        }

        private Dictionary<string, object> HandleCreateFloor(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };
            var pts = GetPoints2D(payload, "points_mm");
            if (pts.Count < 3) return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "points_mm requires at least 3 finite [x,y] vertices." } };

            string batchId = MakeBatchId(doc, payload, "floor");
            int replaceFloorId = GetInt(payload, "replace_floor_id", -1);
            Floor oldFloor = replaceFloorId > 0 ? doc.GetElement(new ElementId(replaceFloorId)) as Floor : null;
            if (replaceFloorId > 0 && oldFloor == null)
                return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "replace_floor_id not found: " + replaceFloorId } };

            string lvName = GetString(payload, "level", null);
            string ftName = GetString(payload, "floor_type", null);
            double? offsetOpt = GetNullableDouble(payload, "offset_mm");
            double? thicknessOpt = GetNullableDouble(payload, "thickness_mm");
            if (thicknessOpt.HasValue && thicknessOpt.Value <= 10.0)
                return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", string.Format(CultureInfo.InvariantCulture, "thickness_mm must be a finite number > 10mm (received {0}).", thicknessOpt.Value) } };
            bool structural = GetBool(payload, "structural", false);

            Level lv = !string.IsNullOrEmpty(lvName) ? RevitHelpers.GetLevel(doc, lvName)
                : (oldFloor != null ? doc.GetElement(oldFloor.LevelId) as Level : RevitHelpers.GetLevel(doc, "1F") ?? RevitHelpers.GetLevel(doc, "F1"));
            if (lv == null) return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "Level not found: " + (lvName ?? "1F/F1") } };

            var allDocFt = new FilteredElementCollector(doc).OfClass(typeof(FloorType)).Cast<FloorType>().ToList();
            var allFt = allDocFt.Where(f => !f.IsFoundationSlab && f.GetCompoundStructure() != null).ToList();
            if (allFt.Count == 0)
                return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "No valid FloorType with CompoundStructure found in document." } };

            FloorType ft = null;
            if (!string.IsNullOrEmpty(ftName))
            {
                ft = allFt.FirstOrDefault(x => string.Equals(x.Name, ftName, StringComparison.OrdinalIgnoreCase));
                if (ft == null)
                {
                    var suggestions = allFt.Where(x => x.Name.IndexOf(ftName, StringComparison.OrdinalIgnoreCase) >= 0).Select(x => x.Name).ToList();
                    var miss = new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "committed", false },
                        { "error", "FloorType not found (exact match required): " + ftName },
                        { "available_floor_types", allFt.Select(x => x.Name).ToList() }
                    };
                    if (suggestions.Count > 0) miss["suggestions"] = suggestions;
                    return miss;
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
                // Native thickness_mm via CompoundStructure: scan ALL FloorTypes (incl. foundation slabs) to prevent name collision!
                if (thicknessOpt.HasValue)
                {
                    double curWidthMm = RevitHelpers.ToMM(ft.GetCompoundStructure().GetWidth());
                    if (Math.Abs(curWidthMm - thicknessOpt.Value) > 0.5)
                    {
                        string baseStem = !string.IsNullOrEmpty(ftName) ? ft.Name : "楼板";
                        baseStem = Regex.Replace(baseStem, @"_\d+(?:\.\d+)?mm$", "", RegexOptions.IgnoreCase);
                        string wantName = string.Format(CultureInfo.InvariantCulture, "{0}_{1:0.##}mm", baseStem, thicknessOpt.Value);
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
                            while (allDocFt.Any(x => string.Equals(x.Name, uniqueName, StringComparison.OrdinalIgnoreCase)))
                            {
                                uniqueName = wantName + "_" + sfx;
                                sfx++;
                            }
                            FloorType dup = ft.Duplicate(uniqueName) as FloorType;
                            if (dup == null || !RevitHelpers.SetFloorTypeThicknessMM(dup, thicknessOpt.Value))
                            {
                                thickErr = "Failed to set CompoundStructure thickness_mm=" + thicknessOpt.Value.ToString(CultureInfo.InvariantCulture) + " on duplicated FloorType '" + uniqueName + "'.";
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

                    // Optional inline openings_mm: cut stairwell / shaft openings in the same atomic transaction (strictly validate all coordinates!)
                    if (payload.ContainsKey("openings_mm"))
                    {
                        object rawOpenings = payload["openings_mm"];
                        if (rawOpenings == null || !(rawOpenings is IEnumerable) || rawOpenings is string)
                            throw new ArgumentException("openings_mm must be an array of {min_x_mm,max_x_mm,min_y_mm,max_y_mm} or [[x,y],...] polygons.");
                        double zMm = RevitHelpers.ToMM(lv.Elevation) + offsetMm;
                        int oIdx = 0;
                        foreach (object oItem in (IEnumerable)rawOpenings)
                        {
                            var oPts = new List<double[]>();
                            var oDict = oItem as Dictionary<string, object>;
                            if (oDict != null)
                            {
                                double x0 = GetDouble(oDict, "min_x_mm", double.NaN), x1 = GetDouble(oDict, "max_x_mm", double.NaN);
                                double y0 = GetDouble(oDict, "min_y_mm", double.NaN), y1 = GetDouble(oDict, "max_y_mm", double.NaN);
                                if (double.IsNaN(x0) || double.IsNaN(x1) || double.IsNaN(y0) || double.IsNaN(y1) || x1 <= x0 + 50 || y1 <= y0 + 50)
                                    throw new ArgumentException(string.Format(CultureInfo.InvariantCulture,
                                        "openings_mm[{0}] invalid rectangle bounds (require max > min + 50mm).", oIdx));
                                oPts.Add(new double[] { x0, y0 });
                                oPts.Add(new double[] { x1, y0 });
                                oPts.Add(new double[] { x1, y1 });
                                oPts.Add(new double[] { x0, y1 });
                            }
                            else if (oItem is IEnumerable && !(oItem is string))
                            {
                                int pIdx = 0;
                                foreach (object ptObj in (IEnumerable)oItem)
                                {
                                    var arr = ptObj as IEnumerable;
                                    if (arr == null || ptObj is string)
                                        throw new ArgumentException(string.Format(CultureInfo.InvariantCulture,
                                            "openings_mm[{0}][{1}] must be a [x, y] coordinate pair.", oIdx, pIdx));
                                    var vals = new List<double>();
                                    foreach (object v in arr)
                                    {
                                        double dv;
                                        if (!RevitHelpers.TryParseFiniteDouble(v, out dv))
                                            throw new ArgumentException(string.Format(CultureInfo.InvariantCulture,
                                                "openings_mm[{0}][{1}] contains non-finite/non-numeric coordinate '{2}'.", oIdx, pIdx, v ?? "null"));
                                        vals.Add(dv);
                                    }
                                    if (vals.Count < 2)
                                        throw new ArgumentException(string.Format(CultureInfo.InvariantCulture,
                                            "openings_mm[{0}][{1}] must contain at least 2 finite coordinates [x, y].", oIdx, pIdx));
                                    oPts.Add(new double[] { vals[0], vals[1] });
                                    pIdx++;
                                }
                                if (oPts.Count < 3)
                                    throw new ArgumentException(string.Format(CultureInfo.InvariantCulture,
                                        "openings_mm[{0}] polygon requires at least 3 vertices.", oIdx));
                            }
                            else
                            {
                                throw new ArgumentException(string.Format(CultureInfo.InvariantCulture,
                                    "openings_mm[{0}] must be a rectangle object or polygon array.", oIdx));
                            }
                            CurveArray oca = new CurveArray();
                            for (int i = 0; i < oPts.Count; i++)
                            {
                                double[] a = oPts[i], b = oPts[(i + 1) % oPts.Count];
                                if (Hypot2D(b[0] - a[0], b[1] - a[1]) < 5.0) continue;
                                oca.Append(Line.CreateBound(RevitHelpers.PT(a[0], a[1], zMm), RevitHelpers.PT(b[0], b[1], zMm)));
                            }
                            if (oca.Size < 3)
                                throw new ArgumentException(string.Format(CultureInfo.InvariantCulture,
                                    "openings_mm[{0}] has fewer than 3 valid edges after removing degenerate segments.", oIdx));
                            Opening cutOp = doc.Create.NewOpening(fl, oca, true);
                            if (cutOp == null)
                                throw new Exception(string.Format(CultureInfo.InvariantCulture,
                                    "doc.Create.NewOpening returned null for openings_mm[{0}].", oIdx));
                            openingIds.Add(cutOp.Id.IntegerValue);
                            oIdx++;
                        }
                        doc.Regenerate();
                    }

                    // Verify actual CompoundStructure thickness BEFORE commit so failed verification rolls back cleanly!
                    if (thicknessOpt.HasValue)
                    {
                        CompoundStructure preCheckCs = fl.FloorType != null ? fl.FloorType.GetCompoundStructure() : null;
                        double preThick = preCheckCs != null ? Math.Round(RevitHelpers.ToMM(preCheckCs.GetWidth()), 2) : 0.0;
                        if (Math.Abs(preThick - thicknessOpt.Value) > 2.0)
                        {
                            thickErr = string.Format(CultureInfo.InvariantCulture,
                                "Floor thickness readback mismatch: requested {0}mm, actual {1}mm; rolled back cleanly.",
                                thicknessOpt.Value, preThick);
                            tx.RollBack();
                        }
                    }

                    if (string.IsNullOrEmpty(thickErr))
                        txStatus = tx.Commit();
                }
            }

            if (!string.IsNullOrEmpty(thickErr))
                return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", thickErr }, { "warnings", pre.Warnings } };

            bool committed = (txStatus == TransactionStatus.Committed);
            double[] zRangeMm = null;
            double areaM2 = 0.0;
            double actualThickMm = 0.0;
            Floor flOut = (committed && newId != ElementId.InvalidElementId) ? doc.GetElement(newId) as Floor : null;
            if (flOut != null)
            {
                RecordCommittedBatch(doc, batchId, new[] { newId });
                BoundingBoxXYZ fbb = flOut.get_BoundingBox(null);
                if (fbb != null) zRangeMm = new double[] { RevitHelpers.ToMM(fbb.Min.Z), RevitHelpers.ToMM(fbb.Max.Z) };
                Parameter pa = flOut.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED);
                if (pa != null) areaM2 = Math.Round(pa.AsDouble() * 0.092903, 3);
                CompoundStructure fcs = flOut.FloorType != null ? flOut.FloorType.GetCompoundStructure() : null;
                if (fcs != null) actualThickMm = Math.Round(RevitHelpers.ToMM(fcs.GetWidth()), 2);
            }
            bool thickVerified = !thicknessOpt.HasValue || Math.Abs(actualThickMm - thicknessOpt.Value) <= 2.0;

            var floorSuccIds = new List<int>();
            if (flOut != null) floorSuccIds.Add(newId.IntegerValue);
            if (committed) floorSuccIds.AddRange(openingIds);
            return new Dictionary<string, object>
            {
                { "ok", committed && pre.Errors.Count == 0 && flOut != null && thickVerified },
                { "committed", committed },
                { "tx_status", txStatus.ToString() },
                { "batch_id", batchId },
                { "floor_id", flOut != null ? newId.IntegerValue : -1 },
                { "succeeded_ids", floorSuccIds },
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
            if (pts.Count < 3) return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "points_mm requires at least 3 finite [x,y] vertices." } };

            string batchId = MakeBatchId(doc, payload, "roof");
            string lvName = GetString(payload, "level", "F3");
            string rtName = GetString(payload, "roof_type", null);
            double offsetMm = GetDouble(payload, "offset_mm", 0.0);
            double defSlope = GetDouble(payload, "default_slope", 0.40);
            double[] edgeSlopes = GetDoubleArray(payload, "edge_slopes");

            Level lv = RevitHelpers.GetLevel(doc, lvName);
            if (lv == null) return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "Level not found: " + lvName } };

            var allRt = new FilteredElementCollector(doc).OfClass(typeof(RoofType)).Cast<RoofType>().ToList();
            if (allRt.Count == 0) return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "No RoofType found in document." } };
            RoofType rt;
            if (!string.IsNullOrEmpty(rtName))
            {
                rt = allRt.FirstOrDefault(x => string.Equals(x.Name, rtName, StringComparison.OrdinalIgnoreCase));
                if (rt == null)
                {
                    var suggestions = allRt.Where(x => x.Name.IndexOf(rtName, StringComparison.OrdinalIgnoreCase) >= 0).Select(x => x.Name).ToList();
                    var miss = new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "committed", false },
                        { "error", "RoofType not found (exact match required): " + rtName },
                        { "available_roof_types", allRt.Select(x => x.Name).ToList() }
                    };
                    if (suggestions.Count > 0) miss["suggestions"] = suggestions;
                    return miss;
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

            bool committed = (txStatus == TransactionStatus.Committed);
            bool exists = (committed && newId != ElementId.InvalidElementId && doc.GetElement(newId) != null);
            if (exists) RecordCommittedBatch(doc, batchId, new[] { newId });
            return new Dictionary<string, object>
            {
                { "ok", exists && pre.Errors.Count == 0 },
                { "committed", committed },
                { "tx_status", txStatus.ToString() },
                { "batch_id", batchId },
                { "roof_id", exists ? newId.IntegerValue : -1 },
                { "succeeded_ids", exists ? new List<int> { newId.IntegerValue } : new List<int>() },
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
            if (items.Count == 0) return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "openings array is empty." } };

            string batchId = MakeBatchId(doc, payload, "openings");
            string defLvName = GetString(payload, "level", "F1");
            bool hasTopAutoOrient = payload.ContainsKey("auto_orient_exterior");
            bool topAutoOrient = GetBool(payload, "auto_orient_exterior", true);
            var openingCatFilter = new ElementMulticategoryFilter(new BuiltInCategory[]
            {
                BuiltInCategory.OST_Doors,
                BuiltInCategory.OST_Windows
            });
            var allSyms = new FilteredElementCollector(doc).WherePasses(openingCatFilter).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>().ToList();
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
            var failedOpenings = new List<object>();

            BridgeFailurePreprocessor pre;
            TransactionStatus txStatusOp = TransactionStatus.Uninitialized;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Place Openings Batch", out pre))
            {
                for (int itemIdx = 0; itemIdx < items.Count; itemIdx++)
                {
                    var it = items[itemIdx];
                    using (SubTransaction st = new SubTransaction(doc))
                    {
                        st.Start();
                        try
                        {
                            int symIdInt = GetInt(it, "symbol_id", -1);
                            string symName = GetString(it, "symbol_name", null);
                            string famName = GetString(it, "family_name", null);
                            FamilySymbol sym = null;
                            if (symIdInt > 0)
                            {
                                sym = doc.GetElement(new ElementId(symIdInt)) as FamilySymbol;
                                if (sym == null) throw new Exception("Opening symbol_id not found: " + symIdInt);
                                int catInt = sym.Category != null ? sym.Category.Id.IntegerValue : 0;
                                if (catInt != (int)BuiltInCategory.OST_Doors && catInt != (int)BuiltInCategory.OST_Windows)
                                    throw new Exception(string.Format("symbol_id {0} ('{1}') has category '{2}', not OST_Doors or OST_Windows.",
                                        symIdInt, sym.FamilyName + "::" + sym.Name, sym.Category != null ? sym.Category.Name : "(none)"));
                            }
                            else
                            {
                                if (string.IsNullOrWhiteSpace(famName) && string.IsNullOrWhiteSpace(symName))
                                    throw new Exception("Each opening item must specify symbol_id, family_name, or symbol_name.");
                                // Strict exact case-insensitive match only on OST_Doors/OST_Windows (prevents C1 matching C10 or arbitrary category!)
                                sym = allSyms.FirstOrDefault(s =>
                                    (string.IsNullOrEmpty(famName) || string.Equals(s.FamilyName, famName, StringComparison.OrdinalIgnoreCase)) &&
                                    (string.IsNullOrEmpty(symName) || string.Equals(s.Name, symName, StringComparison.OrdinalIgnoreCase)));
                                if (sym == null)
                                {
                                    var sugg = allSyms.Where(s =>
                                        (string.IsNullOrEmpty(famName) || s.FamilyName.IndexOf(famName, StringComparison.OrdinalIgnoreCase) >= 0) &&
                                        (string.IsNullOrEmpty(symName) || s.Name.IndexOf(symName, StringComparison.OrdinalIgnoreCase) >= 0))
                                        .Take(5).Select(s => s.FamilyName + "::" + s.Name).ToList();
                                    string sMsg = sugg.Count > 0 ? (" Suggestions: " + string.Join(", ", sugg)) : "";
                                    throw new Exception("Opening Door/Window symbol not found (exact match required): " + (famName ?? "") + "/" + (symName ?? "") + sMsg);
                                }
                            }

                            string typeMark = GetString(it, "type_mark", null);
                            string instMark = GetString(it, "mark", null);
                            if (!string.IsNullOrEmpty(typeMark))
                            {
                                Parameter tmP = sym.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK);
                                string curTm = tmP != null ? (tmP.AsString() ?? "") : "";
                                if (!string.Equals(curTm, typeMark, StringComparison.OrdinalIgnoreCase))
                                {
                                    if (!string.IsNullOrEmpty(curTm) || RevitHelpers.IsSymbolInUse(doc, sym.Id))
                                    {
                                        bool dupCreated;
                                        bool reusedInUseTm;
                                        Func<FamilySymbol, bool> matchTm = (cand) =>
                                        {
                                            Parameter cp = cand.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK);
                                            return cp != null && string.Equals(cp.AsString() ?? "", typeMark, StringComparison.OrdinalIgnoreCase);
                                        };
                                        FamilySymbol nextSym = RevitHelpers.DupOrGetForEdit(doc, sym.Id.IntegerValue, sym.Name + "_" + typeMark, matchTm, out dupCreated, out reusedInUseTm);
                                        if (nextSym == null)
                                            throw new Exception("Failed to duplicate shared opening FamilySymbol '" + sym.Name + "' before setting type_mark '" + typeMark + "'.");
                                        sym = nextSym;
                                        allSyms.Add(sym);
                                        tmP = sym.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK);
                                        if (reusedInUseTm) tmP = null; // Already matched on in-use symbol; skip redundant Set!
                                    }
                                    if (tmP != null)
                                    {
                                        if (tmP.IsReadOnly || !tmP.Set(typeMark))
                                            throw new Exception("Failed to set type_mark '" + typeMark + "' on opening symbol '" + sym.Name + "'.");
                                    }
                                    else if (!string.Equals((sym.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK) != null ? sym.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK).AsString() : "") ?? "", typeMark, StringComparison.OrdinalIgnoreCase))
                                    {
                                        throw new Exception("Opening symbol '" + sym.Name + "' has no writable ALL_MODEL_TYPE_MARK parameter.");
                                    }
                                }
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

                            Wall hostWall = null;
                            if (wallIdInt > 0)
                            {
                                hostWall = doc.GetElement(new ElementId(wallIdInt)) as Wall;
                                if (hostWall == null)
                                    throw new Exception("wall_id " + wallIdInt + " is not an existing Wall element (refusing to fall back to another wall).");
                            }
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
                            if (hostWall == null) throw new Exception(string.Format(CultureInfo.InvariantCulture, "No host wall found near ({0},{1}) on {2}", xMm, yMm, lvName));

                            XYZ ptAtLv = new XYZ(placePt.X, placePt.Y, lv.Elevation);
                            FamilyInstance fi = doc.Create.NewFamilyInstance(ptAtLv, sym, hostWall, lv, StructuralType.NonStructural);
                            if (sillMm.HasValue)
                            {
                                Parameter sp = fi.get_Parameter(BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM);
                                if (sp != null && !sp.IsReadOnly) sp.Set(RevitHelpers.MM(sillMm.Value));
                            }
                            if (flipFacing) try { fi.flipFacing(); } catch { }
                            if (flipHand) try { fi.flipHand(); } catch { }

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

                            if (st.Commit() != TransactionStatus.Committed)
                                throw new Exception("SubTransaction failed to commit for opening #" + itemIdx);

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
                        catch (Exception exItem)
                        {
                            if (st.GetStatus() == TransactionStatus.Started) st.RollBack();
                            failedOpenings.Add(new Dictionary<string, object> { { "index", itemIdx }, { "error", exItem.Message } });
                        }
                    }
                }

                if (createdIds.Count > 0)
                {
                    TagBatch(doc, createdIds, batchId);
                    doc.Regenerate();
                    txStatusOp = tx.Commit();
                }
                else
                {
                    tx.RollBack();
                }
            }

            bool committedOp = (txStatusOp == TransactionStatus.Committed);
            var aliveIds = committedOp ? createdIds.Where(id => doc.GetElement(id) != null).ToList() : new List<ElementId>();
            if (committedOp && aliveIds.Count > 0) RecordCommittedBatch(doc, batchId, aliveIds);
            return new Dictionary<string, object>
            {
                { "ok", committedOp && pre.Errors.Count == 0 && failedOpenings.Count == 0 && aliveIds.Count == items.Count && aliveIds.Count > 0 },
                { "committed", committedOp },
                { "tx_status", txStatusOp.ToString() },
                { "batch_id", batchId },
                { "placed_count", aliveIds.Count },
                { "failed_count", failedOpenings.Count },
                { "succeeded_ids", aliveIds.Select(x => x.IntegerValue).ToList() },
                { "openings", placed },
                { "failed_openings", failedOpenings },
                { "warnings", pre.Warnings },
                { "failure_errors", pre.Errors }
            };
        }

        private Dictionary<string, object> HandleCreateStair(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };
            string batchId = MakeBatchId(doc, payload, "stair");
            string mode = (GetString(payload, "mode", "straight") ?? "straight").Trim().ToLowerInvariant();
            if (mode != "straight" && mode != "spiral" && mode != "u_shaped" && mode != "l_shaped")
                return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "Unsupported stair mode '" + mode + "'. Allowed: straight, spiral, u_shaped, l_shaped." } };

            string baseLvName = GetString(payload, "base_level", "F1");
            string topLvName = GetString(payload, "top_level", "F2");
            double widthMm = GetDouble(payload, "width_mm", 1200.0);
            bool explicitRisers = payload.ContainsKey("risers");
            int risers = GetInt(payload, "risers", 20);
            double treadMm = GetDouble(payload, "tread_mm", 280.0);

            if (double.IsNaN(widthMm) || widthMm < 500.0 || widthMm > 10000.0)
                return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "width_mm must be a finite number between 500 and 10000mm." } };
            if (risers < 2 || risers > 200)
                return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "risers must be between 2 and 200." } };
            if (double.IsNaN(treadMm) || treadMm < 150.0 || treadMm > 1000.0)
                return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "tread_mm must be a finite number between 150 and 1000mm." } };
            bool isTwoFlight = (mode == "u_shaped" || mode == "l_shaped");
            if (isTwoFlight && risers < 4)
                return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", string.Format("mode='{0}' requires risers >= 4 (at least 2 risers per flight); use mode='straight' for fewer risers.", mode) } };

            Level lvBase = RevitHelpers.GetLevel(doc, baseLvName);
            Level lvTop = RevitHelpers.GetLevel(doc, topLvName);
            if (lvBase == null || lvTop == null)
                return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "Base or top level not found." } };
            if (lvTop.Elevation <= lvBase.Elevation + RevitHelpers.MM(200.0))
                return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", string.Format(CultureInfo.InvariantCulture, "top_level '{0}' ({1:F0}mm) must be higher than base_level '{2}' ({3:F0}mm).", lvTop.Name, RevitHelpers.ToMM(lvTop.Elevation), lvBase.Name, RevitHelpers.ToMM(lvBase.Elevation)) } };

            ElementId stairId = ElementId.InvalidElementId;
            var preStair = new BridgeFailurePreprocessor();
            var stairWarnings = new List<string>();
            var stairErrors = new List<string>();
            string landingMethod = isTwoFlight ? "none" : "n/a";
            double? effectiveGapMm = null;
            double? effectiveLandDepthMm = null;
            TransactionStatus runTxStatus = TransactionStatus.Uninitialized;
            bool sesCommitted = false;
            bool cancelledBeforeCommit = false;

            // StairsEditScope manages its own internal transaction!
            using (StairsEditScope ses = new StairsEditScope(doc, "Create Stair"))
            {
                stairId = ses.Start(lvBase.Id, lvTop.Id);
                bool landingCreated = !isTwoFlight;
                using (Transaction tx = new Transaction(doc, "Add Stair Run"))
                {
                    tx.Start();
                    Stairs st = doc.GetElement(stairId) as Stairs;
                    if (st != null && risers > 1)
                    {
                        Parameter rp = st.get_Parameter(BuiltInParameter.STAIRS_DESIRED_NUMBER_OF_RISERS);
                        if (rp != null && !rp.IsReadOnly) rp.Set(risers);
                        Parameter tdP = st.get_Parameter(BuiltInParameter.STAIRS_ACTUAL_TREAD_DEPTH);
                        if (tdP != null && !tdP.IsReadOnly) try { tdP.Set(RevitHelpers.MM(treadMm)); } catch { }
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
                        double[] p0 = GetDoubleArray(payload, "p0");
                        if (p0.Length < 2) throw new Exception("u_shaped / l_shaped stair requires p0=[x,y] in mm.");
                        double[] dir = GetDoubleArray(payload, "direction");
                        double dx = dir.Length >= 2 ? dir[0] : 1.0, dy = dir.Length >= 2 ? dir[1] : 0.0;
                        double dLen = Math.Sqrt(dx * dx + dy * dy);
                        if (dLen < 1e-6) { dx = 1.0; dy = 0.0; dLen = 1.0; }
                        dx /= dLen; dy /= dLen;
                        string turn = (GetString(payload, "turn", "left") ?? "left").Trim().ToLowerInvariant();
                        double sign = turn.StartsWith("r") ? -1.0 : 1.0;
                        double px = -dy * sign, py = dx * sign;

                        double reqGapMm = GetDouble(payload, "flight_gap_mm", 200.0);
                        double gapMm = Math.Max(50.0, reqGapMm);
                        if (gapMm > reqGapMm + 0.01)
                            stairWarnings.Add(string.Format(CultureInfo.InvariantCulture, "flight_gap_mm={0}mm was raised to minimum 50mm.", reqGapMm));
                        double reqLandMm = GetDouble(payload, "landing_depth_mm", Math.Max(widthMm, 1200.0));
                        double landDepthMm = Math.Max(widthMm, reqLandMm);
                        if (landDepthMm > reqLandMm + 0.01)
                            stairWarnings.Add(string.Format(CultureInfo.InvariantCulture, "landing_depth_mm={0}mm was raised to minimum width_mm={1}mm.", reqLandMm, widthMm));
                        effectiveGapMm = gapMm;
                        effectiveLandDepthMm = landDepthMm;

                        int r1 = risers / 2;
                        int r2 = risers - r1;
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

                        string sketchErr = null;
                        try
                        {
                            StairsLanding sl = StairsLanding.CreateSketchedLanding(doc, stairId, landLoop, midElevFt);
                            if (sl != null) { landingCreated = true; landingMethod = "sketched"; }
                            else sketchErr = "CreateSketchedLanding returned null.";
                        }
                        catch (Exception exSk)
                        {
                            sketchErr = "CreateSketchedLanding failed: " + exSk.Message;
                        }
                        if (!landingCreated)
                        {
                            try
                            {
                                IList<ElementId> autoLands = StairsLanding.CreateAutomaticLanding(doc, run1.Id, run2.Id);
                                if (autoLands != null && autoLands.Count > 0)
                                {
                                    landingCreated = true;
                                    landingMethod = "automatic";
                                    if (!string.IsNullOrEmpty(sketchErr))
                                        stairWarnings.Add(sketchErr + " Fell back to CreateAutomaticLanding (requested landing_depth_mm may not be exact).");
                                }
                                else
                                {
                                    if (!string.IsNullOrEmpty(sketchErr)) stairErrors.Add(sketchErr);
                                    stairErrors.Add("CreateAutomaticLanding returned 0 landings.");
                                }
                            }
                            catch (Exception exAuto)
                            {
                                if (!string.IsNullOrEmpty(sketchErr)) stairErrors.Add(sketchErr);
                                stairErrors.Add("CreateAutomaticLanding failed: " + exAuto.Message);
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

                    // Roll back BEFORE committing run tx if two-flight landing failed so zero partial stair is committed!
                    if (isTwoFlight && !landingCreated)
                    {
                        tx.RollBack();
                        cancelledBeforeCommit = true;
                    }
                    else
                    {
                        runTxStatus = tx.Commit();
                    }
                }

                // Pre-commit structural verification inside StairsEditScope: cancel cleanly on failure instead of committing broken stair!
                if (!cancelledBeforeCommit && runTxStatus == TransactionStatus.Committed)
                {
                    Stairs stPre = doc.GetElement(stairId) as Stairs;
                    int preRisers = stPre != null ? stPre.ActualRisersNumber : 0;
                    int preRuns = (stPre != null && stPre.GetStairsRuns() != null) ? stPre.GetStairsRuns().Count : 0;
                    int preLandings = (stPre != null && stPre.GetStairsLandings() != null) ? stPre.GetStairsLandings().Count : 0;
                    if (stPre == null)
                    {
                        stairErrors.Add("Stairs element missing before StairsEditScope.Commit; cancelled.");
                        ses.Cancel();
                        cancelledBeforeCommit = true;
                    }
                    else if (isTwoFlight && (preLandings < 1 || preRuns < 2))
                    {
                        stairErrors.Add(string.Format("Two-flight stair incomplete (runs={0}, landings={1}); cancelled cleanly without committing.", preRuns, preLandings));
                        ses.Cancel();
                        cancelledBeforeCommit = true;
                    }
                    else if (preRisers <= 0)
                    {
                        stairErrors.Add("Stair produced 0 actual risers; cancelled cleanly without committing.");
                        ses.Cancel();
                        cancelledBeforeCommit = true;
                    }
                    else if (explicitRisers && preRisers != risers)
                    {
                        stairErrors.Add(string.Format("Actual risers ({0}) != requested risers ({1}); cancelled cleanly without committing. Adjust p0->p1 length or tread_mm to match.", preRisers, risers));
                        ses.Cancel();
                        cancelledBeforeCommit = true;
                    }
                    else
                    {
                        if (!explicitRisers && preRisers != risers)
                            stairWarnings.Add(string.Format("Actual risers ({0}) differs from default desired risers ({1}) based on run geometry.", preRisers, risers));
                        ses.Commit(preStair);
                        // Ground-truth persistence check: if the stair genuinely landed in doc, report committed=true & real stair_id even when preStair recorded errors!
                        sesCommitted = (!ses.IsActive && stairId != null && stairId != ElementId.InvalidElementId && doc.GetElement(stairId) is Stairs);
                    }
                }
                else
                {
                    ses.Cancel();
                }
            }

            bool stairLedgerRecorded = false;
            if (sesCommitted && stairId != ElementId.InvalidElementId)
            {
                BridgeFailurePreprocessor preTag;
                int taggedCnt = 0;
                TransactionStatus tagSt = TransactionStatus.Uninitialized;
                using (var tx = RevitHelpers.StartSafeTx(doc, "Tag Stair Batch", out preTag))
                {
                    taggedCnt = TagBatch(doc, new[] { stairId }, batchId);
                    if (taggedCnt <= 0)
                    {
                        tx.RollBack();
                        stairErrors.Add("Stair committed (id=" + stairId.IntegerValue + "), but TagBatch returned 0 (could not write batch marker on Stairs).");
                    }
                    else
                    {
                        doc.Regenerate();
                        tagSt = tx.Commit();
                        if (tagSt != TransactionStatus.Committed)
                            stairErrors.Add("Stair committed (id=" + stairId.IntegerValue + "), but batch-tag transaction failed: " + tagSt);
                    }
                }
                if (tagSt == TransactionStatus.Committed && taggedCnt > 0)
                {
                    RecordCommittedBatch(doc, batchId, new[] { stairId });
                    stairLedgerRecorded = true;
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
            bool risersOk = actualRisers > 0 && (!explicitRisers || actualRisers == risers);
            var allErrors = new List<string>(preStair.Errors);
            allErrors.AddRange(stairErrors);
            if (stFinal == null && allErrors.Count == 0) allErrors.Add("Stair element was not committed to document.");
            var allWarns = new List<string>(preStair.Warnings);
            allWarns.AddRange(stairWarnings);

            var stairOut = new Dictionary<string, object>
            {
                { "ok", sesCommitted && runTxStatus == TransactionStatus.Committed && stFinal != null && risersOk && landingOk && allErrors.Count == 0 },
                { "committed", sesCommitted },
                { "batch_id", batchId },
                { "ledger_recorded", stairLedgerRecorded },
                { "stair_id", stFinal != null ? stairId.IntegerValue : -1 },
                { "succeeded_ids", stFinal != null ? new List<int> { stairId.IntegerValue } : new List<int>() },
                { "mode", mode },
                { "requested_risers", risers },
                { "actual_risers", actualRisers },
                { "risers_matched", actualRisers == risers },
                { "actual_runs", actualRuns },
                { "actual_landings", actualLandings },
                { "landing_method", landingMethod },
                { "bbox_mm", bboxOut },
                { "warnings", allWarns },
                { "failure_errors", allErrors }
            };
            if (effectiveGapMm.HasValue) stairOut["effective_flight_gap_mm"] = effectiveGapMm.Value;
            if (effectiveLandDepthMm.HasValue) stairOut["effective_landing_depth_mm"] = effectiveLandDepthMm.Value;
            return stairOut;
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
            int stepCount = GetInt(payload, "step_count", 3);
            double treadMm = GetDouble(payload, "tread_mm", 300.0);
            double topLandingMm = GetDouble(payload, "top_landing_mm", treadMm);
            if (widthMm < 300.0 || widthMm > 20000.0)
                return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", string.Format(CultureInfo.InvariantCulture, "width_mm={0} is out of range [300, 20000]mm.", widthMm) } };
            if (stepCount < 1 || stepCount > 100)
                return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "step_count=" + stepCount + " is out of range [1, 100]." } };
            if (treadMm < 150.0 || treadMm > 2000.0)
                return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", string.Format(CultureInfo.InvariantCulture, "tread_mm={0} is out of range [150, 2000]mm.", treadMm) } };
            if (topLandingMm < 150.0 || topLandingMm > 10000.0)
                return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", string.Format(CultureInfo.InvariantCulture, "top_landing_mm={0} is out of range [150, 10000]mm.", topLandingMm) } };
            string lvName = GetString(payload, "level", "1F");
            string matName = GetString(payload, "material_name", "室外台阶石材");
            byte r, g, b;
            RevitHelpers.ParseRgb(GetDoubleArray(payload, "rgb"), "rgb", 176, 173, 166, out r, out g, out b);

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
            TransactionStatus txStatus = TransactionStatus.Uninitialized;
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
                    string ftName = string.Format(CultureInfo.InvariantCulture, "室外踏步_{0}mm", Math.Round(tierThick));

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
                txStatus = tx.Commit();
            }

            bool committedSteps = (txStatus == TransactionStatus.Committed);
            var aliveSteps = committedSteps ? createdIds.Where(id => doc.GetElement(id) != null).ToList() : new List<ElementId>();
            if (committedSteps && aliveSteps.Count > 0) RecordCommittedBatch(doc, batchId, aliveSteps);

            var stepIntIds = aliveSteps.Select(x => x.IntegerValue).ToList();
            return new Dictionary<string, object>
            {
                { "ok", committedSteps && pre.Errors.Count == 0 && aliveSteps.Count == stepCount && aliveSteps.Count > 0 },
                { "committed", committedSteps },
                { "tx_status", txStatus.ToString() },
                { "batch_id", batchId },
                { "step_count", aliveSteps.Count },
                { "succeeded_ids", stepIntIds },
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
            string famBase = string.Format(CultureInfo.InvariantCulture, "园林乔木_3D_H{0}_R{1}", Math.Round(heightMm), Math.Round(crownRadiusMm));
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

                    if (tx.Commit() != TransactionStatus.Committed) return null;
                }
                SaveAsOptions sao = new SaveAsOptions();
                sao.OverwriteExistingFile = true;
                fdoc.SaveAs(rfaPath, sao);
            }
            finally
            {
                if (fdoc != null) fdoc.Close(false);
            }
            return File.Exists(rfaPath) ? rfaPath : null;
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
            TransactionStatus txStatus = TransactionStatus.Uninitialized;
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
                {
                    tx.RollBack();
                    return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "No OST_Planting tree family found or generated. Pass a valid rfa_path to a Revit tree .rfa (NEVER fake trees with DirectShape GenericModel!)." } };
                }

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
                txStatus = tx.Commit();
            }

            bool committedTrees = (txStatus == TransactionStatus.Committed);
            var aliveTrees = committedTrees ? createdIds.Where(id => doc.GetElement(id) != null).ToList() : new List<ElementId>();
            if (committedTrees && aliveTrees.Count > 0) RecordCommittedBatch(doc, batchId, aliveTrees);

            var treeIntIds = aliveTrees.Select(x => x.IntegerValue).ToList();
            return new Dictionary<string, object>
            {
                { "ok", committedTrees && pre.Errors.Count == 0 && aliveTrees.Count == items.Count && aliveTrees.Count > 0 },
                { "committed", committedTrees },
                { "tx_status", txStatus.ToString() },
                { "batch_id", batchId },
                { "family_name", sym.FamilyName },
                { "symbol_name", sym.Name },
                { "placed_count", aliveTrees.Count },
                { "requested_count", items.Count },
                { "tree_ids", treeIntIds },
                { "succeeded_ids", treeIntIds },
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
            TransactionStatus txStatus = TransactionStatus.Uninitialized;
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

                Dictionary<string, object> sn = GetOptionalDict(payload, "snap");
                if (sn != null)
                {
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
                txStatus = tx.Commit();
            }

            bool committedAlign = (txStatus == TransactionStatus.Committed);
            var afterSolid = RevitHelpers.SolidBBoxMM(el);
            var afterBb = el.get_BoundingBox(null);
            return new Dictionary<string, object>
            {
                { "ok", committedAlign && pre.Errors.Count == 0 },
                { "committed", committedAlign },
                { "tx_status", txStatus.ToString() },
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
            if (quads.Count == 0) return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "quads_mm is empty." } };

            string batchId = MakeBatchId(doc, payload, "ramp");
            string lvName = GetString(payload, "level", "GL");
            bool userSpecFt = payload.ContainsKey("floor_type") && !string.IsNullOrWhiteSpace(GetString(payload, "floor_type", null));
            string ftName = GetString(payload, "floor_type", "场地_车库坡道_250mm");
            bool replace = GetBool(payload, "replace_existing_type", false);
            bool allowPartial = GetBool(payload, "allow_partial", false);

            Level lv = RevitHelpers.GetLevel(doc, lvName);
            if (lv == null) return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "Level not found: " + lvName } };

            var allFt = new FilteredElementCollector(doc).OfClass(typeof(FloorType)).Cast<FloorType>()
                .Where(f => !f.IsFoundationSlab && f.GetCompoundStructure() != null).ToList();
            if (allFt.Count == 0) return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "No FloorType found in document." } };
            FloorType ft = allFt.FirstOrDefault(x => string.Equals(x.Name, ftName, StringComparison.OrdinalIgnoreCase));
            if (ft == null && userSpecFt)
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "committed", false },
                    { "error", "FloorType not found for ramp: " + ftName + " (refusing to fall back to unrelated FloorType)." },
                    { "available_floor_types", allFt.Select(x => x.Name).ToList() }
                };
            }

            var createdIds = new List<ElementId>();
            var skippedQuads = new List<object>();
            double minTop = 1e9, maxTop = -1e9;
            string rampErr = null;

            BridgeFailurePreprocessor pre;
            TransactionStatus txStatus = TransactionStatus.Uninitialized;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Create Sloped Ramp", out pre))
            {
                if (ft == null)
                {
                    ft = allFt.First().Duplicate(ftName) as FloorType;
                    if (ft == null)
                    {
                        rampErr = "Failed to duplicate base FloorType to create ramp type '" + ftName + "' (refusing to mutate shared FloorType).";
                        tx.RollBack();
                    }
                    else if (!RevitHelpers.SetFloorTypeThicknessMM(ft, 250.0))
                    {
                        rampErr = "Failed to set 250mm CompoundStructure thickness on duplicated ramp FloorType '" + ftName + "'.";
                        tx.RollBack();
                    }
                }
                if (string.IsNullOrEmpty(rampErr))
                {
                    if (replace)
                    {
                        var olds = new FilteredElementCollector(doc).OfClass(typeof(Floor)).Cast<Floor>()
                            .Where(f => f.FloorType != null && string.Equals(f.FloorType.Name, ft.Name, StringComparison.OrdinalIgnoreCase))
                            .Select(f => f.Id).ToList();
                        foreach (var oid in olds) doc.Delete(oid);
                        doc.Regenerate();
                    }

                    for (int qIdx = 0; qIdx < quads.Count; qIdx++)
                    {
                        var q = quads[qIdx];
                        var pts = GetPoints2D(q, "pts");
                        double[] zs = GetDoubleArray(q, "z_offsets");
                        if (pts.Count != 4 || zs.Length != 4)
                        {
                            skippedQuads.Add(new Dictionary<string, object>
                            {
                                { "index", qIdx },
                                { "reason", string.Format("Quad requires 4 pts and 4 z_offsets (got pts={0}, z_offsets={1}).", pts.Count, zs.Length) }
                            });
                            continue;
                        }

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

                    if ((skippedQuads.Count > 0 && !allowPartial) || createdIds.Count == 0)
                    {
                        rampErr = skippedQuads.Count > 0
                            ? string.Format("Rolled back sloped ramp because {0} quad(s) were invalid (pass allow_partial=true to skip invalid quads).", skippedQuads.Count)
                            : "No valid ramp quads were created.";
                        tx.RollBack();
                    }
                    else
                    {
                        TagBatch(doc, createdIds, batchId);
                        doc.Regenerate();
                        txStatus = tx.Commit();
                    }
                }
            }

            if (!string.IsNullOrEmpty(rampErr))
                return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", rampErr }, { "skipped_quads", skippedQuads }, { "warnings", pre.Warnings }, { "failure_errors", pre.Errors } };

            bool committedRamp = (txStatus == TransactionStatus.Committed);
            var aliveRamp = committedRamp ? createdIds.Where(id => doc.GetElement(id) != null).ToList() : new List<ElementId>();
            if (committedRamp && aliveRamp.Count > 0) RecordCommittedBatch(doc, batchId, aliveRamp);
            var rampIntIds = aliveRamp.Select(x => x.IntegerValue).ToList();
            return new Dictionary<string, object>
            {
                { "ok", committedRamp && pre.Errors.Count == 0 && aliveRamp.Count > 0 && (allowPartial || skippedQuads.Count == 0) },
                { "committed", committedRamp },
                { "tx_status", txStatus.ToString() },
                { "batch_id", batchId },
                { "floor_type", ft.Name },
                { "created_count", aliveRamp.Count },
                { "floor_ids", rampIntIds },
                { "succeeded_ids", rampIntIds },
                { "skipped_quads", skippedQuads },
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
                return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "Family file not found: " + (rfaPath ?? "") } };

            string newType = GetString(payload, "new_type_name", null);
            string typeMark = GetString(payload, "type_mark", null);
            double? wMm = GetNullableDouble(payload, "width_mm");
            double? hMm = GetNullableDouble(payload, "height_mm");

            FamilySymbol sym = null;
            string famName = "";
            var paramErrors = new List<string>();
            BridgeFailurePreprocessor pre;
            TransactionStatus txStatus = TransactionStatus.Uninitialized;
            using (var tx = RevitHelpers.StartSafeTx(doc, "Load Arch Family", out pre))
            {
                Family fam = RevitHelpers.SafeLoadFamily(doc, rfaPath, null, false);
                if (fam == null)
                {
                    tx.RollBack();
                    return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "Failed to load family: " + rfaPath }, { "warnings", pre.Warnings }, { "failure_errors", pre.Errors } };
                }
                famName = fam.Name;
                foreach (ElementId sid in fam.GetFamilySymbolIds())
                {
                    sym = doc.GetElement(sid) as FamilySymbol;
                    if (sym != null) break;
                }
                if (sym == null)
                {
                    tx.RollBack();
                    return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "No FamilySymbol found in " + famName } };
                }
                bool needMutate = wMm.HasValue || hMm.HasValue || !string.IsNullOrEmpty(typeMark);
                bool reusedInUseArch = false;
                if (!string.IsNullOrEmpty(newType) || needMutate)
                {
                    string wantType = !string.IsNullOrEmpty(newType) ? newType : (sym.Name + (string.IsNullOrEmpty(typeMark) ? "" : ("_" + typeMark)));
                    if (needMutate)
                    {
                        bool createdNewSym;
                        Func<FamilySymbol, bool> matchArch = (cand) =>
                        {
                            if (wMm.HasValue)
                            {
                                Parameter pw = cand.LookupParameter("宽度") ?? cand.LookupParameter("Width");
                                if (pw == null || pw.StorageType != StorageType.Double || Math.Abs(RevitHelpers.ToMM(pw.AsDouble()) - wMm.Value) > 0.01) return false;
                            }
                            if (hMm.HasValue)
                            {
                                Parameter ph = cand.LookupParameter("高度") ?? cand.LookupParameter("Height");
                                if (ph == null || ph.StorageType != StorageType.Double || Math.Abs(RevitHelpers.ToMM(ph.AsDouble()) - hMm.Value) > 0.01) return false;
                            }
                            if (!string.IsNullOrEmpty(typeMark))
                            {
                                Parameter pt = cand.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK);
                                if (pt == null || !string.Equals(pt.AsString() ?? "", typeMark, StringComparison.OrdinalIgnoreCase)) return false;
                            }
                            return true;
                        };
                        FamilySymbol dupSym = RevitHelpers.DupOrGetForEdit(doc, sym.Id.IntegerValue, wantType, matchArch, out createdNewSym, out reusedInUseArch);
                        if (dupSym == null)
                            paramErrors.Add("Failed to duplicate FamilySymbol '" + sym.Name + "' to '" + wantType + "' (refusing to mutate shared symbol).");
                        else
                            sym = dupSym;
                    }
                    else
                    {
                        FamilySymbol roSym = RevitHelpers.GetOrDupReadOnly(doc, sym.Id.IntegerValue, wantType);
                        if (roSym == null)
                            paramErrors.Add("Failed to resolve or duplicate FamilySymbol '" + sym.Name + "' to '" + wantType + "'.");
                        else
                            sym = roSym;
                    }
                }
                if (paramErrors.Count == 0 && !reusedInUseArch && wMm.HasValue)
                {
                    if (!RevitHelpers.SetMM(sym, "宽度", wMm.Value) && !RevitHelpers.SetMM(sym, "Width", wMm.Value))
                        paramErrors.Add("Failed to set width_mm on symbol '" + sym.Name + "'.");
                }
                if (paramErrors.Count == 0 && !reusedInUseArch && hMm.HasValue)
                {
                    if (!RevitHelpers.SetMM(sym, "高度", hMm.Value) && !RevitHelpers.SetMM(sym, "Height", hMm.Value))
                        paramErrors.Add("Failed to set height_mm on symbol '" + sym.Name + "'.");
                }
                if (paramErrors.Count == 0 && !reusedInUseArch && !string.IsNullOrEmpty(typeMark))
                {
                    Parameter tmP = sym.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_MARK);
                    if (tmP == null || tmP.IsReadOnly || !tmP.Set(typeMark))
                        paramErrors.Add("Failed to set type_mark '" + typeMark + "' on symbol '" + sym.Name + "'.");
                }
                if (paramErrors.Count > 0)
                {
                    tx.RollBack();
                }
                else
                {
                    if (!sym.IsActive) sym.Activate();
                    doc.Regenerate();
                    txStatus = tx.Commit();
                }
            }

            bool committedArch = (txStatus == TransactionStatus.Committed);
            var allArchErrs = new List<string>(pre.Errors);
            allArchErrs.AddRange(paramErrors);
            return new Dictionary<string, object>
            {
                { "ok", committedArch && allArchErrs.Count == 0 && sym != null },
                { "committed", committedArch },
                { "tx_status", txStatus.ToString() },
                { "family_name", famName },
                { "symbol_name", committedArch && sym != null ? sym.Name : null },
                { "symbol_id", committedArch && sym != null ? sym.Id.IntegerValue : -1 },
                { "type_mark", typeMark },
                { "rfa_path", rfaPath },
                { "warnings", pre.Warnings },
                { "failure_errors", allArchErrs }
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
            byte r, g, b;
            RevitHelpers.ParseRgb(GetDoubleArray(payload, "exterior_rgb"), "exterior_rgb", 235, 220, 185, out r, out g, out b);

            WallType wt = null;
            BridgeFailurePreprocessor pre;
            TransactionStatus txStatus = TransactionStatus.Uninitialized;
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
                txStatus = tx.Commit();
            }

            bool committedWt = (txStatus == TransactionStatus.Committed && wt != null && doc.GetElement(wt.Id) != null);
            return new Dictionary<string, object>
            {
                { "ok", committedWt && pre.Errors.Count == 0 },
                { "committed", committedWt },
                { "tx_status", txStatus.ToString() },
                { "wall_type_id", committedWt ? wt.Id.IntegerValue : -1 },
                { "name", committedWt ? wt.Name : name },
                { "total_width_mm", committedWt ? Math.Round(wt.Width * 304.8, 1) : 0.0 },
                { "core_mm", coreMm },
                { "exterior_finish_mm", extMm },
                { "warnings", pre.Warnings },
                { "failure_errors", pre.Errors }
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
            TransactionStatus txStatus = TransactionStatus.Uninitialized;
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
                txStatus = tx.Commit();
            }

            bool committedAnno = (txStatus == TransactionStatus.Committed);
            return new Dictionary<string, object>
            {
                { "ok", committedAnno && pre.Errors.Count == 0 },
                { "committed", committedAnno },
                { "tx_status", txStatus.ToString() },
                { "view", vp.Name },
                { "dimensions_created", committedAnno ? dimsCreated : 0 },
                { "tags_created", committedAnno ? tagsCreated : 0 },
                { "warnings", pre.Warnings },
                { "failure_errors", pre.Errors }
            };
        }

        private Dictionary<string, object> HandleCreateTopographyAndPad(Document doc, Dictionary<string, object> payload)
        {
            if (doc == null) return new Dictionary<string, object> { { "ok", false }, { "error", "No active document." } };
            double[] b = GetDoubleArray(payload, "bounds_mm");
            if (b.Length != 4) return new Dictionary<string, object> { { "ok", false }, { "error", "bounds_mm must be [minX, minY, maxX, maxY]." } };

            string batchId = MakeBatchId(doc, payload, "site");
            double elevMm = GetDouble(payload, "elevation_mm", -1200.0);
            string matName = GetString(payload, "material_name", "场地草坪");
            byte r, g, bv;
            RevitHelpers.ParseRgb(GetDoubleArray(payload, "rgb"), "rgb", 112, 158, 86, out r, out g, out bv);
            string padLvName = GetString(payload, "pad_level", null);
            bool hasPadPolyKey = payload.ContainsKey("pad_polygon_mm");
            var padPoly = GetPoints2D(payload, "pad_polygon_mm");
            bool padRequested = !string.IsNullOrEmpty(padLvName) || hasPadPolyKey;
            if (padRequested)
            {
                if (string.IsNullOrEmpty(padLvName))
                    return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "pad_polygon_mm was supplied without pad_level (refusing to silently omit BuildingPad)." } };
                if (padPoly.Count < 3)
                    return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "pad_level was supplied without a valid pad_polygon_mm (>= 3 vertices) (refusing to silently omit BuildingPad)." } };
                if (RevitHelpers.GetLevel(doc, padLvName) == null)
                    return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "pad_level not found: " + padLvName + " (refusing to silently omit BuildingPad)." } };
            }

            var createdIds = new List<ElementId>();
            int topoId = -1, padId = -1;
            string padErr = null;
            BridgeFailurePreprocessor pre;
            TransactionStatus txStatus = TransactionStatus.Uninitialized;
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

                if (padRequested)
                {
                    Level lvPad = RevitHelpers.GetLevel(doc, padLvName);
                    BuildingPadType padType = new FilteredElementCollector(doc).OfClass(typeof(BuildingPadType)).Cast<BuildingPadType>().FirstOrDefault();
                    // v5.0.1 Fix #4: DefaultCHSCHS.rte lacks a preloaded BuildingPadType — auto-create default!
                    if (padType == null)
                        try { padType = BuildingPadType.CreateDefault(doc); } catch (Exception exPt) { padErr = "BuildingPadType.CreateDefault failed: " + exPt.Message; }
                    if (lvPad == null)
                        padErr = "pad_level not found: " + padLvName;
                    else if (padType == null && string.IsNullOrEmpty(padErr))
                        padErr = "No BuildingPadType available in document and default creation failed.";
                    else if (string.IsNullOrEmpty(padErr))
                    {
                        CurveLoop cl = new CurveLoop();
                        for (int i = 0; i < padPoly.Count; i++)
                        {
                            double[] p0 = padPoly[i], p1 = padPoly[(i + 1) % padPoly.Count];
                            cl.Append(Line.CreateBound(RevitHelpers.PT(p0[0], p0[1], 0), RevitHelpers.PT(p1[0], p1[1], 0)));
                        }
                        BuildingPad pad = BuildingPad.Create(doc, padType.Id, lvPad.Id, new List<CurveLoop> { cl });
                        if (pad == null)
                            padErr = "BuildingPad.Create returned null.";
                        else
                        {
                            padId = pad.Id.IntegerValue;
                            createdIds.Add(pad.Id);
                        }
                    }
                }
                if (!string.IsNullOrEmpty(padErr))
                {
                    tx.RollBack();
                }
                else
                {
                    TagBatch(doc, createdIds, batchId);
                    doc.Regenerate();
                    txStatus = tx.Commit();
                }
            }

            if (!string.IsNullOrEmpty(padErr))
                return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", padErr }, { "warnings", pre.Warnings }, { "failure_errors", pre.Errors } };

            bool committedSite = (txStatus == TransactionStatus.Committed);
            bool topoAlive = committedSite && topoId > 0 && doc.GetElement(new ElementId(topoId)) != null;
            bool padAlive = committedSite && padId > 0 && doc.GetElement(new ElementId(padId)) != null;
            if (committedSite && createdIds.Count > 0) RecordCommittedBatch(doc, batchId, createdIds);
            var siteSuccIds = new List<int>();
            if (topoAlive) siteSuccIds.Add(topoId);
            if (padAlive) siteSuccIds.Add(padId);
            return new Dictionary<string, object>
            {
                { "ok", topoAlive && (!padRequested || padAlive) && pre.Errors.Count == 0 },
                { "committed", committedSite },
                { "tx_status", txStatus.ToString() },
                { "batch_id", batchId },
                { "succeeded_ids", siteSuccIds },
                { "topography_id", topoAlive ? topoId : -1 },
                { "building_pad_id", padAlive ? padId : -1 },
                { "elevation_mm", elevMm },
                { "warnings", pre.Warnings },
                { "failure_errors", pre.Errors }
            };
        }

        private Dictionary<string, object> HandleInspectRvtReadonly(UIApplication uiapp, Dictionary<string, object> payload)
        {
            string path = GetString(payload, "path", null);
            RevitHelpers.ReadonlyDocHandle roHandle;
            string openErr;
            if (!RevitHelpers.TryOpenReadonlyDocument(uiapp, path, true, out roHandle, out openErr))
                return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", openErr } };

            using (roHandle)
            {
                Document bg = roHandle.Doc;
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
                    { "committed", false },
                    { "title", bg.Title },
                    { "already_open", !roHandle.OpenedByUs },
                    { "readonly_isolated", roHandle.ReadonlyIsolated },
                    { "levels", levels },
                    { "counts", counts },
                    { "families", fams }
                };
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

        private static bool SetFamilyParamMM(FamilyManager fm, string[] names, double mm, out FamilyParameter matchedParam)
        {
            matchedParam = null;
            if (fm == null || names == null || double.IsNaN(mm) || double.IsInfinity(mm)) return false;
            var allParams = new List<FamilyParameter>();
            foreach (FamilyParameter fp in fm.Parameters)
            {
                if (fp != null && fp.Definition != null && !fp.IsReadOnly) allParams.Add(fp);
            }
            // Outer loop honors exact priority order in 'names' (so Width/宽度 ALWAYS beats Rough Width/粗略宽度!)
            foreach (string target in names)
            {
                foreach (FamilyParameter fp in allParams)
                {
                    string dn = fp.Definition.Name ?? "";
                    if (string.Equals(dn, target, StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            fm.Set(fp, RevitHelpers.MM(mm));
                            matchedParam = fp;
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
            string style = (GetString(payload, "style", "bay_3sided") ?? "bay_3sided").Trim().ToLowerInvariant();
            if (style != "bay_3sided" && style != "bay_rect" && style != "casement" && style != "arched")
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "committed", false },
                    { "error", "Unknown window style '" + style + "'. Allowed: bay_3sided, bay_rect, casement, arched." }
                };
            }

            string tplPath = GetString(payload, "template_path", null);
            if (string.IsNullOrEmpty(tplPath) || !File.Exists(tplPath))
                tplPath = RevitHelpers.FindFamilyTemplate("window");
            if (string.IsNullOrEmpty(tplPath) || !File.Exists(tplPath))
            {
                return new Dictionary<string, object>
                {
                    { "ok", false },
                    { "committed", false },
                    { "error", "Window family template (公制窗.rft / Metric Window.rft) not found on this machine." },
                    { "hint", "请确认 Revit 2018 族样板目录存在 C:\\ProgramData\\Autodesk\\RVT 2018\\Family Templates\\Chinese\\公制窗.rft，或显式传入 template_path。" }
                };
            }

            double widthMm = GetDouble(payload, "width_mm", 2400.0);
            double heightMm = GetDouble(payload, "height_mm", 1800.0);
            double sillMm = GetDouble(payload, "sill_height_mm", 900.0);
            double protrusionMm = GetDouble(payload, "protrusion_mm", 600.0);
            double frameWMm = GetDouble(payload, "frame_width_mm", 60.0);
            int cols = GetInt(payload, "cols", 3);
            int rows = GetInt(payload, "rows", 2);
            if (widthMm < 400.0 || widthMm > 12000.0)
                return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", string.Format(CultureInfo.InvariantCulture, "width_mm={0} is out of range [400, 12000]mm.", widthMm) } };
            if (heightMm < 400.0 || heightMm > 8000.0)
                return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", string.Format(CultureInfo.InvariantCulture, "height_mm={0} is out of range [400, 8000]mm.", heightMm) } };
            if (sillMm < 0.0 || sillMm > 4000.0)
                return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", string.Format(CultureInfo.InvariantCulture, "sill_height_mm={0} is out of range [0, 4000]mm.", sillMm) } };
            if (protrusionMm < 150.0 || protrusionMm > 2000.0)
                return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", string.Format(CultureInfo.InvariantCulture, "protrusion_mm={0} is out of range [150, 2000]mm.", protrusionMm) } };
            if (frameWMm < 30.0 || frameWMm > 150.0)
                return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", string.Format(CultureInfo.InvariantCulture, "frame_width_mm={0} is out of range [30, 150]mm.", frameWMm) } };
            if (cols < 1 || cols > 8)
                return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "cols=" + cols + " is out of range [1, 8]." } };
            if (rows < 1 || rows > 6)
                return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "rows=" + rows + " is out of range [1, 6]." } };
            string typeMark = GetString(payload, "type_mark", null);
            bool loadIntoProject = GetBool(payload, "load_into_project", true);

            string defaultFamName = string.Format(CultureInfo.InvariantCulture, "自定义窗_{0}_{1}x{2}", style, Math.Round(widthMm), Math.Round(heightMm));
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

            byte fRb, fGb, fBb;
            RevitHelpers.ParseRgb(GetDoubleArray(payload, "frame_rgb"), "frame_rgb", 62, 66, 72, out fRb, out fGb, out fBb);
            int fR = fRb, fG = fGb, fB = fBb;
            bool explicitSill = payload.ContainsKey("sill_height_mm");

            var warnings = new List<string>();
            var errors = new List<string>();
            int solidCount = 0;
            int baselineExtrusions = 0;
            int aliveExtrusions = 0;
            int createdExtrusions = 0;
            int validNewSolids = 0;
            int expectedMinSolids = (style == "bay_3sided" || style == "bay_rect") ? 10 : 5;
            bool openedArched = false;
            bool sillParamWritten = false;
            string targetTypeName = null;
            TransactionStatus famTxStatus = TransactionStatus.Uninitialized;
            double? actualWidthMm = null, actualHeightMm = null, actualSillMm = null;

            Document fdoc = uiapp.Application.NewFamilyDocument(tplPath);
            if (fdoc == null)
                return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "Failed to create family document from template: " + tplPath } };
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
                        { "committed", false },
                        { "error", "Template '" + Path.GetFileName(tplPath) + "' has category '" + gotCat + "', not OST_Windows. Pass a genuine Metric Window / 公制窗 .rft template." }
                    };
                }

                // Snapshot pre-existing template Extrusion IDs so only newly created solids with positive Volume count!
                var baselineExtrusionIds = new HashSet<int>(
                    new FilteredElementCollector(fdoc).OfClass(typeof(Extrusion)).ToElementIds().Select(x => x.IntegerValue));
                baselineExtrusions = baselineExtrusionIds.Count;

                BridgeFailurePreprocessor pre;
                using (var tx = RevitHelpers.StartSafeTx(fdoc, "Build Native OST_Windows Custom Family", out pre))
                {
                    FamilyManager fm = fdoc.FamilyManager;
                    string desiredTypeName = string.Format(CultureInfo.InvariantCulture, "{0}x{1}", Math.Round(widthMm), Math.Round(heightMm));
                    if (fm.CurrentType == null)
                    {
                        fm.NewType(desiredTypeName);
                    }
                    targetTypeName = fm.CurrentType != null ? fm.CurrentType.Name : desiredTypeName;

                    // 1. Resize native host-wall Opening via FamilyManager (strict priority order + mandatory readback!)
                    FamilyParameter fpW, fpH, fpS;
                    bool wSet = SetFamilyParamMM(fm, new[] { "宽度", "Width", "粗略宽度", "Rough Width" }, widthMm, out fpW);
                    bool hSet = SetFamilyParamMM(fm, new[] { "高度", "Height", "粗略高度", "Rough Height" }, heightMm, out fpH);
                    bool sSet = SetFamilyParamMM(fm, new[] { "默认窗台高度", "Default Sill Height", "窗台高度", "Sill Height" }, sillMm, out fpS);
                    sillParamWritten = sSet;
                    if (!wSet || fpW == null) errors.Add("Failed to set family opening Width parameter on template.");
                    if (!hSet || fpH == null) errors.Add("Failed to set family opening Height parameter on template.");
                    if (!sSet)
                    {
                        if (explicitSill)
                            errors.Add("Template has no writable Default Sill Height parameter for explicitly requested sill_height_mm=" + sillMm + "mm.");
                        else
                            warnings.Add("Template has no writable Default Sill Height parameter; sill offset applied only on geometry (sill_param_written=false).");
                    }
                    fdoc.Regenerate();

                    // Read back the EXACT FamilyParameters that were written (never silently pass if unreadable!)
                    FamilyType curFt = fm.CurrentType;
                    if (curFt != null)
                    {
                        if (fpW != null && curFt.AsDouble(fpW).HasValue)
                            actualWidthMm = Math.Round(RevitHelpers.ToMM(curFt.AsDouble(fpW).Value), 1);
                        if (fpH != null && curFt.AsDouble(fpH).HasValue)
                            actualHeightMm = Math.Round(RevitHelpers.ToMM(curFt.AsDouble(fpH).Value), 1);
                        if (fpS != null && curFt.AsDouble(fpS).HasValue)
                            actualSillMm = Math.Round(RevitHelpers.ToMM(curFt.AsDouble(fpS).Value), 1);
                    }
                    if (!actualWidthMm.HasValue)
                        errors.Add("Could not read back family opening Width parameter after setting it.");
                    else if (Math.Abs(actualWidthMm.Value - widthMm) > 2.0)
                        errors.Add(string.Format(CultureInfo.InvariantCulture, "Family opening width readback mismatch: requested {0}mm, actual {1}mm.", widthMm, actualWidthMm.Value));

                    if (!actualHeightMm.HasValue)
                        errors.Add("Could not read back family opening Height parameter after setting it.");
                    else if (Math.Abs(actualHeightMm.Value - heightMm) > 2.0)
                        errors.Add(string.Format(CultureInfo.InvariantCulture, "Family opening height readback mismatch: requested {0}mm, actual {1}mm.", heightMm, actualHeightMm.Value));

                    if (sSet)
                    {
                        if (!actualSillMm.HasValue)
                            errors.Add("Could not read back family Default Sill Height parameter after setting it.");
                        else if (Math.Abs(actualSillMm.Value - sillMm) > 2.0)
                            errors.Add(string.Format(CultureInfo.InvariantCulture, "Family sill height readback mismatch: requested {0}mm, actual {1}mm.", sillMm, actualSillMm.Value));
                    }

                    if (errors.Count > 0)
                    {
                        tx.RollBack();
                        return new Dictionary<string, object>
                        {
                            { "ok", false },
                            { "committed", false },
                            { "error", string.Join("; ", errors) },
                            { "actual_width_mm", actualWidthMm },
                            { "actual_height_mm", actualHeightMm },
                            { "actual_sill_height_mm", actualSillMm },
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

                        double p0x = -halfW, p0y = yExt;
                        double p1x = -halfW + splayX, p1y = yOut;
                        double p2x = halfW - splayX, p2y = yOut;
                        double p3x = halfW, p3y = yExt;

                        int frontCols = (cols >= 3) ? Math.Max(1, cols - 2) : Math.Max(1, cols);
                        BuildWindowFaceSash(fdoc, p0x, p0y, p1x, p1y, z0, z1, frameWMm, 75.0, 1, rows, frameMatId, glassMatId, ref solidCount);
                        BuildWindowFaceSash(fdoc, p1x, p1y, p2x, p2y, z0, z1, frameWMm, 75.0, frontCols, rows, frameMatId, glassMatId, ref solidCount);
                        BuildWindowFaceSash(fdoc, p2x, p2y, p3x, p3y, z0, z1, frameWMm, 75.0, 1, rows, frameMatId, glassMatId, ref solidCount);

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
                                    openedArched = (st.Commit() == TransactionStatus.Committed);
                                    if (!openedArched) warnings.Add("Arched wall opening SubTransaction did not commit; fell back to rectangular opening.");
                                }
                                catch (Exception exArch)
                                {
                                    if (st.GetStatus() == TransactionStatus.Started) st.RollBack();
                                    warnings.Add("Arched wall opening fallback to rectangular: " + exArch.Message);
                                }
                            }
                        }

                        BuildWindowFaceSash(fdoc, -halfW, 0.0, halfW, 0.0, z0, zSpring, frameWMm, 90.0, cols, Math.Max(1, rows - 1), frameMatId, glassMatId, ref solidCount);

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

                var allExts = new FilteredElementCollector(fdoc).OfClass(typeof(Extrusion)).Cast<Extrusion>().ToList();
                aliveExtrusions = allExts.Count;
                createdExtrusions = 0;
                validNewSolids = 0;
                Options geomOpt = new Options { DetailLevel = ViewDetailLevel.Fine, IncludeNonVisibleObjects = false };
                foreach (Extrusion extEl in allExts)
                {
                    if (baselineExtrusionIds.Contains(extEl.Id.IntegerValue)) continue;
                    createdExtrusions++;
                    try
                    {
                        GeometryElement ge = extEl.get_Geometry(geomOpt);
                        if (ge != null)
                        {
                            bool hasPositiveVol = false;
                            foreach (GeometryObject go in ge)
                            {
                                Solid s = go as Solid;
                                if (s != null && s.Volume > 1e-6) { hasPositiveVol = true; break; }
                            }
                            if (hasPositiveVol) validNewSolids++;
                        }
                    }
                    catch { }
                }
                if (famTxStatus != TransactionStatus.Committed || validNewSolids < expectedMinSolids)
                {
                    return new Dictionary<string, object>
                    {
                        { "ok", false },
                        { "committed", false },
                        { "error", validNewSolids < expectedMinSolids
                            ? string.Format("Custom window '{0}' produced only {1} valid positive-volume solids out of {2} new extrusions (template_baseline={3}, expected >= {4}).", style, validNewSolids, createdExtrusions, baselineExtrusions, expectedMinSolids)
                            : ("Family transaction failed: " + famTxStatus) },
                        { "solids_created", solidCount },
                        { "baseline_extrusions", baselineExtrusions },
                        { "created_extrusions", createdExtrusions },
                        { "valid_new_solids", validNewSolids },
                        { "committed_extrusions", aliveExtrusions },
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
                if (fdoc != null) fdoc.Close(false);
            }

            if (!File.Exists(outPath))
                return new Dictionary<string, object> { { "ok", false }, { "committed", false }, { "error", "Failed to save custom window .rfa to disk: " + outPath } };

            warnings.Add("Notice (fixed_geometry_per_type): Sash/frame solids are built at the requested width_mm x height_mm and not locked to RefPlanes. Editing Width/Height on this FamilySymbol later will resize the wall opening without resizing the sash — call revit_create_custom_window_rfa again for different dimensions.");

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
                            var famSyms = new List<FamilySymbol>();
                            foreach (ElementId sid in fam.GetFamilySymbolIds())
                            {
                                FamilySymbol s = doc.GetElement(sid) as FamilySymbol;
                                if (s != null) famSyms.Add(s);
                            }
                            FamilySymbol sym = famSyms.FirstOrDefault(s => !string.IsNullOrEmpty(targetTypeName) && string.Equals(s.Name, targetTypeName, StringComparison.OrdinalIgnoreCase))
                                ?? famSyms.FirstOrDefault();
                            if (sym != null)
                            {
                                if (sym.Category == null || sym.Category.Id.IntegerValue != (int)BuiltInCategory.OST_Windows)
                                {
                                    errors.Add("Loaded symbol category is not OST_Windows.");
                                }
                                else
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
                                }
                            }
                        }
                        if (errors.Count > 0) tx.RollBack();
                        else loadTxStatus = tx.Commit();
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

            bool loadCommitted = !loadIntoProject || (loadTxStatus == TransactionStatus.Committed && loaded && symbolId > 0);
            bool overallOk = (famTxStatus == TransactionStatus.Committed) && validNewSolids >= expectedMinSolids && File.Exists(outPath)
                && errors.Count == 0 && loadCommitted;

            return new Dictionary<string, object>
            {
                { "ok", overallOk },
                { "committed", loadIntoProject ? (loadTxStatus == TransactionStatus.Committed) : true },
                { "saved_to_disk", File.Exists(outPath) },
                { "category", "OST_Windows" },
                { "parametric_mode", "fixed_geometry_per_type" },
                { "style", style },
                { "rfa_path", outPath },
                { "template_used", Path.GetFileName(tplPath) },
                { "family_name", loadedFamilyName },
                { "symbol_id", loaded ? symbolId : -1 },
                { "succeeded_ids", loaded && symbolId > 0 ? new List<int> { symbolId } : new List<int>() },
                { "symbol_name", loaded ? symbolName : null },
                { "type_mark", typeMark },
                { "loaded", loaded },
                { "width_mm", actualWidthMm },
                { "height_mm", actualHeightMm },
                { "sill_height_mm", actualSillMm },
                { "requested_sill_height_mm", sillMm },
                { "sill_param_written", sillParamWritten },
                { "protrusion_mm", (style == "bay_3sided" || style == "bay_rect") ? protrusionMm : 0.0 },
                { "arched_opening", openedArched },
                { "solids_created", solidCount },
                { "baseline_extrusions", baselineExtrusions },
                { "created_extrusions", createdExtrusions },
                { "valid_new_solids", validNewSolids },
                { "committed_extrusions", aliveExtrusions },
                { "warnings", warnings },
                { "failure_errors", errors }
            };
        }
    }
}

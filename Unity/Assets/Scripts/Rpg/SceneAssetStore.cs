using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json;

namespace EchoCradle.Rpg
{
    /// <summary>Plain-data index row: appearance key → content hash plus provenance. No Unity objects.</summary>
    public sealed class SceneAssetIndexEntry
    {
        public const string StatusReady = "ready";
        public const string StatusFailed = "failed";

        public string Key { get; set; } = "";
        public string Status { get; set; } = "";
        public string Kind { get; set; } = "";
        public string Prompt { get; set; } = "";
        public string NegativePrompt { get; set; } = "";
        public uint Seed { get; set; }
        public string Sha256 { get; set; } = "";
        public int ByteLength { get; set; }
        public string ImageSha256 { get; set; } = "";
        public string ImagePipelineId { get; set; } = "";
        public string MeshPipelineId { get; set; } = "";
        public string Backend { get; set; } = "";
        public string ModelRevision { get; set; } = "";
        public double ImageSeconds { get; set; }
        public double MeshSeconds { get; set; }
        public int Attempts { get; set; }
        public string LastError { get; set; } = "";
        public string UpdatedUtc { get; set; } = "";

        // Characters only: the rigged, animated version of the static mesh (Sha256).
        public string AnimatedSha256 { get; set; } = "";
        public string AnimationPipelineId { get; set; } = "";
        public double AnimationSeconds { get; set; }
        public int AnimationAttempts { get; set; }
        public string AnimationError { get; set; } = "";

        public bool IsAnimated => !string.IsNullOrEmpty(AnimatedSha256);
    }

    internal sealed class SceneAssetIndexDocument
    {
        public int SchemaVersion { get; set; } = 1;
        public List<SceneAssetIndexEntry> Entries { get; set; } = new List<SceneAssetIndexEntry>();
    }

    /// <summary>
    /// Per-story content-addressed asset folder next to the saves:
    /// <c>&lt;slot&gt;/assets/scene/{index.json, glb/&lt;sha256&gt;.glb, png/&lt;sha256&gt;.png}</c>.
    /// Snapshots under the same slot share it, so save history keeps its assets. Thread-safe.
    /// Files are written atomically and re-verified by hash on read.
    /// </summary>
    public sealed class SceneAssetStore
    {
        public const int MaxGlbBytes = 32 * 1024 * 1024;
        public const int MaxPngBytes = 32 * 1024 * 1024;

        private readonly object _sync = new object();
        private readonly Dictionary<string, SceneAssetIndexEntry> _entries =
            new Dictionary<string, SceneAssetIndexEntry>(StringComparer.Ordinal);

        public string Folder { get; }
        public string IndexPath => Path.Combine(Folder, "index.json");

        public SceneAssetStore(string slotFolder)
        {
            if (string.IsNullOrWhiteSpace(slotFolder)) throw new ArgumentException("Slot folder is required.", nameof(slotFolder));
            Folder = Path.Combine(WorldRepository.ResolveStorySlotFolder(slotFolder), "assets", "scene");
        }

        /// <summary>Reads index.json if present. A corrupt index is treated as empty (assets regenerate).</summary>
        public void Load()
        {
            lock (_sync)
            {
                _entries.Clear();
                if (!File.Exists(IndexPath)) return;
                SceneAssetIndexDocument doc;
                try
                {
                    doc = JsonConvert.DeserializeObject<SceneAssetIndexDocument>(File.ReadAllText(IndexPath, Encoding.UTF8));
                }
                catch (JsonException)
                {
                    return;
                }
                if (doc?.Entries == null || doc.SchemaVersion != 1) return;
                foreach (SceneAssetIndexEntry e in doc.Entries)
                {
                    if (e == null || !IsHex64(e.Key)) continue;
                    if (e.Status == SceneAssetIndexEntry.StatusReady && !IsHex64(e.Sha256)) continue;
                    if (!string.IsNullOrEmpty(e.AnimatedSha256) && !IsHex64(e.AnimatedSha256)) e.AnimatedSha256 = "";
                    _entries[e.Key] = e;
                }
            }
        }

        public int Count
        {
            get { lock (_sync) return _entries.Count; }
        }

        public bool TryGet(string key, out SceneAssetIndexEntry entry)
        {
            lock (_sync)
            {
                if (key != null && _entries.TryGetValue(key, out SceneAssetIndexEntry found))
                {
                    entry = Copy(found);
                    return true;
                }
                entry = null;
                return false;
            }
        }

        public List<SceneAssetIndexEntry> Snapshot()
        {
            lock (_sync)
            {
                var list = new List<SceneAssetIndexEntry>(_entries.Count);
                foreach (SceneAssetIndexEntry e in _entries.Values) list.Add(Copy(e));
                return list;
            }
        }

        public string GlbPath(string sha256) => Path.Combine(Folder, "glb", RequireHex(sha256) + ".glb");
        public string PngPath(string sha256) => Path.Combine(Folder, "png", RequireHex(sha256) + ".png");

        /// <summary>Stores bytes content-addressed, then publishes the ready row. Returns the GLB hash.</summary>
        public string StoreReady(SceneAssetIndexEntry entry, byte[] glb, byte[] png)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));
            if (!IsHex64(entry.Key)) throw new ArgumentException("Appearance key must be sha256 hex.", nameof(entry));
            if (glb == null || glb.Length == 0 || glb.Length > MaxGlbBytes) throw new InvalidDataException("GLB size out of range.");
            string sha = SceneAppearance.Sha256Hex(glb);
            WriteContentAddressed(GlbPath(sha), glb);
            string imageSha = "";
            if (png != null && png.Length > 0 && png.Length <= MaxPngBytes)
            {
                imageSha = SceneAppearance.Sha256Hex(png);
                WriteContentAddressed(PngPath(imageSha), png);
            }
            lock (_sync)
            {
                SceneAssetIndexEntry row = Copy(entry);
                row.Status = SceneAssetIndexEntry.StatusReady;
                row.Sha256 = sha;
                row.ByteLength = glb.Length;
                row.ImageSha256 = imageSha;
                row.LastError = "";
                row.UpdatedUtc = DateTime.UtcNow.ToString("O");
                _entries[row.Key] = row;
                WriteIndexLocked();
            }
            return sha;
        }

        /// <summary>Automated play-tests: gives <paramref name="request"/> the stored model(s) of another appearance.</summary>
        public bool Reuse(string sourceKey, AppearanceRequest request)
        {
            lock (_sync)
            {
                if (!_entries.TryGetValue(sourceKey ?? "", out SceneAssetIndexEntry source) ||
                    source.Status != SceneAssetIndexEntry.StatusReady)
                    return false;
                SceneAssetIndexEntry row = Copy(source);
                row.Key = request.Key;
                row.Kind = request.Kind.ToString();
                row.Prompt = request.Prompt;
                row.NegativePrompt = request.NegativePrompt;
                row.Seed = request.Seed;
                _entries[row.Key] = row;
                WriteIndexLocked();
                return true;
            }
        }

        /// <summary>Records a failed attempt; returns the persisted attempt count.</summary>
        public int RecordFailure(AppearanceRequest request, string error)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            lock (_sync)
            {
                _entries.TryGetValue(request.Key, out SceneAssetIndexEntry existing);
                if (existing != null && existing.Status == SceneAssetIndexEntry.StatusReady)
                    return existing.Attempts;
                var row = new SceneAssetIndexEntry
                {
                    Key = request.Key,
                    Status = SceneAssetIndexEntry.StatusFailed,
                    Kind = request.Kind.ToString(),
                    Prompt = request.Prompt,
                    NegativePrompt = request.NegativePrompt,
                    Seed = request.Seed,
                    Attempts = (existing?.Attempts ?? 0) + 1,
                    LastError = error == null ? "" : (error.Length > 300 ? error.Substring(0, 300) : error),
                    UpdatedUtc = DateTime.UtcNow.ToString("O")
                };
                _entries[row.Key] = row;
                WriteIndexLocked();
                return row.Attempts;
            }
        }

        /// <summary>
        /// Stores the animated GLB of a ready character row. False when the row is gone or
        /// now points at another mesh (regenerated meanwhile): the result is then dropped.
        /// </summary>
        public bool StoreAnimation(string key, string staticSha256, byte[] glb, string pipelineId, double seconds)
        {
            if (glb == null || glb.Length == 0 || glb.Length > MaxGlbBytes) throw new InvalidDataException("GLB size out of range.");
            string sha = SceneAppearance.Sha256Hex(glb);
            lock (_sync)
            {
                if (!IsCurrent(key, staticSha256, out SceneAssetIndexEntry row)) return false;
                WriteContentAddressed(GlbPath(sha), glb);
                row.AnimatedSha256 = sha;
                row.AnimationPipelineId = pipelineId ?? "";
                row.AnimationSeconds = seconds;
                row.AnimationAttempts++;
                row.AnimationError = "";
                row.UpdatedUtc = DateTime.UtcNow.ToString("O");
                WriteIndexLocked();
                return true;
            }
        }

        /// <summary>Records a failed animation attempt (or drops a stored animation that no longer imports).</summary>
        public int RecordAnimationFailure(string key, string staticSha256, string error)
        {
            lock (_sync)
            {
                if (!IsCurrent(key, staticSha256, out SceneAssetIndexEntry row)) return 0;
                row.AnimatedSha256 = "";
                row.AnimationAttempts++;
                row.AnimationError = error == null ? "" : (error.Length > 300 ? error.Substring(0, 300) : error);
                row.UpdatedUtc = DateTime.UtcNow.ToString("O");
                WriteIndexLocked();
                return row.AnimationAttempts;
            }
        }

        /// <summary>Drops a stored animation whose file vanished or failed its hash (not counted as an attempt).</summary>
        public void ForgetAnimation(string key, string staticSha256)
        {
            lock (_sync)
            {
                if (!IsCurrent(key, staticSha256, out SceneAssetIndexEntry row) || !row.IsAnimated) return;
                row.AnimatedSha256 = "";
                row.UpdatedUtc = DateTime.UtcNow.ToString("O");
                WriteIndexLocked();
            }
        }

        private bool IsCurrent(string key, string staticSha256, out SceneAssetIndexEntry row)
        {
            row = null;
            return key != null && _entries.TryGetValue(key, out row) && row.Status == SceneAssetIndexEntry.StatusReady &&
                   string.Equals(row.Sha256, staticSha256, StringComparison.Ordinal);
        }

        /// <summary>Reads and hash-verifies a stored GLB. Throws when missing or corrupt.</summary>
        public byte[] ReadVerifiedGlb(string sha256)
        {
            string path = GlbPath(sha256);
            var info = new FileInfo(path);
            if (!info.Exists || info.Length == 0 || info.Length > MaxGlbBytes)
                throw new FileNotFoundException("Stored scene asset is missing or out of range.", path);
            byte[] bytes = File.ReadAllBytes(path);
            if (!string.Equals(SceneAppearance.Sha256Hex(bytes), sha256, StringComparison.Ordinal))
                throw new InvalidDataException("Stored scene asset failed its hash check.");
            return bytes;
        }

        /// <summary>Drops a ready row whose file vanished or failed its hash so it can regenerate.</summary>
        public void Forget(string key)
        {
            lock (_sync)
            {
                if (key != null && _entries.Remove(key)) WriteIndexLocked();
            }
        }

        private void WriteIndexLocked()
        {
            Directory.CreateDirectory(Folder);
            var doc = new SceneAssetIndexDocument();
            var keys = new List<string>(_entries.Keys);
            keys.Sort(StringComparer.Ordinal);
            foreach (string k in keys) doc.Entries.Add(_entries[k]);
            string text = JsonConvert.SerializeObject(doc, Formatting.Indented);
            string temp = IndexPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, text, new UTF8Encoding(false));
                if (File.Exists(IndexPath)) File.Replace(temp, IndexPath, null);
                else File.Move(temp, IndexPath);
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
        }

        private static void WriteContentAddressed(string path, byte[] bytes)
        {
            // Skip only an intact copy; a same-length corrupt file is rewritten.
            if (File.Exists(path) && new FileInfo(path).Length == bytes.Length &&
                string.Equals(SceneAppearance.Sha256Hex(File.ReadAllBytes(path)), SceneAppearance.Sha256Hex(bytes), StringComparison.Ordinal))
                return;
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
        }

        private static SceneAssetIndexEntry Copy(SceneAssetIndexEntry e) =>
            JsonConvert.DeserializeObject<SceneAssetIndexEntry>(JsonConvert.SerializeObject(e));

        private static string RequireHex(string sha256)
        {
            if (!IsHex64(sha256)) throw new ArgumentException("Expected a sha256 hex digest.", nameof(sha256));
            return sha256;
        }

        public static bool IsHex64(string value)
        {
            if (value == null || value.Length != 64) return false;
            foreach (char c in value)
                if (!(c >= '0' && c <= '9') && !(c >= 'a' && c <= 'f')) return false;
            return true;
        }
    }
}

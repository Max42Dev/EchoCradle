using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json;

namespace EchoCradle.Rpg
{
    /// <summary>
    /// The files of one save folder. It knows what they hold, so that saving touches only what changed: a list
    /// that only grows gets its new lines added, any other file is written again only if its text is different.
    /// Not thread safe; <see cref="WorldRepository"/> calls it under its lock.
    /// </summary>
    public sealed class SaveFiles
    {
        private static readonly JsonSerializerSettings JsonSettings = new JsonSerializerSettings
        {
            Formatting = Formatting.Indented,
            NullValueHandling = NullValueHandling.Include
        };
        private static readonly Encoding Utf8 = new UTF8Encoding(false);

        private readonly string _root;
        private readonly Dictionary<string, string> _texts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        /// <summary>How many lines of each growing list are on disk.</summary>
        private readonly Dictionary<string, int> _lines = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private readonly Action<SaveChange> _changed;

        /// <param name="changed">Told about every file that changed, with what is new in it.</param>
        public SaveFiles(string root, Action<SaveChange> changed = null)
        {
            _root = root;
            _changed = changed;
        }

        /// <summary>Files written, added to or deleted since the start.</summary>
        public int Changes { get; private set; }

        // ---------------- Reading ----------------

        public bool Exists(string file) => File.Exists(PathOf(file));

        /// <summary>The record in a file, or null when the file holds none.</summary>
        public T Read<T>(string file) where T : class
        {
            string text = File.ReadAllText(PathOf(file), Encoding.UTF8);
            _texts[file] = text;
            return JsonConvert.DeserializeObject<T>(text);
        }

        public IEnumerable<T> ReadFolder<T>(string folder) where T : class
        {
            _folders.Add(folder + ".json");
            foreach (string path in Directory.GetFiles(PathOf(folder), "*.json"))
                if (Read<T>(folder + "/" + Path.GetFileName(path)) is T record) yield return record;
        }

        public void ReadLines<T>(string file, List<T> records) where T : class
        {
            if (!Exists(file)) return;
            string text = File.ReadAllText(PathOf(file), Encoding.UTF8);
            string[] lines = text.Split('\n');
            // Behind the last line break is nothing, or a line that was cut off when the computer stopped while writing.
            for (int i = 0; i < lines.Length - 1; i++)
                if (!string.IsNullOrWhiteSpace(lines[i]) && JsonConvert.DeserializeObject<T>(lines[i]) is T record) records.Add(record);
            if (lines[lines.Length - 1].Length == 0) _lines[file] = records.Count; // Else the next save writes it new.
        }

        /// <summary>All files as they are now.</summary>
        public List<SaveChange> Everything()
        {
            List<SaveChange> all = _texts.Select(t => new SaveChange { File = t.Key, Text = t.Value }).ToList();
            foreach (string file in _lines.Keys)
                if (Exists(file)) all.Add(new SaveChange { File = file, Text = File.ReadAllText(PathOf(file), Encoding.UTF8), From = 0 });
            return all;
        }

        // ---------------- Writing ----------------

        public void Write(string file, object record) => WriteText(file, JsonConvert.SerializeObject(record, JsonSettings));

        /// <summary>One file for each record; files of records that are gone are deleted.</summary>
        public void WriteFolder<T>(string folder, IReadOnlyDictionary<string, T> records, Func<T, string> idOf)
        {
            DeleteOthers(folder, ".json", records.Keys);
            foreach (T record in records.Values) Write(folder + "/" + FileName(idOf(record)) + ".json", record);
        }

        /// <summary>A list whose entries never change: only the new ones are written, behind the others.</summary>
        public void WriteLines<T>(string file, IReadOnlyList<T> records)
        {
            bool known = _lines.TryGetValue(file, out int onDisk) && onDisk <= records.Count;
            if (known && onDisk == records.Count) return;
            if (!known) onDisk = 0;
            var text = new StringBuilder();
            for (int i = onDisk; i < records.Count; i++)
                text.Append(JsonConvert.SerializeObject(records[i], Formatting.None)).Append('\n');
            _lines.Remove(file); // If writing fails, the next save writes the whole file.
            if (known && onDisk > 0) File.AppendAllText(PathOf(file), text.ToString(), Utf8);
            else Replace(file, text.ToString());
            _lines[file] = records.Count;
            Changes++;
            _changed?.Invoke(new SaveChange { File = file, Text = text.ToString(), From = onDisk });
        }

        public void WriteLinesFolder<T>(string folder, IReadOnlyDictionary<string, T> records, Func<T, string> idOf, Func<T, IReadOnlyList<object>> linesOf)
        {
            DeleteOthers(folder, ".ndjson", records.Keys);
            foreach (T record in records.Values) WriteLines(LinesFile(folder, idOf(record)), linesOf(record));
        }

        public static string LinesFile(string folder, string id) => folder + "/" + FileName(id) + ".ndjson";

        private void WriteText(string file, string text)
        {
            if (_texts.TryGetValue(file, out string onDisk) && onDisk == text) return;
            _texts.Remove(file);
            Replace(file, text);
            _texts[file] = text;
            Changes++;
            _changed?.Invoke(new SaveChange { File = file, Text = text });
        }

        /// <summary>Either the old or the new file is there, never half of one.</summary>
        private void Replace(string file, string text)
        {
            string path = PathOf(file);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, text, Utf8);
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
        }

        private void DeleteOthers(string folder, string ending, IEnumerable<string> ids)
        {
            var keep = new HashSet<string>(ids.Select(id => folder + "/" + FileName(id) + ending), StringComparer.OrdinalIgnoreCase);
            List<string> others;
            if (_folders.Add(folder + ending)) // What is in there is not known yet.
            {
                Directory.CreateDirectory(PathOf(folder));
                others = Directory.GetFiles(PathOf(folder), "*" + ending).Select(p => folder + "/" + Path.GetFileName(p)).Where(f => !keep.Contains(f)).ToList();
            }
            else
                others = _texts.Keys.Concat(_lines.Keys).Where(f => f.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase) &&
                    f.EndsWith(ending, StringComparison.OrdinalIgnoreCase) && !keep.Contains(f)).ToList();
            foreach (string file in others)
            {
                File.Delete(PathOf(file));
                _texts.Remove(file);
                _lines.Remove(file);
                Changes++;
                _changed?.Invoke(new SaveChange { File = file });
            }
        }

        private string PathOf(string file) => Path.Combine(_root, file.Replace('/', Path.DirectorySeparatorChar));

        public static string FileName(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return "unnamed";
            var sb = new StringBuilder(id.Length);
            foreach (char c in id)
                sb.Append((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '.' || c == '-' || c == '_' ? c : '_');
            return sb.ToString();
        }
    }
}

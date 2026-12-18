// Where converted files belong in the game.  The window writes what was dropped as it was dropped (Tees\,
// not char\monster\Tees\), but going back, the game's folder counts: texture names in an .smd and the
// path checksum of an .inx are made from it.  So every output folder / file is remembered with the
// game path it came from: %APPDATA%\PT_SMD2ASE\folders.txt, "output path <tab> path in the game".
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace PTSmd
{
    public static class GameFolders
    {
        const int Keep = 2000;
        static readonly object gate = new object();
        static List<KeyValuePair<string, string>> list;          // newest last
        static Dictionary<string, string> map;

        static string Store
        {
            get
            {
                // (PT_ROSETTA_DATA: another folder, for tests)
                string d = Environment.GetEnvironmentVariable("PT_ROSETTA_DATA");
                if (string.IsNullOrEmpty(d)) d = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PT_SMD2ASE");
                return Path.Combine(d, "folders.txt");
            }
        }

        static string Norm(string p) => Path.GetFullPath(p).TrimEnd('\\', '/');

        static void Load()
        {
            if (list != null) return;
            list = new List<KeyValuePair<string, string>>();
            try
            {
                if (File.Exists(Store))
                    foreach (var l in File.ReadAllLines(Store, Encoding.UTF8))
                    {
                        int t = l.IndexOf('\t');
                        if (t > 0) list.Add(new KeyValuePair<string, string>(l.Substring(0, t), l.Substring(t + 1)));
                    }
            }
            catch (Exception) { }
            Index();
        }

        static void Index()
        {
            map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in list) map[e.Key] = e.Value;
        }

        /// <summary>Output path (a folder or a file) -> its path in the game ("" = the game folder itself);
        /// null: not from a game folder, an earlier entry is forgotten.</summary>
        public static void Remember(IEnumerable<KeyValuePair<string, string>> entries)
        {
            lock (gate)
            {
                list = null;                                     // (another window may have written it)
                Load();
                bool changed = false;
                foreach (var e in entries)
                {
                    string k = Norm(e.Key);
                    if (map.TryGetValue(k, out string had) ? had == e.Value : e.Value == null) continue;
                    list.RemoveAll(x => string.Equals(x.Key, k, StringComparison.OrdinalIgnoreCase));
                    if (e.Value != null) list.Add(new KeyValuePair<string, string>(k, e.Value));
                    changed = true;
                }
                if (!changed) return;
                if (list.Count > Keep) list.RemoveRange(0, list.Count - Keep);
                Index();
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(Store));
                    File.WriteAllLines(Store, list.Select(x => x.Key + "\t" + x.Value), new UTF8Encoding(false));
                }
                catch (Exception) { }
            }
        }

        /// <summary>The path in the game of a file or folder below a remembered one, or null.</summary>
        public static string Find(string path)
        {
            lock (gate)
            {
                Load();
                if (map.Count == 0) return null;
                try
                {
                    string p = Norm(path);
                    for (string d = p; !string.IsNullOrEmpty(d); d = Path.GetDirectoryName(d))
                        if (map.TryGetValue(d, out string g))
                            return d.Length == p.Length ? g : Path.Combine(g, p.Substring(d.Length).TrimStart('\\'));
                }
                catch (Exception) { }                            // (not a path)
                return null;
            }
        }

        /// <summary>Read the list again at the next use (another program may have changed it).</summary>
        public static void Refresh() { lock (gate) list = null; }
    }
}

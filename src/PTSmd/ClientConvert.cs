// Whole-client conversion: drop the Priston Tale folder in, get every file in a form other tools
// read, in the same folder layout:
//
//   <out>\...\*.ase            models and maps (.smd)                      (Converter)
//   <out>\...\*.bmp / *.tga    textures with their header restored         (Textures)
//   <out>\...\*.wav            sound effects playable again (JODO -> RIFF); music (.bgm) as Name.bgm.wav
//   <out>\...\*.inf .ini ...   Korean text as UTF-8
//   <out>\...\*.ini/.inf/.in   model info rebuilt from every compiled .inx (motion frames, key
//                              events, LODs ...), as UTF-8
//   <out>\_server\...          the model info text files again in the game's own Korean code page
//                              (CP949): the form the server and the game's tools read
//
// ToGame() goes the other way for edited files: .ini/.inf/.in -> .inx, .wav -> the client's
// sound header, .bmp/.tga -> the client's texture header, UTF-8 text -> CP949.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

namespace PTSmd
{
    public class ClientSettings
    {
        public string OutDir = "client_out";
        public bool Models = true;          // .smd -> .ase
        public bool Textures = true;        // .bmp / .tga
        public bool Sounds = true;          // .wav / .bgm
        public bool Text = true;            // CP949 text -> UTF-8
        public bool ModelInfo = true;       // .inx -> .ini / .inf / .in
        public bool ServerCopy = true;      // <out>\_server\ CP949 model info
        public bool CopyOther;              // copy everything else unchanged
        public int TextCodePage = 949;      // the client's text (not model info: that is 949 in every client)
        public ConvertOptions Template = new ConvertOptions();
    }

    public class ClientResult
    {
        public int Models, Textures, Sounds, Texts, ModelInfos, Copied, Failed, Skipped;
        public int Files;
        public TimeSpan Elapsed;
        public bool Cancelled;
        public string ServerDir, MissingReport;
        public Dictionary<string, SortedSet<string>> Missing = new Dictionary<string, SortedSet<string>>();
        public HashSet<string> Left = new HashSet<string>(StringComparer.OrdinalIgnoreCase);     // textures the .ase use where they are

        public List<string> SummaryParts()
        {
            var o = new List<string> { L.T("kind.models", Models), L.T("kind.textures", Textures), L.T("kind.sounds", Sounds),
                                       L.T("kind.texts", Texts), L.T("kind.infos", ModelInfos) };
            if (Copied > 0) o.Add(L.T("kind.copied", Copied));
            if (Failed > 0) o.Add(L.T("kind.failed", Failed));
            return o;
        }
        public string Summary() => string.Join(", ", SummaryParts());
    }

    public static class ClientConvert
    {
        public static readonly string[] TextExtensions = { ".inf", ".ini", ".in", ".sin", ".msg", ".txt", ".lua", ".part", ".cht" };
        static readonly string[] ModelInfoExtensions = { ".ini", ".inf", ".in" };
        public const string ServerFolder = "_server";

        static bool IsTextExt(string ext) => Array.IndexOf(TextExtensions, ext) >= 0;

        /// <summary>Folders found right inside a game folder.</summary>
        static readonly string[] TopFolders = { "char", "field", "image", "effect", "wav", "sky", "rain", "weapons", "cselect", "startimage" };
        static bool IsTopFolder(string d) => Array.Exists(TopFolders, t => string.Equals(Path.GetFileName(d), t, StringComparison.OrdinalIgnoreCase));

        /// <summary>True when the folder looks like a game client (has at least two of char, field, image, wav ...).</summary>
        public static bool LooksLikeClient(string dir) => Directory.Exists(dir) && Converter.LooksLikeClient(Path.GetFullPath(dir).TrimEnd('\\', '/'));

        static List<string> AllFiles(string root)
        {
            var o = new List<string>();
            var stack = new Stack<string>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                string d = stack.Pop();
                string[] fs, ds;
                try { fs = Directory.GetFiles(d); ds = Directory.GetDirectories(d); }
                catch (Exception) { continue; }
                Array.Sort(fs, StringComparer.Ordinal);
                Array.Sort(ds, StringComparer.Ordinal);
                o.AddRange(fs);
                for (int i = ds.Length - 1; i >= 0; i--) stack.Push(ds[i]);
            }
            return o;
        }

        /// <summary>A file's path in the game: remembered from its conversion, else found from the folders it is in.</summary>
        static string GameRel(string path) => GameFolders.Find(path) ?? Rel(path, RootOf(path));

        /// <summary>The path in the game of something dropped, null when it is not in a game folder.</summary>
        static string KnownRel(string p)
        {
            string g = GameFolders.Find(p);
            if (g != null) return g;
            string root = RootOf(p).TrimEnd('\\', '/');
            if (string.Equals(root, p, StringComparison.OrdinalIgnoreCase)) return LooksLikeClient(p) ? "" : null;
            string rel = Converter.RelPath(p, root);
            return rel != null && (Directory.Exists(p) || rel.IndexOf('\\') >= 0) ? rel : null;
        }

        /// <summary>Output names for what is dropped: as dropped, "(2)" for a second one of the same name.</summary>
        static string Place(HashSet<string> used, string name)
        {
            string n = name, stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name);
            for (int i = 2; !used.Add(n); i++) n = stem + " (" + i + ")" + ext;
            return n;
        }

        static string FolderName(string dir)
        {
            string n = Path.GetFileName(dir);
            return string.IsNullOrEmpty(n) ? dir.Substring(0, 1) : n;                  // (a whole drive)
        }

        static string Rel(string path, string root) => Converter.RelPath(path, root) ?? Path.GetFileName(path);

        static void Write(string path, byte[] data)
        {
            string d = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(d)) Directory.CreateDirectory(d);
            File.WriteAllBytes(path, data);
        }

        /// <summary>The shipped .ini / .inf / .in an .inx was compiled from (any case), or null.</summary>
        static string ShippedSource(string inx, Dictionary<string, string> byLowerPath)
        {
            string stem = Path.Combine(Path.GetDirectoryName(inx) ?? "", Path.GetFileNameWithoutExtension(inx)).ToLowerInvariant();
            foreach (var e in ModelInfoExtensions)
                if (byLowerPath.TryGetValue(stem + e, out var p)) return p;
            return null;
        }

        /// <summary>The game folder a dropped file or folder belongs to (its paths below it are kept):
        /// the nearest folder that looks like a game folder (the game folder, or a decoded copy of
        /// it; inside it are folders named like top ones - Effect\Sky\Field, image\Sinimage\Effect),
        /// else the folder above the nearest char / Field / wav ... (a copy of single folders).</summary>
        public static string RootOf(string input)
        {
            string p = Path.GetFullPath(input).TrimEnd('\\', '/');
            string start = Directory.Exists(p) ? p : Path.GetDirectoryName(p);
            for (string d = start; d != null; d = Path.GetDirectoryName(d))
                if (LooksLikeClient(d)) return d;
            for (string d = start; d != null; d = Path.GetDirectoryName(d))
                if (IsTopFolder(d)) return Path.GetDirectoryName(d) ?? d;
            return start;
        }

        public enum FileKind { Other, Model, Texture, Sound, Text, ModelInfo, Skip }

        public static FileKind KindOf(string path)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            switch (ext)
            {
                case ".smd": return FileKind.Model;
                case ".smb": return FileKind.Skip;                 // (bones: read with their .smd)
                case ".bmp": case ".tga": return FileKind.Texture;
                case ".wav": case ".bgm": return FileKind.Sound;
                case ".inx": return FileKind.ModelInfo;
            }
            return IsTextExt(ext) ? FileKind.Text : FileKind.Other;
        }

        /// <summary>What a set of dropped files / folders holds.</summary>
        public sealed class Item
        {
            public string File, Root;                // the file, its game folder
            public string Rel;                       // its path in the game
            public string Out, Server;               // below the output folder: where it goes, its server copy
            public string Folder, FolderOut;         // the dropped folder it is in, and that one's place in the output
            public bool Alone;                       // dropped as a single file: only that file is written
            public FileKind Kind;
        }

        public sealed class Scan
        {
            public readonly List<Item> Files = new List<Item>();
            public bool AsDropped;
            public readonly Dictionary<FileKind, int> Count = new Dictionary<FileKind, int>();
            public readonly Dictionary<FileKind, long> Bytes = new Dictionary<FileKind, long>();
            public int this[FileKind k] => Count.TryGetValue(k, out int n) ? n : 0;
            public long BytesOf(FileKind k) => Bytes.TryGetValue(k, out long n) ? n : 0;
            /// <summary>Anything besides models and textures (what the plain .smd mode leaves out).</summary>
            public bool HasClientFiles => this[FileKind.Sound] + this[FileKind.Text] + this[FileKind.ModelInfo] > 0;
            public IEnumerable<string> Roots => Files.Select(f => f.Root).Distinct(StringComparer.OrdinalIgnoreCase);
        }

        /// <summary>asDropped: the output is what was dropped - a file as that file, a folder as that folder
        /// with everything in it; else files go below their game folder's layout (char\..., Field\...).</summary>
        public static Scan ScanInputs(IEnumerable<string> inputs, bool asDropped = false)
        {
            Converter.ClearClientCache();                 // (folders may have changed since the last run)
            GameFolders.Refresh();
            var sc = new Scan { AsDropped = asDropped };
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var input in inputs)
            {
                string root = RootOf(input);
                string p = Path.GetFullPath(input).TrimEnd('\\', '/');
                if (p.EndsWith(":")) p += "\\";
                bool dir = Directory.Exists(p);
                var list = dir ? AllFiles(p) : File.Exists(p) ? new List<string> { p } : new List<string>();
                string place = asDropped && list.Count > 0 ? Place(used, dir ? FolderName(p) : Path.GetFileName(p)) : null;
                foreach (var f in list)
                {
                    if (!seen.Add(f)) continue;
                    var it = new Item { File = f, Root = root, Rel = Rel(f, root), Kind = KindOf(f) };
                    if (asDropped)
                    {
                        string below = dir ? f.Substring(p.Length).TrimStart('\\') : null;
                        it.Rel = GameFolders.Find(f) ?? it.Rel;
                        it.Out = dir ? Path.Combine(place, below) : place;
                        it.Server = dir ? Path.Combine(place, ServerFolder, below) : Path.Combine(ServerFolder, place);
                        it.Folder = dir ? p : null;
                        it.FolderOut = dir ? place : null;
                        it.Alone = !dir;
                        if (!dir && f.EndsWith(".smb", StringComparison.OrdinalIgnoreCase)) it.Kind = FileKind.Model;   // (a class's motions)
                    }
                    else { it.Out = it.Rel; it.Server = Path.Combine(ServerFolder, it.Rel); }
                    sc.Files.Add(it);
                    sc.Count[it.Kind] = sc[it.Kind] + 1;
                    long len = 0;
                    try { len = new FileInfo(f).Length; } catch (Exception) { }
                    sc.Bytes[it.Kind] = sc.BytesOf(it.Kind) + len;
                }
            }
            return sc;
        }

        /// <summary>Convert a whole client folder (see the top of this file).</summary>
        public static ClientResult Run(string root, ClientSettings s, Action<int, int, string> onProgress, Action<string, bool> onLog,
                                       CancellationToken cancel = default(CancellationToken))
            => Run(ScanInputs(new[] { root }), s, onProgress, onLog, cancel);

        /// <summary>Convert what ScanInputs found: every file into OutDir, below its game folder's layout.</summary>
        public static ClientResult Run(Scan scan, ClientSettings s, Action<int, int, string> onProgress, Action<string, bool> onLog,
                                       CancellationToken cancel = default(CancellationToken))
        {
            var res = new ClientResult();
            var sw = Stopwatch.StartNew();
            string outDir = Path.GetFullPath(s.OutDir).TrimEnd('\\', '/');
            foreach (var root in scan.Roots.Where(x => !scan.AsDropped || LooksLikeClient(x)))
                if (outDir.StartsWith(root.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase) || string.Equals(outDir, root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    throw new ArgumentException(L.T("err.out_in_game", root));
            if (scan.AsDropped)
            {
                // (an output folder inside a dropped one: what is in it already is not a source)
                scan.Files.RemoveAll(it => it.Folder != null && Converter.RelPath(outDir, it.Folder) != null && Converter.RelPath(it.File, outDir) != null);
                foreach (var it in scan.Files)
                    if (it.Folder != null ? string.Equals(Path.Combine(outDir, it.FolderOut), it.Folder, StringComparison.OrdinalIgnoreCase)
                                          : string.Equals(Path.Combine(outDir, it.Out), it.File, StringComparison.OrdinalIgnoreCase) && it.Kind != FileKind.Model && it.Kind != FileKind.ModelInfo)
                        throw new ArgumentException(L.T("err.over_itself", it.Folder ?? it.File));
            }
            if (scan.AsDropped) RememberPlaces(scan, outDir);
            Textures.ClearCache();

            var files = scan.Files;
            res.Files = files.Count;
            var byLower = new Dictionary<string, string>();
            foreach (var f in files) byLower[f.File.ToLowerInvariant()] = f.File;
            // text files an .inx was compiled from are written by the .inx step
            var handledByInx = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (s.ModelInfo)
                foreach (var f in files)
                    if (f.Kind == FileKind.ModelInfo)
                    {
                        var src = ShippedSource(f.File, byLower);
                        if (src != null) handledByInx.Add(src);
                    }

            for (int i = 0; i < files.Count; i++)
            {
                if (cancel.IsCancellationRequested) { res.Cancelled = true; onLog?.Invoke(L.T("log.cancelled"), false); break; }
                var it = files[i];
                string f = it.File, rel = it.Rel;
                string ext = Path.GetExtension(f).ToLowerInvariant();
                string dst = Path.Combine(outDir, it.Out), sdst = Path.Combine(outDir, it.Server);
                onProgress?.Invoke(i, files.Count, it.Out);
                try
                {
                    switch (it.Kind)
                    {
                        case FileKind.Model:
                            if (!s.Models) { res.Skipped++; continue; }
                            ConvertModel(it, outDir, s, res, onLog);
                            break;
                        case FileKind.Texture:
                            if (!s.Textures) { res.Skipped++; continue; }
                            PTSmd.Textures.DecodeIfNeeded(f, dst);                        // (a model may have written it already)
                            res.Textures++;
                            break;
                        case FileKind.Sound:
                            if (!s.Sounds) { res.Skipped++; continue; }
                            // music (.bgm, already a plain wave) as Name.bgm.wav: plays anywhere, and goes back as .bgm
                            Write(ext == ".bgm" ? dst + ".wav" : dst, ClientFiles.DecodeWav(File.ReadAllBytes(f)));
                            res.Sounds++;
                            break;
                        case FileKind.ModelInfo:
                            if (!s.ModelInfo) { res.Skipped++; continue; }
                            if (ConvertInx(f, rel, Path.GetDirectoryName(dst), Path.GetDirectoryName(sdst), s, byLower, res) && res.ServerDir == null)
                                res.ServerDir = Path.Combine(outDir, it.FolderOut ?? "", ServerFolder);
                            break;
                        case FileKind.Text:
                            if (handledByInx.Contains(f)) continue;
                            if (!s.Text) { res.Skipped++; continue; }
                            byte[] d = File.ReadAllBytes(f);
                            if (!ClientFiles.IsText(d)) { if (s.CopyOther) { Write(dst, d); res.Copied++; } continue; }
                            bool info = Array.IndexOf(ModelInfoExtensions, ext) >= 0 && IsModelFolder(rel);
                            Write(dst, ClientFiles.TextToUtf8(d, info ? 949 : s.TextCodePage));
                            res.Texts++;
                            // model info that ships only as text (no .inx) is server data as well
                            if (s.ServerCopy && Array.IndexOf(ModelInfoExtensions, ext) >= 0 && IsModelFolder(rel))
                            {
                                Write(sdst, ClientFiles.TextToCp949(d));
                                if (res.ServerDir == null) res.ServerDir = Path.Combine(outDir, it.FolderOut ?? "", ServerFolder);
                            }
                            break;
                        case FileKind.Other:
                            if (s.CopyOther && !File.Exists(dst)) { Write(dst, File.ReadAllBytes(f)); res.Copied++; }
                            break;
                    }
                }
                catch (Exception e)
                {
                    res.Failed++;
                    onLog?.Invoke(string.Format("ERR  {0}: {1}", it.Out, e.Message), false);
                }
            }
            onProgress?.Invoke(files.Count, files.Count, "");
            if (res.Left.Count > 0) onLog?.Invoke("note " + L.T("log.tex_left", res.Left.Count), true);
            // (with folders dropped: into the folder; a single file comes alone)
            string listDir = scan.AsDropped ? files.Select(x => x.FolderOut).FirstOrDefault(x => x != null) : "";
            if (res.Missing.Count > 0 && listDir != null)
            {
                try
                {
                    Directory.CreateDirectory(Path.Combine(outDir, listDir));
                    res.MissingReport = Path.Combine(outDir, listDir, "missing_textures.txt");
                    File.WriteAllLines(res.MissingReport, res.Missing.OrderBy(k => k.Key, StringComparer.Ordinal)
                        .Select(k => k.Key + "\t(used by " + string.Join(", ", k.Value) + ")"));
                }
                catch (Exception) { res.MissingReport = null; }
            }
            res.Elapsed = sw.Elapsed;
            return res;
        }

        static void RememberPlaces(Scan scan, string outDir)
        {
            var e = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var it in scan.Files)
                if (it.Folder != null) { if (!e.ContainsKey(it.FolderOut)) e[it.FolderOut] = KnownRel(it.Folder); }
                else if (it.Kind == FileKind.Model || it.Kind == FileKind.ModelInfo || it.Kind == FileKind.Text)
                {
                    string g = KnownRel(it.File), x = it.Kind == FileKind.Model ? ".ase" : null;
                    if (it.Kind == FileKind.ModelInfo) try { x = ClientFiles.SourceExtension(it.Rel); } catch (Exception) { }
                    e[x != null ? Path.ChangeExtension(it.Out, x) : it.Out] = g != null && x != null ? Path.ChangeExtension(g, x) : g;
                }
            GameFolders.Remember(e.Select(k => new KeyValuePair<string, string>(Path.Combine(outDir, k.Key), k.Value)));
        }

        static bool IsModelFolder(string rel) => rel.StartsWith("char\\", StringComparison.OrdinalIgnoreCase);

        static void ConvertModel(Item it, string outDir, ClientSettings s, ClientResult res, Action<string, bool> onLog)
        {
            string f = it.File;
            var kind = Smd.KindOf(f);
            if (kind == SmdKind.Unknown) { res.Skipped++; return; }
            string outPath = Path.Combine(outDir, Path.ChangeExtension(it.Out, ".ase"));
            var t = s.Template;
            var opt = new ConvertOptions
            {
                GameRoot = it.Root,
                TextureOut = outDir,                 // textures land in their own place in the copy
                NoAnimFile = it.Alone,
                SplitCollision = t.SplitCollision, DropCollision = t.DropCollision, SplitObjects = t.SplitObjects,
                CompactMaterials = t.CompactMaterials, VertexColors = t.VertexColors,
                ClampColors = t.ClampColors, ColorScale = t.ColorScale,
                IncludeBones = t.IncludeBones, IncludeLights = t.IncludeLights,
                Animation = t.Animation, Lod = t.Lod,
                MissingTextures = res.Missing,
            };
            if (it.Out != it.Rel || it.Alone || it.Folder != null)
                // as dropped: textures in the dropped folder are decoded in their place there; the .ase points at
                // the game's own copy of all others (3ds Max and Blender: the plug-ins read those too)
                opt.TexturePlace = src =>
                {
                    string below = it.Folder != null && s.Textures ? Converter.RelPath(src, it.Folder) : null;
                    if (below == null) { res.Left.Add(src); return null; }
                    return Path.Combine(outDir, it.FolderOut, below);
                };
            var sc = Converter.ConvertFile(f, outPath, opt);
            res.Models++;
            onLog?.Invoke(string.Format("OK   {0,-6} {1}", sc.Kind, Path.ChangeExtension(it.Out, ".ase"))
                          + (sc.Kind == "stage" ? "  " + sc.VertexCount + " / " + AseToSmd.MaxVertices + " verts" : ""), true);
            if (sc.MissingBones && sc.Skeleton == null) onLog?.Invoke("     " + L.T("log.no_skeleton"), false);
            if (it.Alone && sc.AnimFile.Length > 0) onLog?.Invoke("note " + L.T("log.anim_left", sc.SkeletonFile), true);
        }

        /// <summary>rel: the .inx in the game; outDir / serverDir: the folders its text goes to.  True when
        /// a server copy was written.</summary>
        static bool ConvertInx(string f, string rel, string outDir, string serverDir, ClientSettings s,
                               Dictionary<string, string> byLower, ClientResult res)
        {
            byte[] inx = File.ReadAllBytes(f);
            var mi = ClientFiles.ReadInx(inx);
            string shipped = ShippedSource(f, byLower);
            string name;
            byte[] cp949;
            if (shipped != null)
            {
                // the shipped text wins when it still builds this .inx (some are older than it)
                byte[] raw = File.ReadAllBytes(shipped);
                string sname = Path.GetFileName(shipped);
                bool same = false;
                try { same = ClientFiles.CompileIni(ClientFiles.ReadText(raw), rel, mi.Layout.Rec).SequenceEqual(inx); }
                catch (Exception) { }
                if (same)
                {
                    if (s.Text) { Write(Path.Combine(outDir, sname), ClientFiles.TextToUtf8(raw)); res.Texts++; }
                    if (s.ServerCopy) Write(Path.Combine(serverDir, sname), ClientFiles.TextToCp949(raw));
                    res.ModelInfos++;
                    return s.ServerCopy;
                }
                // keep the shipped one beside the rebuilt one
                if (s.Text)
                {
                    string old = Path.Combine(outDir, Path.ChangeExtension(sname, ".shipped" + Path.GetExtension(sname)));
                    Write(old, ClientFiles.TextToUtf8(raw));
                    res.Texts++;
                }
                name = sname;
            }
            else name = Path.GetFileName(Path.ChangeExtension(f, ClientFiles.SourceExtension(rel)));
            string text = ClientFiles.InxToIni(mi, rel);
            cp949 = ClientFiles.CP.GetBytes(text);
            Write(Path.Combine(outDir, name), ClientFiles.TextToUtf8(cp949));
            if (s.ServerCopy) Write(Path.Combine(serverDir, name), cp949);
            res.ModelInfos++;
            return s.ServerCopy;
        }

        // ------------------------------------------------------------------------- back to the game
        public class ToGameResult
        {
            public int Inx, Sounds, Textures, Texts, Maps, Models, Failed, Notes;
            public bool Cancelled;
            public List<string> SummaryParts()
            {
                var o = new List<string> { L.T("kind.inx", Inx), L.T("kind.sounds", Sounds), L.T("kind.textures", Textures), L.T("kind.texts", Texts) };
                if (Models > 0) o.Insert(0, L.T("kind.models", Models));
                if (Maps > 0) o.Insert(0, L.T("kind.maps", Maps));
                if (Notes > 0) o.Add(L.T("kind.notes", Notes));
                if (Failed > 0) o.Add(L.T("kind.failed", Failed));
                return o;
            }
            public string Summary() => string.Join(", ", SummaryParts());
        }

        /// <summary>What ToGame works on: the files given, and every file below the folders given -
        /// except, inside a dropped folder, the decoder's own _server copy (its unedited model info
        /// would overwrite the edited ones), a game_format folder (earlier output),
        /// missing_textures.txt, and anything inside outDir.</summary>
        public static List<string> ToGameFiles(IEnumerable<string> inputs, string outDir)
            => ToGameItems(inputs, outDir, false).ConvertAll(i => i.File);

        static List<Item> ToGameItems(IEnumerable<string> inputs, string outDir, bool asDropped)
        {
            Converter.ClearClientCache();                 // (folders may have changed since the last run)
            GameFolders.Refresh();
            string od = Path.GetFullPath(outDir).TrimEnd('\\') + "\\";
            var files = new List<Item>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Add(string f, string placed, bool alone)
            {
                string rel = GameRel(f);
                if (seen.Add(f)) files.Add(new Item { File = f, Rel = rel, Out = asDropped ? placed : rel, Alone = alone && asDropped });
            }
            foreach (var p0 in inputs)
            {
                string p = Path.GetFullPath(p0).TrimEnd('\\');
                if (File.Exists(p)) { Add(p, asDropped ? Place(used, Path.GetFileName(p)) : null, true); continue; }
                if (!Directory.Exists(p)) continue;
                string place = asDropped ? Place(used, FolderName(p)) : null;
                if (asDropped) GameFolders.Remember(new[] { new KeyValuePair<string, string>(Path.Combine(outDir, place), KnownRel(p)) });
                foreach (var f in AllFiles(p))
                {
                    string rel = f.Substring(p.Length + 1);
                    if (rel.StartsWith(ServerFolder + "\\", StringComparison.OrdinalIgnoreCase) ||
                        rel.StartsWith("game_format\\", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(rel, "missing_textures.txt", StringComparison.OrdinalIgnoreCase) ||
                        f.StartsWith(od, StringComparison.OrdinalIgnoreCase)) continue;
                    Add(f, asDropped ? Path.Combine(place, rel) : null, false);
                }
            }
            return files;
        }

        /// <summary>Edited files -> the forms the client ships: .ini/.inf/.in also as .inx (CP949 text
        /// next to it), .wav with the client's sound header in the layout its loader reads (music,
        /// decoded as Name.bgm.wav: Name.bgm, a plain wave), .bmp/.tga in a form the game's loaders read with the client's
        /// texture header, other UTF-8 / UTF-16 text as CP949.  Files are written under outDir with
        /// the same layout below the game folder (found from char\, field\ ... in the path).
        /// layout: 172 (current clients) or 120 (2012 clients).  onLog gets "OK ..." lines and notes
        /// (what was repaired, or what the game will not read as intended).</summary>
        public static ToGameResult ToGame(IEnumerable<string> inputs, string outDir, Action<string, bool> onLog, int layout = 172,
                                          Action<int, int, string> onProgress = null, CancellationToken cancel = default(CancellationToken),
                                          int textCodePage = 949, bool asDropped = false)
        {
            if (layout != 120 && layout != 172) throw new ArgumentException(L.T("err.layout"));
            var r = new ToGameResult();
            var files = ToGameItems(inputs, outDir, asDropped);
            for (int i = 0; i < files.Count; i++)
            {
                if (cancel.IsCancellationRequested) { r.Cancelled = true; onLog?.Invoke(L.T("log.cancelled"), false); break; }
                var it = files[i];
                string f = it.File, rel = it.Rel;                         // (its path in the game)
                string ext = Path.GetExtension(f).ToLowerInvariant();
                string dst = Path.Combine(outDir, it.Out);
                onProgress?.Invoke(i, files.Count, it.Out);
                var notes = new List<string>();
                try
                {
                    if (asDropped && string.Equals(Path.GetFullPath(dst), f, StringComparison.OrdinalIgnoreCase)) throw new SmdException(L.T("err.over_itself", f));
                    if (ext == ".wav" || ext == ".bgm")
                    {
                        byte[] d = File.ReadAllBytes(f);
                        if (ext == ".bgm") Write(dst, ClientFiles.DecodeWav(d));                       // music: a plain wave
                        else if (f.EndsWith(".bgm.wav", StringComparison.OrdinalIgnoreCase))
                            Write(dst.Substring(0, dst.Length - 4), ClientFiles.DecodeWav(d));             // Name.bgm.wav -> Name.bgm
                        else Write(dst, ClientFiles.WavForGame(d, "JODO", notes));
                        r.Sounds++;
                    }
                    else if (ext == ".bmp" || ext == ".tga")
                    {
                        Write(dst, PTSmd.Textures.ForGame(File.ReadAllBytes(f), notes));
                        r.Textures++;
                    }
                    else if (ext == ".ase")
                    {
                        if (AseToSmd.LooksLikeStage(f, out string hint, Path.GetDirectoryName(rel)))
                        {
                            string smdRel = EncodeMap(f, rel, hint, outDir, asDropped ? it.Out : null, layout, notes, out int nv);
                            r.Maps++;
                            onLog?.Invoke("OK   " + smdRel + "  " + nv + " / " + AseToSmd.MaxVertices + " verts", true);
                        }
                        else
                        {
                            foreach (string built in EncodeModel(f, rel, outDir, asDropped ? it.Out : null, notes)) onLog?.Invoke("OK   " + built, true);
                            r.Models++;
                        }
                    }
                    else if (IsTextExt(ext))
                    {
                        byte[] raw = File.ReadAllBytes(f);
                        if (!ClientFiles.IsText(raw)) continue;
                        if (f.EndsWith(".shipped" + ext, StringComparison.OrdinalIgnoreCase)) continue;
                        // model info is in the Korean code page in every client; other text in the client's own
                        bool info = Array.IndexOf(ModelInfoExtensions, ext) >= 0 && IsModelInfo(raw);
                        int page = info ? 949 : textCodePage;
                        string text = ClientFiles.ReadText(raw, page);
                        byte[] cp = ClientFiles.TextToCp949(raw, page);
                        if (!ReferenceEquals(cp, raw))
                        {
                            var lost = ClientFiles.Unmappable(text, page);
                            if (lost.Count > 0)
                                notes.Add(L.T("note.unmappable", string.Join(" ", lost.Take(10).Select(c => "'" + c + "'")) + (lost.Count > 10 ? " ..." : "")));
                        }
                        if (!(info && it.Alone)) { Write(dst, cp); r.Texts++; }          // (a single .ini: just its .inx)
                        if (info)
                        {
                            string relInx = Path.ChangeExtension(rel, ".inx");
                            if (rel.IndexOf('\\') < 0)
                                notes.Add(L.T("note.no_game_folder"));
                            Write(Path.ChangeExtension(dst, ".inx"), ClientFiles.CompileIni(text, relInx, layout, null, null, notes.Add));
                            r.Inx++;
                            onLog?.Invoke("OK   " + Path.ChangeExtension(it.Out, ".inx"), true);
                        }
                    }
                    foreach (var n in notes) { r.Notes++; onLog?.Invoke(L.T("log.note", it.Out, n), false); }
                }
                catch (Exception e)
                {
                    r.Failed++;
                    onLog?.Invoke("ERR  " + it.Out + ": " + e.Message, false);
                }
            }
            onProgress?.Invoke(files.Count, files.Count, "");
            return r;
        }

        /// <summary>A map .ase -> .smd the way the game builds it (AseToSmd).  The textures are named with
        /// the game folder the .ase sits in (rel); outside a game folder, with the folder of the map it was
        /// decoded from (hint: our decoder and exporters name its materials "PT_village-2...").  The lighting
        /// is the map's own (an existing .smd of the same map in the output, else the client's setting).
        /// Returns the .smd's path below outDir.</summary>
        static string EncodeMap(string f, string rel, string hint, string outDir, string outRel, int layout, List<string> notes, out int vertices)
        {
            string name = Path.GetFileNameWithoutExtension(f);
            string dir = Path.GetDirectoryName(rel);
            if (string.IsNullOrEmpty(dir))
            {
                if (!AseToSmd.KnownMap(name, out dir, out _) && hint != null && AseToSmd.KnownMap(hint, out dir, out _))
                {
                    if (outRel == null) notes.Add(L.T("note.ase_named", hint + ".smd", name + ".ase"));
                    name = hint;
                }
                if (string.IsNullOrEmpty(dir)) dir = AseToSmd.GameDirFromBitmaps(f);
                if (string.IsNullOrEmpty(dir))
                {
                    dir = "field\\" + Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(f)));
                    notes.Add(L.T("note.ase_folder", dir + "\\"));
                }
            }
            else if (outRel != null && !AseToSmd.KnownMap(name, out _, out _) && AseToSmd.KnownMap(hint, out _, out _)) name = hint;
            // (outRel: the output keeps the name and folder the .ase was dropped with)
            string smdRel = outRel != null ? Path.ChangeExtension(outRel, ".smd") : Path.Combine(dir.TrimEnd('\\', '/'), name + ".smd");
            string dst = Path.Combine(outDir, smdRel);
            vertices = BuildMap(f, dir, name, dst, dst, layout, notes);
            return smdRel;
        }

        /// <summary>dir: the map's folder in the game; name: the map whose lighting it has, unless the
        /// existing .smd says it.  Returns the number of vertices.</summary>
        static int BuildMap(string f, string dir, string name, string existing, string dst, int layout, List<string> notes)
        {
            var o = new EncodeOptions { WideAreas = layout != 120, DataDir = dir.TrimEnd('\\', '/') + "\\" };
            if (!AseToSmd.ReadLighting(existing, o))
                AseToSmd.SetLighting(o, AseToSmd.KnownMap(name, out _, out bool b160) && b160);
            var er = AseToSmd.Stage(f, dst, o);
            if (er.WeldedVertices > 0) notes.Add(L.T("note.ase_welded", er.WeldedVertices, AseToSmd.MaxVertices - er.Vertices));
            if (er.TooManyFaces) notes.Add(L.T("note.ase_faces", er.Faces));
            if (er.BadFaces > 0) notes.Add(L.T("note.ase_badface", er.BadFaces));
            if (er.CrowdedFaces > AseToSmd.CrowdedLimit)
                notes.Add(L.T("note.ase_crowded", er.CrowdedFaces, Math.Round(er.CrowdedX).ToString(System.Globalization.CultureInfo.InvariantCulture),
                              Math.Round(er.CrowdedY).ToString(System.Globalization.CultureInfo.InvariantCulture)));
            return er.Vertices;
        }

        /// <summary>A model .ase -> .smd (+ .smb) the way the game builds it (AseToSmd.Model).  The .smb
        /// (bones and animation) is written when the .ase has its own animated skeleton: a monster with
        /// its animation inside, a motion file, a map prop on bones.  Armour and monsters on a shared
        /// skeleton file (our decoder names it in *PT_SKELETON) get the .smd only: their bones just
        /// place the skin.  Returns the files written, below outDir.</summary>
        static List<string> EncodeModel(string f, string rel, string outDir, string outRel, List<string> notes)
        {
            string name = Path.GetFileNameWithoutExtension(f);
            string dir = Path.GetDirectoryName(rel);
            if (string.IsNullOrEmpty(dir))
            {
                dir = AseToSmd.GameDirFromBitmaps(f);
                if (string.IsNullOrEmpty(dir))
                {
                    dir = Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(f)));
                    notes.Add(L.T("note.ase_folder", dir + "\\"));
                }
            }
            dir = dir.TrimEnd('\\', '/');
            string odir = outRel != null ? Path.GetDirectoryName(outRel) : dir;
            if (outRel != null) name = Path.GetFileNameWithoutExtension(outRel);
            return BuildModel(f, dir, name, Path.Combine(outDir, odir), notes).ConvertAll(n => Path.Combine(odir, n));
        }

        /// <summary>Writes name.smd (+ .smb) into dstDir; dir: the model's folder in the game.  Returns
        /// the names of the files written.</summary>
        static List<string> BuildModel(string f, string dir, string name, string dstDir, List<string> notes)
        {
            var o = new EncodeOptions { DataDir = dir.TrimEnd('\\', '/') + "\\" };
            AseToSmd.ModelParts(f, out bool bones, out bool skinned, out bool meshes);
            string skel = AseToSmd.SkeletonName(f), smbName = null;
            bool animated = AseToSmd.HasBoneAnimation(f);
            if (bones && !meshes) smbName = skel ?? name + ".smb";                       // (a motion / skeleton file)
            else if (bones && (skel == null ? animated : string.Equals(skel, name + ".smb", StringComparison.OrdinalIgnoreCase)))
                smbName = name + ".smb";
            var outl = new List<string>();
            var mr = AseToSmd.Model(f, meshes ? Path.Combine(dstDir, name + ".smd") : null, smbName != null ? Path.Combine(dstDir, smbName) : null, o);
            if (mr.WroteSmd) outl.Add(name + ".smd");
            if (mr.WroteSmb) outl.Add(smbName);
            if (mr.Unassigned > 0) notes.Add(L.T("note.ase_unassigned", mr.Unassigned));
            if (skinned && !bones) notes.Add(L.T("note.ase_nobones"));
            return outl;
        }

        // ------------------------------------------------------------------------- export from 3ds Max / Blender
        /// <summary>One .ase -> the .smd (+ .smb) named, for the plug-ins' "Game file" export: built as ENCODE
        /// does, but in the file the user chose.  Everything is built before anything is replaced; a file it
        /// replaces is kept as name.bak (the first one: the original).  textures: the .ase's textures go
        /// next to it in the game's form - only those not there yet, they may be shared.
        /// onLog gets "OK" lines and notes.  Throws when nothing could be written.</summary>
        public static void ExportSmd(string ase, string outSmd, bool textures, int layout, Action<string, bool> onLog)
        {
            outSmd = Path.GetFullPath(outSmd);
            string folder = Path.GetDirectoryName(outSmd), name = Path.GetFileNameWithoutExtension(outSmd);
            var notes = new List<string>();
            if (outSmd.EndsWith(".smb", StringComparison.OrdinalIgnoreCase)) { ExportSmb(ase, outSmd, onLog); return; }
            bool stage = AseToSmd.LooksLikeStage(ase, out string hint, Path.GetDirectoryName(GameRel(outSmd)));
            if (File.Exists(outSmd))                                      // (what it replaces says it for certain)
            {
                var k = Smd.KindOf(outSmd);
                if (k != SmdKind.Unknown) stage = k == SmdKind.Stage;
            }
            // the folder in the game: where it is saved, else the map's own, else the textures' one
            string light = AseToSmd.KnownMap(name, out string known, out _) || !AseToSmd.KnownMap(hint, out known, out _) ? name : hint;
            string dir = Path.GetDirectoryName(GameRel(outSmd));
            if (string.IsNullOrEmpty(dir))
            {
                dir = stage ? known : null;
                if (string.IsNullOrEmpty(dir)) dir = AseToSmd.GameDirFromBitmaps(ase);
                if (string.IsNullOrEmpty(dir)) dir = (stage ? "field\\" : "") + Path.GetFileName(folder);
                notes.Add(L.T("note.ase_folder", dir.TrimEnd('\\', '/') + "\\"));
            }

            string tmp = Path.Combine(Path.GetTempPath(), "PT_RosettaStone", "build_" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(tmp);
                string info = "";
                List<string> built;
                if (stage)
                {
                    int nv = BuildMap(ase, dir, light, outSmd, Path.Combine(tmp, name + ".smd"), layout, notes);
                    built = new List<string> { name + ".smd" };
                    info = "  " + nv + " / " + AseToSmd.MaxVertices + " verts";
                }
                else built = BuildModel(ase, dir, name, tmp, notes);
                if (built.Count == 0) throw new SmdException(L.T("err.exp_nothing"));
                Directory.CreateDirectory(folder);
                foreach (string n in built)
                {
                    string dst = Path.Combine(folder, n);
                    bool kept = File.Exists(dst) && !File.Exists(dst + ".bak");
                    if (kept) File.Copy(dst, dst + ".bak");
                    File.Copy(Path.Combine(tmp, n), dst, true);
                    onLog?.Invoke("OK   " + n + (n.EndsWith(".smd", StringComparison.OrdinalIgnoreCase) ? info : "")
                                  + (kept ? "  (" + L.T("exp.kept", n + ".bak") + ")" : ""), true);
                }
            }
            finally { try { Directory.Delete(tmp, true); } catch (Exception) { } }

            int copied = 0, there = 0, lost = 0;
            foreach (string raw in AseToSmd.Bitmaps(ase).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                string src = FindBitmap(raw);
                string nm = Path.GetFileName((src ?? ClientFiles.ReadText(Bin.Latin1.GetBytes(raw))).Replace('/', '\\'));
                string ext = Path.GetExtension(nm).ToLowerInvariant();
                if (ext != ".bmp" && ext != ".tga") { notes.Add(L.T("note.exp_texfmt", nm)); continue; }
                if (!textures) continue;
                string dst = Path.Combine(folder, nm);
                if (File.Exists(dst)) { there++; continue; }
                if (src == null) { lost++; continue; }
                var tn = new List<string>();
                try { Write(dst, PTSmd.Textures.ForGame(File.ReadAllBytes(src), tn)); copied++; }
                catch (Exception e) { tn.Add(e.Message); }
                notes.AddRange(tn.Select(t => nm + ": " + t));
            }
            if (copied + there > 0) onLog?.Invoke("OK   " + L.T("exp.textures", copied, there), true);
            if (lost > 0) notes.Add(L.T("note.exp_texlost", lost));
            foreach (var n in notes) onLog?.Invoke(L.T("log.note", name, n), false);
        }

        /// <summary>Only the bones and their animation, as the .smb named (a monster's, or a class file m1.smb ...).
        /// What the file it replaces had and this one lacks - bones, length - is noted: other models use it.</summary>
        static void ExportSmb(string ase, string outSmb, Action<string, bool> onLog)
        {
            string name = Path.GetFileName(outSmb);
            AseToSmd.ModelParts(ase, out bool bones, out _, out _);
            if (!bones || !AseToSmd.HasBoneAnimation(ase)) throw new SmdException(L.T("err.exp_noanim"));
            string tmp = Path.Combine(Path.GetTempPath(), "PT_RosettaStone", "build_" + Guid.NewGuid().ToString("N"));
            var notes = new List<string>();
            try
            {
                Directory.CreateDirectory(tmp);
                string built = Path.Combine(tmp, name);
                AseToSmd.Model(ase, null, built, new EncodeOptions());
                var now = new Model(built);
                if (File.Exists(outSmb))
                {
                    Model old = null;
                    try { old = new Model(outSmb); } catch (Exception) { }         // (not a game file)
                    if (old != null)
                    {
                        var have = new HashSet<string>(now.Objects.Select(o => o.Name), StringComparer.OrdinalIgnoreCase);
                        var gone = old.Objects.Select(o => o.Name).Where(n => !have.Contains(n)).ToList();
                        if (gone.Count > 0) notes.Add(L.T("note.smb_bones", gone.Count, string.Join(", ", gone.Take(5)) + (gone.Count > 5 ? " ..." : "")));
                        int a = now.LastFrameTicks() / 160, b = old.LastFrameTicks() / 160;
                        if (a < b) notes.Add(L.T("note.smb_short", a, b));
                    }
                }
                Directory.CreateDirectory(Path.GetDirectoryName(outSmb));
                bool kept = File.Exists(outSmb) && !File.Exists(outSmb + ".bak");
                if (kept) File.Copy(outSmb, outSmb + ".bak");
                File.Copy(built, outSmb, true);
                onLog?.Invoke("OK   " + name + (kept ? "  (" + L.T("exp.kept", name + ".bak") + ")" : ""), true);
            }
            finally { try { Directory.Delete(tmp, true); } catch (Exception) { } }
            foreach (var n in notes) onLog?.Invoke(L.T("log.note", name, n), false);
        }

        /// <summary>The texture file an .ase names: its path is bytes in UTF-8, the Korean or the Windows
        /// code page, whichever is there.  Null if none.</summary>
        static string FindBitmap(string raw)
        {
            byte[] b = Bin.Latin1.GetBytes(raw);
            foreach (string p in new[] { raw, ClientFiles.ReadText(b), System.Text.Encoding.Default.GetString(b) })
                try { if (File.Exists(p)) return p; } catch (Exception) { }
            return null;
        }

        /// <summary>Model info text (has a *모양파일 or *동작파일 line), not some other .ini.</summary>
        static bool IsModelInfo(byte[] raw)
        {
            string t = ClientFiles.ReadText(raw);
            return t.Contains("*모양파일") || t.Contains("*동작파일") || t.Contains("*파일연결");
        }
    }
}

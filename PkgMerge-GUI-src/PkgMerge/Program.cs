// pkg_merge: stream-merge a PS4 fake-PKG game + update into ONE fake PKG
// without ever extracting either package to disk.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Runtime;
using System.Threading;
using System.Threading.Tasks;
using LibOrbisPkg.GP4;
using LibOrbisPkg.PFS;
using LibOrbisPkg.PKG;
using LibOrbisPkg.SFO;
using LibOrbisPkg.Util;
using FpkgZ.Pkgz;

public static class PkgMergeEngine
{
    public static int Main(string[] args) => Run(args);

    const string Zero = "00000000000000000000000000000000";

    sealed class Source : IMergeInput
    {
        public readonly MemoryMappedFile Mmf;
        public readonly Pkg Pkg;
        public readonly PfsReader Inner;
        public readonly PFSCReader Pfsc;
        public bool CanTransplant { get { return Pfsc.SectorSize == 0x10000 && (long)Inner.Header.BlockSize == 0x10000; } }
        readonly MemoryMappedViewAccessor va;
        public Source(string path)
        {
            Mmf = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0, MemoryMappedFileAccess.Read);
            using (var s = Mmf.CreateViewStream(0, 0, MemoryMappedFileAccess.Read))
                Pkg = new PkgReader(s).ReadPkg();
            byte[] ekpfs = Pkg.CheckPasscode(Zero)
                ? Crypto.ComputeKeys(Pkg.Header.content_id, Zero, 1)
                : Pkg.GetEkpfs();
            if (ekpfs == null) throw new Exception("Cannot derive PFS key for " + path);
            va = Mmf.CreateViewAccessor((long)Pkg.Header.pfs_image_offset, (long)Pkg.Header.pfs_image_size, MemoryMappedFileAccess.Read);
            var outer = new PfsReader(va, Pkg.Header.pfs_flags, ekpfs);
            Pfsc = new PFSCReader(outer.GetFile("pfs_image.dat").GetView());
            Inner = new PfsReader(Pfsc);
        }
        public void Dispose() { Inner?.Dispose(); Pfsc.Dispose(); va.Dispose(); Mmf.Dispose(); }

        public string Describe => "package";
        public string ContentId => Pkg.Header.content_id ?? "";
        public long InnerTimeSec => Inner.Header.InodeBlockSig.Time1_sec;
        public IEnumerable<InFile> Files(bool transplant, bool recompress)
        {
            var list = new List<InFile>();
            WalkPfs(Inner.GetURoot(), "", (path, f) =>
            {
                if (path == "sce_discmap_patch.plt") return;     // real tool/gengp4_app omits the patch discmap in a merged app
                if (f.size != f.compressed_size)
                    throw new NotSupportedException($"{path}: per-file PFSC compression, not handled yet (refusing to produce a corrupt package)");
                PfscSectorSource ts = null;
                if (transplant && f.size > 0)
                {
                    int n = (int)((f.size + 0xFFFF) / 0x10000);
                    int first = (int)(f.offset / 0x10000);
                    ts = new PfscSectorSource { Recompress = recompress, Reader = Pfsc, Blocks = f.blocks ?? Enumerable.Range(first, n).ToArray() };
                }
                list.Add(new InFile { Path = path, Size = f.size, Write = CopyFrom(f.GetView(), f.size), Ts = ts, Pfs = f, Src = this });
            });
            return list;
        }
        public IEnumerable<InEntry> Entries()
        {
            foreach (var (name, off, size, meta) in SysEntries(this))
            {
                var mmf = Mmf; var pkg = Pkg;
                Action<Stream> w = s => { using var v = mmf.CreateViewStream(off, size, MemoryMappedFileAccess.Read); v.CopyTo(s); };
                if (meta.Encrypted)   // e.g. npbind.dat / nptitle.dat: decrypt now, the builder re-encrypts for the output
                {
                    long padded = (size + 15) & ~15L;                 // ciphertext is stored in whole 16-byte blocks
                    byte[] raw = new byte[padded];
                    using (var v = mmf.CreateViewStream(off, padded, MemoryMappedFileAccess.Read)) v.Read(raw, 0, raw.Length);
                    var plain = Entry.Decrypt(raw, pkg.Header.content_id, Zero, meta);
                    Array.Resize(ref plain, (int)size);
                    w = s => s.Write(plain, 0, plain.Length);
                }
                yield return new InEntry { Name = name, Size = size, Write = w };
            }
        }
    }

    // ---- merge inputs: a .pkg, or a folder dump ------------------------------------------------------------------
    sealed class InFile { public string Path; public long Size; public Action<Stream> Write; public PfscSectorSource Ts; public PfsReader.File Pfs; public Source Src; }
    sealed class InEntry { public string Name; public long Size; public Action<Stream> Write; }

    interface IMergeInput : IDisposable
    {
        bool CanTransplant { get; }
        string ContentId { get; }
        long InnerTimeSec { get; }                 // timestamp stamped on the merged image (taken from the update)
        string Describe { get; }
        IEnumerable<InFile> Files(bool transplant, bool recompress);   // inner PFS payload
        IEnumerable<InEntry> Entries();                                // sce_sys / body entries, plain (already decrypted)
    }

    /// <summary>
    /// A folder dump (already-extracted package). Two layouts are recognised:
    ///   Image0/ (+ optional Sc0/)  - the orbis-pub-cmd img_extract style: Image0 = PFS payload, Sc0 = sce_sys content
    ///   plain root                  - payload at the top level with a sce_sys/ folder (GP4 project style)
    /// Nothing is copied or staged: every file is streamed from its place when the merged package is written.
    /// </summary>
    sealed class FolderInput : IMergeInput
    {
        readonly string payloadRoot, sysRoot;
        public string Describe { get; }
        public bool CanTransplant => false;       // loose files have no PFSC sectors to reuse
        public string ContentId { get; private set; } = "";
        public long InnerTimeSec { get; private set; }
        public FolderInput(string path)
        {
            path = Path.GetFullPath(path);
            string image0 = Path.Combine(path, "Image0"), sc0 = Path.Combine(path, "Sc0");
            if (Directory.Exists(image0))
            {
                payloadRoot = image0;
                sysRoot = Directory.Exists(sc0) ? sc0 : Path.Combine(image0, "sce_sys");
                Describe = "folder (Image0" + (Directory.Exists(sc0) ? " + Sc0" : "") + ")";
            }
            else
            {
                payloadRoot = path; sysRoot = Path.Combine(path, "sce_sys");
                Describe = "folder";
            }
            var sfoPath = Path.Combine(sysRoot, "param.sfo");
            if (!File.Exists(sfoPath)) throw new Exception("Folder has no param.sfo (looked in " + sysRoot + "): " + path);
            var sfo = ParamSfo.FromStream(new MemoryStream(File.ReadAllBytes(sfoPath)));
            ContentId = (sfo["CONTENT_ID"] as Utf8Value)?.Value ?? "";
            InnerTimeSec = new DateTimeOffset(File.GetLastWriteTimeUtc(sfoPath)).ToUnixTimeSeconds();
        }
        static Action<Stream> Reader(string full, long size) => s =>
        {
            using (var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20, FileOptions.SequentialScan))
            {
                var inject = Environment.GetEnvironmentVariable("PKGMERGE_TEST_FAIL_FILE");   // test hook: prove failed runs leave nothing behind
                if (inject != null && full.Contains(inject)) throw new IOException("injected failure while reading " + full);
                if (fs.Length != size) throw new IOException("file changed while merging: " + full);
                fs.CopyTo(s, 1 << 20);
            }
        };
        static IEnumerable<(string rel, string full, long size)> Enumerate(string root)
        {
            var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false, AttributesToSkip = 0, MatchType = MatchType.Win32 };
            foreach (var fi in new DirectoryInfo(root).EnumerateFiles("*", opts))
                yield return (Path.GetRelativePath(root, fi.FullName).Replace('\\', '/'), fi.FullName, fi.Length);
        }
        // Same split the package builder makes: an sce_sys file whose name the format knows becomes a body entry (param.sfo, icon0.png,
        // trophy/..., ...); entries the builder regenerates itself are dropped; any other sce_sys file stays an ordinary payload file.
        static bool IsEntryName(string rel) => EntryNames.NameToId.TryGetValue(rel, out var id) && !Gp4Creator.GeneratedEntries.Contains(id);
        static bool IsGeneratedName(string rel) => EntryNames.NameToId.TryGetValue(rel, out var id) && Gp4Creator.GeneratedEntries.Contains(id);
        public IEnumerable<InFile> Files(bool transplant, bool recompress)
        {
            foreach (var (rel, full, size) in Enumerate(payloadRoot))
            {
                if (rel == "sce_discmap_patch.plt") continue;
                if (rel.StartsWith("sce_sys/", StringComparison.Ordinal) && (IsEntryName(rel.Substring(8)) || IsGeneratedName(rel.Substring(8)))) continue;
                yield return new InFile { Path = rel, Size = size, Write = Reader(full, size) };
            }
            if (!sysRoot.StartsWith(payloadRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal) && Directory.Exists(sysRoot))   // separate Sc0 folder
                foreach (var (rel, full, size) in Enumerate(sysRoot))
                    if (!IsEntryName(rel) && !IsGeneratedName(rel))
                        yield return new InFile { Path = "sce_sys/" + rel, Size = size, Write = Reader(full, size) };
        }
        public IEnumerable<InEntry> Entries()
        {
            if (!Directory.Exists(sysRoot)) yield break;
            foreach (var (rel, full, size) in Enumerate(sysRoot))
                if (IsEntryName(rel)) yield return new InEntry { Name = rel, Size = size, Write = Reader(full, size) };
        }
        public void Dispose() { }
    }

    static bool IsFolder(string p) => Directory.Exists(p);
    static long InputSize(string p)
    {
        try { return IsFolder(p) ? new DirectoryInfo(p).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) : new FileInfo(p).Length; }
        catch { return 0; }
    }
    // --set KEY=VALUE: integer fields accept decimal or 0x..., everything else is stored as text; unknown keys are created.
    static void ApplySfoOverride(ParamSfo sfo, string key, string val)
    {
        var cur = sfo[key];
        bool wantInt = cur is IntegerValue || (cur == null && (val.StartsWith("0x") || int.TryParse(val, out _)) && key.ToUpperInvariant() != "VERSION" && key.ToUpperInvariant() != "APP_VER");
        if (wantInt)
        {
            int n = val.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? Convert.ToInt32(val.Substring(2), 16) : int.Parse(val);
            if (cur is IntegerValue iv) iv.Value = n; else sfo[key] = new IntegerValue(key, n);
        }
        else if (cur is Utf8Value uv) uv.Value = val;
        else sfo[key] = new Utf8Value(key, val, Math.Max(val.Length + 1, 4));
    }

    sealed class Tree
    {
        public readonly FSDir Root = new FSDir();
        public long Files, Bytes;
        // O(1) lookups: a remaster can have 100k+ files in a single directory, and a linear scan per file made planning quadratic
        readonly Dictionary<string, FSDir> dirCache = new Dictionary<string, FSDir>(StringComparer.Ordinal);
        readonly Dictionary<FSDir, Dictionary<string, int>> fileIndex = new Dictionary<FSDir, Dictionary<string, int>>();
        readonly Dictionary<FSDir, Dictionary<string, FSDir>> subIndex = new Dictionary<FSDir, Dictionary<string, FSDir>>();
        FSDir Dir(string path)
        {
            if (path == "") return Root;
            if (dirCache.TryGetValue(path, out var hit)) return hit;
            int i = path.LastIndexOf('/');
            var parent = Dir(i < 0 ? "" : path.Substring(0, i));
            var name = path.Substring(i + 1);
            if (!subIndex.TryGetValue(parent, out var subs)) { subs = new Dictionary<string, FSDir>(StringComparer.Ordinal); subIndex[parent] = subs; foreach (var e in parent.Dirs) subs[e.name] = e; }
            if (!subs.TryGetValue(name, out var d)) { d = new FSDir { name = name, Parent = parent }; parent.Dirs.Add(d); subs[name] = d; }
            dirCache[path] = d;
            return d;
        }
        // returns size of the file that was replaced (or -1 if new)
        public long Put(string path, long size, Action<Stream> writer, PfscSectorSource ts = null)
        {
            int i = path.LastIndexOf('/');
            var dir = Dir(i < 0 ? "" : path.Substring(0, i));
            var name = path.Substring(i + 1);
            if (!fileIndex.TryGetValue(dir, out var idx)) { idx = new Dictionary<string, int>(StringComparer.Ordinal); fileIndex[dir] = idx; for (int k = 0; k < dir.Files.Count; k++) idx[dir.Files[k].name] = k; }
            var nf = new FSFile(ts != null ? (Action<Stream>)(s => { }) : writer, name, size) { Parent = dir, Transplant = ts };
            if (idx.TryGetValue(name, out int at)) { long replaced = dir.Files[at].Size; dir.Files[at] = nf; return replaced; }
            idx[name] = dir.Files.Count; dir.Files.Add(nf);
            return -1;
        }
    }

    // Copy [0,size) of a reader into a stream, 1 MiB at a time. Nothing is buffered beyond that.
    static Action<Stream> CopyFrom(IMemoryReader r, long size) => s =>
    {
        var buf = new byte[1 << 20];
        for (long pos = 0; pos < size;)
        {
            int n = (int)Math.Min(buf.Length, size - pos);
            r.Read(pos, buf, 0, n);
            s.Write(buf, 0, n);
            pos += n;
        }
    };

    static void WalkPfs(PfsReader.Dir d, string prefix, Action<string, PfsReader.File> f)
    {
        foreach (var c in d.children)
        {
            var p = prefix == "" ? c.name : prefix + "/" + c.name;
            if (c is PfsReader.Dir sub) WalkPfs(sub, p, f);
            else if (c is PfsReader.File file) f(p, file);
        }
    }

    static IEnumerable<(string name, long off, long size, MetaEntry meta)> SysEntries(Source s) =>
        s.Pkg.Metas.Metas
            .Where(m => !Gp4Creator.GeneratedEntries.Contains(m.id) && EntryNames.IdToName.ContainsKey(m.id))
            .Select(m => (EntryNames.IdToName[m.id], (long)m.DataOffset, (long)m.DataSize, m));

    static string Mb(long b) => (b / 1048576.0).ToString("F1") + " MiB";

    static byte[] HashView(IMemoryReader r, long size)
    {
        using (var sha = SHA256.Create())
        {
            var buf = new byte[1 << 20];
            for (long p = 0; p < size;) { int n = (int)Math.Min(buf.Length, size - p); r.Read(p, buf, 0, n); sha.TransformBlock(buf, 0, n, null, 0); p += n; }
            sha.TransformFinalBlock(buf, 0, 0); return sha.Hash;
        }
    }
    static byte[] HashWriter(Action<Stream> w)
    {
        using (var sha = SHA256.Create())
        using (var cs = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write)) { w(cs); cs.FlushFinalBlock(); return sha.Hash; }
    }
    static byte[] Capture(Action<Stream> w) { using (var ms = new MemoryStream()) { w(ms); return ms.ToArray(); } }
    static byte[] ReadEntryPlain(Source o, (string name, long off, long size, MetaEntry meta) e)
    {
        long padded = e.meta.Encrypted ? ((e.size + 15) & ~15L) : e.size;
        var raw = new byte[padded];
        using (var v = o.Mmf.CreateViewStream(e.off, padded, MemoryMappedFileAccess.Read)) { int got = 0; while (got < raw.Length) { int n = v.Read(raw, got, raw.Length - got); if (n <= 0) break; got += n; } }
        if (!e.meta.Encrypted) return raw;
        var plain = Entry.Decrypt(raw, o.Pkg.Header.content_id, Zero, e.meta);
        Array.Resize(ref plain, (int)e.size); return plain;
    }

    // Opens the finished package read-only and checks it against the sources / the plan.
    static int Verify(string outPath, FSDir root, Dictionary<string, (Source src, PfsReader.File f)> pfsSrc,
                      Dictionary<string, Action<Stream>> entryWriters, byte[] expectedSfo, bool full)
    {
        int fails = 0; var sw = System.Diagnostics.Stopwatch.StartNew(); var gate = new object();
        void Fail(string msg) { lock (gate) { fails++; Console.WriteLine("  FAIL: " + msg); } }
        Console.WriteLine("Self-check (" + (full ? "full: every file decompressed and hashed" : "fast: compressed sectors compared") + ")...");
        using (var o = new Source(outPath))
        {
            // 1. package digests and signatures
            using (var fs = File.OpenRead(outPath))
            {
                var pkg = new PkgReader(fs).ReadPkg(); var v = new PkgValidator(pkg); int ok = 0;
                foreach (var val in v.Validations(fs))
                {
                    var r = val.Validate();
                    if (r == PkgValidator.ValidationResult.Ok) ok++;
                    else if (r == PkgValidator.ValidationResult.Fail) Fail(val.Name + " @0x" + val.Location.ToString("X"));
                }
                if ((long)pkg.Header.package_size != fs.Length) Fail("package_size in header differs from file length");
                Console.WriteLine("  package digests/signatures : " + ok + " OK");
            }
            // 2. file list and sizes
            var expected = new Dictionary<string, FSFile>();
            void Collect(FSDir d, string prefix)
            {
                foreach (var f in d.Files) { var rel = PkgBuilder.SceSysRelPath(f); if (rel != null && EntryNames.NameToId.ContainsKey(rel)) continue; expected[prefix + f.name] = f; }
                foreach (var c in d.Dirs) Collect(c, prefix + c.name + "/");
            }
            Collect(root, "");
            var actual = new Dictionary<string, PfsReader.File>();
            WalkPfs(o.Inner.GetURoot(), "", (p, f) => actual[p] = f);
            foreach (var k in expected.Keys.Except(actual.Keys)) Fail("missing in output: " + k);
            foreach (var k in actual.Keys.Except(expected.Keys)) Fail("unexpected in output: " + k);
            foreach (var kv in expected) if (actual.TryGetValue(kv.Key, out var af) && af.size != kv.Value.Size) Fail("size differs: " + kv.Key);
            Console.WriteLine("  files in PFS               : " + actual.Count + " (names and sizes checked)");
            // 3. file contents
            long sectors = 0, hashed = 0;
            var fastSet = expected.Where(kv => !full && kv.Value.Transplant != null && actual.ContainsKey(kv.Key)).ToList();
            Parallel.ForEach(fastSet, new ParallelOptions { MaxDegreeOfParallelism = PfsBuilder.Threads }, kv =>
            {
                var t = kv.Value.Transplant; var af = actual[kv.Key]; int first = (int)(af.offset / 0x10000);
                for (int j = 0; j < t.Blocks.Length; j++)
                {
                    int so = t.Blocks[j], oo = af.blocks != null ? af.blocks[j] : first + j;
                    if (t.Recompress)   // recompressed: compare the decompressed 64 KiB blocks, not the compressed bytes
                    {
                        var xb = new byte[0x10000]; var yb = new byte[0x10000];
                        t.Reader.ReadBlockLogical(so, xb); o.Pfsc.ReadBlockLogical(oo, yb);
                        if (!xb.AsSpan().SequenceEqual(yb)) { Fail("block data differs: " + kv.Key + " block " + j); return; }
                        Interlocked.Increment(ref sectors);
                        continue;
                    }
                    bool zs = t.Reader.IsZeroSector(so), zo = o.Pfsc.IsZeroSector(oo);
                    if (zs != zo) { Fail("sector kind differs: " + kv.Key + " block " + j); return; }
                    if (zs) continue;
                    int ls = t.Reader.SectorStoredLength(so), lo = o.Pfsc.SectorStoredLength(oo);
                    if (ls != lo) { Fail("sector length differs: " + kv.Key + " block " + j); return; }
                    var x = new byte[ls]; var y = new byte[lo];
                    t.Reader.ReadSectorRaw(so, x); o.Pfsc.ReadSectorRaw(oo, y);
                    if (!x.AsSpan().SequenceEqual(y)) { Fail("sector data differs: " + kv.Key + " block " + j); return; }
                    Interlocked.Increment(ref sectors);
                }
            });
            foreach (var kv in expected)
            {
                if (kv.Value.Size == 0 || !actual.TryGetValue(kv.Key, out var af)) continue;
                if (!full && kv.Value.Transplant != null) continue;
                byte[] want = pfsSrc.TryGetValue(kv.Key, out var s) ? HashView(s.f.GetView(), s.f.size) : HashWriter(kv.Value.Write);
                byte[] got = HashView(af.GetView(), af.size);
                if (!want.AsSpan().SequenceEqual(got)) Fail("content differs: " + kv.Key);
                hashed++;
            }
            Console.WriteLine("  file contents              : " + sectors + " sectors compared, " + hashed + " files hashed");
            // 4. body entries
            var outEntries = SysEntries(o).ToDictionary(e => "sce_sys/" + e.name, e => e);
            int entOk = 0;
            foreach (var kv in entryWriters)
            {
                if (!outEntries.TryGetValue(kv.Key, out var e)) { Fail("missing entry: " + kv.Key); continue; }
                if (!Capture(kv.Value).AsSpan().SequenceEqual(ReadEntryPlain(o, e))) Fail("entry differs: " + kv.Key); else entOk++;
            }
            if (!outEntries.TryGetValue("sce_sys/param.sfo", out var pe)) Fail("missing entry: param.sfo");
            else
            {
                var got = ParamSfo.FromStream(new MemoryStream(ReadEntryPlain(o, pe))); var exp = ParamSfo.FromStream(new MemoryStream(expectedSfo));
                foreach (var sfo in new[] { got, exp }) { sfo["PUBTOOLINFO"] = null; sfo["PUBTOOLVER"] = null; }
                if (!got.Serialize().AsSpan().SequenceEqual(exp.Serialize())) Fail("param.sfo differs"); else entOk++;
            }
            Console.WriteLine("  body entries               : " + entOk + " compared");
        }
        Console.WriteLine(fails == 0 ? "SELF-CHECK PASSED (" + sw.Elapsed.TotalSeconds.ToString("F1") + " s)" : "SELF-CHECK FAILED: " + fails + " problem(s)");
        return fails == 0 ? 0 : 3;
    }

    public static int Run(string[] a)
    {
        if (a.Length == 2 && a[0] == "--dump-layout")
        {
            using var s0 = new Source(a[1]);
            void Dump(PfsReader.Dir d, string prefix)
            {
                foreach (var c in d.children)
                {
                    var p = prefix + "/" + c.name;
                    if (c is PfsReader.Dir sub) { Console.WriteLine($"D\t{p}\t{c.offset / 0x10000}\t0"); Dump(sub, p); }
                    else if (c is PfsReader.File f) Console.WriteLine($"F\t{p}\t{(f.blocks != null ? f.blocks[0] : (int)(f.offset / 0x10000))}\t{f.size}");
                }
            }
            Dump(s0.Inner.GetURoot(), "");
            return 0;
        }
        if (a.Length == 2 && a[0] == "--verify-pkgz")
        {
            PkgzWriter.Verify(a[1], Console.WriteLine);
            Console.WriteLine("PKGZ VERIFY PASSED");
            return 0;
        }
        bool dry = a.Contains("--dry-run");
        bool transplant = !a.Contains("--no-transplant");
        bool recompress = a.Contains("--recompress");
        bool pkgz = a.Contains("--pkgz");
        if (a.Contains("--pkgz-chunked")) PkgzWriter.Chunking = PkgzChunking.Always;
        bool progress = a.Contains("--progress");
        var sfoSet = new List<KeyValuePair<string, string>>(); string category = null; bool keepSysVer = false; string verify = "none";   // post-merge self-check disabled by default
        var pos = new List<string>();
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i] == "--dry-run" || a[i] == "--no-transplant" || a[i] == "--recompress" || a[i] == "--pkgz" || a[i] == "--pkgz-chunked" || a[i] == "--progress") continue;
            if (a[i] == "--keep-sysver") { keepSysVer = true; continue; }
            if (a[i] == "--category") { category = a[++i]; continue; }
            if (a[i] == "--set")
            {
                var kv = a[++i]; int eq = kv.IndexOf('=');
                if (eq <= 0) { Console.WriteLine("--set expects KEY=VALUE, got: " + kv); return 1; }
                sfoSet.Add(new KeyValuePair<string, string>(kv.Substring(0, eq), kv.Substring(eq + 1))); continue;
            }
            if (a[i] == "--verify") { verify = a[++i]; continue; }
            pos.Add(a[i]);
        }
        if (pos.Count != 3) { Console.WriteLine("usage: pkg_merge [--dry-run] [--progress] [--recompress] [--pkgz [--pkgz-chunked]] [--verify none|fast|full] [--category gd|gp] [--keep-sysver] [--set KEY=VALUE ...] base update out_dir   (base/update: a .pkg file or a folder dump)"); return 1; }

        // --progress: all the normal human-readable lines above/below move to stderr (still visible, e.g. in an
        // "advanced log"), and the real stdout is reserved for newline-delimited JSON events a GUI can parse.
        // This is the ONLY behavioral change --progress makes; without the flag, stdout is byte-for-byte unchanged.
        TextWriter jsonOut = Console.Out;
        if (progress) Console.SetOut(Console.Error);
        void Json<T>(T o) { if (progress) { jsonOut.WriteLine(JsonSerializer.Serialize(o, EngineJsonContext.Default.GetTypeInfo(typeof(T)))); jsonOut.Flush(); } }
        if (progress) Json(new ProgressPhase("phase", "scanning", "Reading the files", 0.0));

        try
        {
        foreach (var inp in new[] { pos[0], pos[1] })
            if (!IsFolder(inp) && !File.Exists(inp)) throw new FileNotFoundException("Input not found: " + inp);
            else if (!IsFolder(inp) && inp.EndsWith(".pkgz", StringComparison.OrdinalIgnoreCase))
                throw new Exception(inp + " is a .pkgz (a merge result). Merge the original .pkg files or extracted folders instead.");
        if (Path.GetFullPath(pos[0]).TrimEnd('/', '\\') == Path.GetFullPath(pos[1]).TrimEnd('/', '\\'))
            throw new Exception("The base and the update are the same " + (IsFolder(pos[0]) ? "folder" : "file") + ". Pick the base game and its update.");
        // The output must never land inside an input folder (it would be walked as input) or overwrite an input package.
        foreach (var inp in new[] { pos[0], pos[1] })
        {
            var full = Path.GetFullPath(inp).TrimEnd('/', '\\'); var outFull = Path.GetFullPath(pos[2]).TrimEnd('/', '\\');
            if (IsFolder(inp) && (outFull + Path.DirectorySeparatorChar).StartsWith(full + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new Exception("The output folder is inside an input folder (" + inp + "). Choose an output folder outside the dumps.");
        }
        using IMergeInput game = IsFolder(pos[0]) ? new FolderInput(pos[0]) : new Source(pos[0]);
        using IMergeInput upd = IsFolder(pos[1]) ? new FolderInput(pos[1]) : new Source(pos[1]);
        if (transplant && !(game.CanTransplant && upd.CanTransplant))
        {
            Console.WriteLine(game is Source && upd is Source ? "note: source images are not 64 KiB-block PFSC; falling back to --no-transplant"
                                                              : "note: a folder input has no compressed sectors to reuse; files are written as plain data");
            transplant = false;
        }
        var tree = new Tree();
        var pfsSrc = new Dictionary<string, (Source src, PfsReader.File f)>();
        var entryWriters = new Dictionary<string, Action<Stream>>();
        long keptBytes = 0, keptFiles = 0, overBytes = 0, overFiles = 0, newBytes = 0, newFiles = 0;

        void Add(Source src, string path, long size, Action<Stream> w, bool fromUpdate, PfscSectorSource ts = null)
        {
            long replaced = tree.Put(path, size, w, ts);
            if (!fromUpdate) { keptBytes += size; keptFiles++; }
            else if (replaced >= 0) { overBytes += replaced; overFiles++; keptBytes -= replaced; keptFiles--; keptBytes += size; keptFiles++; }
            else { newBytes += size; newFiles++; }
        }

        // 1) PFS payload: game first, then the update overlays it (same semantics as xcopy /e /y)
        foreach (var (src, isUpd) in new[] { (game, false), (upd, true) })
            foreach (var f in src.Files(transplant, recompress))
            {
                if (f.Pfs != null) pfsSrc[f.Path] = (f.Src, f.Pfs); else pfsSrc.Remove(f.Path);   // a later folder file replaces an earlier package file
                Add(null, f.Path, f.Size, f.Write, isUpd, f.Ts);
            }

        // 2) body entries ("Sc0": icon0.png, pic1.png, trophy, ... and param.sfo). Update wins.
        byte[] paramSfo = null; string gameAppVer = null, updPubTool = null; ParamSfo gameSfo = null;
        foreach (var (src, isUpd) in new[] { (game, false), (upd, true) })
            foreach (var e in src.Entries())
            {
                var name = e.Name;
                if (name == "app/playgo-chunk.dat") continue;   // real orbis-pub-cmd drops this update-only entry for app volumes
                var path = "sce_sys/" + name;
                var w = e.Write;
                if (name == "param.sfo")
                {
                    var sfo = ParamSfo.FromStream(new MemoryStream(Capture(w)));
                    if (!isUpd) { gameAppVer = (sfo["APP_VER"] as Utf8Value)?.Value; gameSfo = ParamSfo.FromStream(new MemoryStream(Capture(w))); }
                    else
                    {
                        updPubTool = (sfo["PUBTOOLINFO"] as Utf8Value)?.Value;
                        sfo["PUBTOOLVER"] = null; sfo["PUBTOOLINFO"] = null;   // builder regenerates these
                        // orbis-pub-cmd img_extract turns a patch's param.sfo into app form; replicate that:
                        if (category == null && (sfo["CATEGORY"] as Utf8Value)?.Value == "gp")
                        {
                            var av = (Utf8Value)sfo["APP_VER"]; var ver = sfo["VERSION"] as Utf8Value;
                            if (ver != null) ver.Value = av.Value;          // VERSION <- patch version
                            av.Value = gameAppVer ?? "01.00";                // APP_VER <- base app version
                            ((Utf8Value)sfo["CATEGORY"]).Value = "gd";
                        }
                        else if (category != null && sfo["CATEGORY"] is Utf8Value cv) cv.Value = category;
                        // fields img_create adds for fake app packages (observed in real output)
                        void I(string k, int x) { if (sfo[k] == null) sfo[k] = new IntegerValue(k, x); }
                        void S(string k, string x, int max) { if (sfo[k] == null) sfo[k] = new Utf8Value(k, x, max); }
                        I("APP_TYPE", 1); I("DEV_FLAG", 0); I("DOWNLOAD_DATA_SIZE", 0); S("FORMAT", "obs", 4);
                        for (int n = 1; n <= 7; n++) S("SERVICE_ID_ADDCONT_ADD_" + n, "", 20);
                        if (sfo["SYSTEM_VER"] is IntegerValue sv && sv.Value < 0x05050000 && !keepSysVer) sv.Value = 0x05050000;
                        // explicit overrides (remaster flags, version strings, ...) always win, applied last
                        foreach (var kv in sfoSet) ApplySfoOverride(sfo, kv.Key, kv.Value);
                        using var ms = new MemoryStream(); sfo.Write(ms); paramSfo = ms.ToArray();
                        var data = paramSfo;
                        tree.Put(path, data.Length, s => s.Write(data, 0, data.Length));
                    }
                    continue;
                }
                entryWriters[path] = w;
                Add(null, path, e.Size, w, isUpd);
            }
        if (paramSfo == null) throw new Exception("update has no param.sfo");

        static void Canon(FSDir d)
        {
            d.Files.Sort((x, y) => string.CompareOrdinal(x.name, y.name));
            d.Dirs.Sort((x, y) => string.CompareOrdinal(x.name, y.name));
            foreach (var c in d.Dirs) Canon(c);
        }
        Canon(tree.Root);   // deterministic physical layout, independent of game/update arrival order

        var msf = ParamSfo.FromStream(new MemoryStream(paramSfo));
        // Make every field that differs from the base visible (APP_VER / VERSION / REMASTER_TYPE / ...), so a bad flag or version
        // is caught before a 40 GB package is written, and so scripts can assert on it.
        if (gameSfo != null)
            foreach (var v in msf.Values)
            {
                string was = gameSfo.GetValueByName(v.Name)?.ToString() ?? "(absent)", now = v.ToString();
                if (was != now) Console.WriteLine("param.sfo  : " + v.Name + "  base=" + was + "  merged=" + now);
            }
        foreach (var kv in sfoSet) Console.WriteLine("param.sfo  : override " + kv.Key + " = " + kv.Value);
        string contentId = (msf["CONTENT_ID"] as Utf8Value)?.Value ?? upd.ContentId;
        // creation date from the update's PUBTOOLINFO (same as Gp4Creator does)
        DateTime created = default; bool useTime = false;
        {
            string cd = "", ct = "";
            if (updPubTool != null) foreach (var kv in updPubTool.Split(','))
                {
                    var p = kv.Split('=');
                    if (p[0] == "c_date") cd = p[1].Substring(0, 4) + "-" + p[1].Substring(4, 2) + "-" + p[1].Substring(6, 2);
                    if (p[0] == "c_time") ct = " " + p[1].Substring(0, 2) + ":" + p[1].Substring(2, 2) + ":" + p[1].Substring(4, 2);
                }
            if (cd != "") { useTime = ct != ""; created = DateTime.Parse(cd + ct).ToUniversalTime(); }
        }
        var props = new PkgProperties
        {
            ContentId = contentId,
            VolumeType = VolumeType.pkg_ps4_app,
            Passcode = Zero,
            TimeStamp = new DateTime(1970, 1, 1).AddSeconds(upd.InnerTimeSec),
            CreationDate = created,
            UseCreationTime = useTime,
            RootDir = tree.Root,
            TransplantInner = transplant,
        };

        long total = keptBytes + newBytes;
        if (transplant)
        {
            long c = 0;
            void Sum(FSDir d) { foreach (var f in d.Files) if (f.Transplant != null) foreach (var b in f.Transplant.Blocks) c += f.Transplant.Reader.SectorStoredLength(b); foreach (var x in d.Dirs) Sum(x); }
            Sum(tree.Root);
            Console.WriteLine($"uncompressed data size             : {Mb(total)}");
            total = c + (8L << 20);   // + body/metadata (~6-8 MiB)
        }
        Console.WriteLine($"content id : {contentId}");
        Console.WriteLine($"param.sfo  : CATEGORY={(msf["CATEGORY"] as Utf8Value)?.Value} APP_VER={(msf["APP_VER"] as Utf8Value)?.Value}");
        Console.WriteLine($"game files carried over untouched : {keptFiles - overFiles + overFiles - overFiles}");
        Console.WriteLine($"files overridden by update        : {overFiles}  ({Mb(overBytes)} of game data NOT copied)");
        Console.WriteLine($"files added by update             : {newFiles}  ({Mb(newBytes)})");
        long legacyTotal = total;
        long estimate = pkgz ? (long)(legacyTotal * 0.56) : legacyTotal;  // measured inner-image ratio, see STEP2_RESEARCH.md
        long peakNeed = pkgz ? legacyTotal + estimate : legacyTotal;
        Console.WriteLine($"approx. output size               : {Mb(estimate)}  ({(pkgz ? ".pkgz" : ".pkg")})");

        Directory.CreateDirectory(pos[2]);
        long free = -1; bool spaceOk = true;
        try
        {
            free = new DriveInfo(Path.GetFullPath(pos[2])).AvailableFreeSpace;
            Console.WriteLine($"free space on target              : {Mb(free)}");
            spaceOk = free >= peakNeed + (peakNeed / 50) + (64L << 20);
            if (!spaceOk) Console.WriteLine("NOT ENOUGH FREE SPACE for the output package.");
        }
        catch (Exception) { /* can't determine; carry on (the GUI does its own independent check too) */ }

        if (dry)
        {
            Json(new ProgressPlan(
                "plan", contentId, (msf["CATEGORY"] as Utf8Value)?.Value ?? "",
                (msf["APP_VER"] as Utf8Value)?.Value ?? "", estimate, free, spaceOk,
                (int)keptFiles, (int)overFiles, (int)newFiles, overBytes));
            return spaceOk ? 0 : 2;
        }
        if (!spaceOk)
        {
            Json(new ProgressError("error", "Not enough free space on that drive for the merged package (about " + Mb(total) + " needed)."));
            return 2;
        }

        var outPath = Path.Combine(pos[2], contentId + (pkgz ? ".pkgz" : ".pkg"));
        // Build under a temporary name and only rename on success: a crash, a full disk or a cancelled run must never leave something
        // at the final name that looks like a finished package (the file is preallocated to full size, so an unfinished one looks complete).
        var buildPath = pkgz ? Path.Combine(pos[2], contentId + ".pkg.tmp") : outPath + ".partial";
        foreach (var stale in new[] { buildPath, outPath + ".partial" })
            try { if (File.Exists(stale)) File.Delete(stale); } catch (IOException) { throw new IOException("Cannot remove the leftover temporary file " + stale + ". Close whatever is using it and try again."); }
        Json(new ProgressPhase("phase", "preparing", "Preparing", 2.0));

        // --progress: a lightweight background poller turns the library's ProgressState counters (purely additive;
        // see Util/ProgressState.cs) into phase/tick JSON events. It never touches the build itself, so a bug here
        // cannot corrupt output -- at worst the progress bar stalls, which the GUI already treats as "keep waiting".
        ProgressState.Reset();
        using var progressCts = new CancellationTokenSource();
        var progressTask = progress ? Task.Run(async () =>
        {
            bool writingStarted = false, signingStarted = false;
            try
            {
                while (true)
                {
                    await Task.Delay(120, progressCts.Token);
                    long wt = Interlocked.Read(ref ProgressState.PfscTotal), wd = Interlocked.Read(ref ProgressState.PfscWritten);
                    long st = Interlocked.Read(ref ProgressState.SignBlocksTotal), sd = Interlocked.Read(ref ProgressState.SignBlocksDone);
                    if (wt > 0 && !writingStarted) { writingStarted = true; Json(new ProgressPhase("phase", "writing", "Writing the merged package", 5.0)); }
                    if (writingStarted && !signingStarted) Json(new ProgressTick("tick", wd, Math.Max(wt, 1), new[] { 5.0, 55.0 }));
                    if (wt > 0 && wd >= wt && st > 0 && !signingStarted) { signingStarted = true; Json(new ProgressPhase("phase", "signing", "Signing and encrypting", 55.0)); }
                    if (signingStarted) Json(new ProgressTick("tick", sd, Math.Max(st, 1), new[] { 55.0, 90.0 }));
                }
            }
            catch (OperationCanceledException) { }
        }, progressCts.Token) : Task.CompletedTask;

        try { new PkgBuilder(props).Write(buildPath, Console.WriteLine); }
        catch { progressCts.Cancel(); try { if (File.Exists(buildPath)) File.Delete(buildPath); } catch { } throw; }
        progressCts.Cancel();
        try { progressTask.Wait(500); } catch { }
        // Safety net: on a merge fast enough that the 120ms poller never caught the later phases (common for small
        // games), make sure the GUI still sees them once, in order, before moving on -- a backward-looking jump in
        // a percentage is harmless, a progress bar that silently skipped straight from 5% to "done" is confusing.
        Json(new ProgressPhase("phase", "signing", "Signing and encrypting", 55.0));

        if (pkgz)
        {
            var sourcesForManifest = new[]
            {
                new PkgzSource { Path = pos[0], Size = InputSize(pos[0]), ContentId = game.ContentId },
                new PkgzSource { Path = pos[1], Size = InputSize(pos[1]), ContentId = upd.ContentId },
            };
            try
            {
                PkgzWriter.Write(buildPath, outPath, sourcesForManifest, Console.WriteLine,
                    (id, label, pct) => Json(new ProgressPhase("phase", id, label, pct)),
                    (done, totalUnits, lo, hi) => Json(new ProgressTick("tick", done, totalUnits, new[] { lo, hi })),
                    verify != "none");
            }
            finally { try { if (File.Exists(buildPath)) File.Delete(buildPath); } catch { /* best effort */ } }
            Json(new ProgressPhase("phase", "finishing", "Finishing up", 96.0));
            Json(new ProgressFinished("finished", outPath, new FileInfo(outPath).Length));
            // .pkgz writes allocate very large byte[] buffers on the Large Object Heap (one per blob,
            // read via PkgzAnalyzer.ReadAll). After the write they are unreachable but the LOH is not
            // auto-compacted, so the process RSS stays elevated. Force repeated full blocking GCs with
            // compaction until the heap stops shrinking, then give .NET a chance to return committed
            // segments to the OS.
            // First release the source packages: their PfsReader.dinodes[] arrays (one entry per PFS file,
            // scales with game size) and directory trees are still reachable via the using variables.
            // Dispose() nulls those references so the GC can collect the large arrays.
            // Also drop pfsSrc/entryWriters/tree: they hold PfsReader.File objects (with blocks[] int arrays)
            // and Action<Stream> delegates that capture large objects, keeping them reachable after the merge.
            game.Dispose();
            upd.Dispose();
            pfsSrc.Clear();
            entryWriters.Clear();
            tree = null;
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            var prev = long.MaxValue;
            for (int i = 0; i < 5; i++)
            {
                GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
                GC.WaitForPendingFinalizers();
                var now = GC.GetGCMemoryInfo().HeapSizeBytes;
                if (now >= prev) break;   // heap stopped shrinking
                prev = now;
            }
            return 0;
        }

        Json(new ProgressPhase("phase", "finishing", "Finishing up (checksums)", 90.0));
        File.Move(buildPath, outPath, true);   // atomic on the same volume: the final name only ever holds a complete package

        Console.WriteLine("wrote " + outPath + "  " + Mb(new FileInfo(outPath).Length));
        Json(new ProgressDone("done", outPath, new FileInfo(outPath).Length));

        var corrupt = Environment.GetEnvironmentVariable("PKGMERGE_TEST_CORRUPT");   // test hook: flip one byte to prove the self-check notices
        if (corrupt != null)
        {
            long off = corrupt.StartsWith("0x") ? Convert.ToInt64(corrupt.Substring(2), 16) : Convert.ToInt64(corrupt);
            using (var fsx = new FileStream(outPath, FileMode.Open, FileAccess.ReadWrite)) { fsx.Position = off; int bx = fsx.ReadByte(); fsx.Position = off; fsx.WriteByte((byte)(bx ^ 0x5A)); }
            Console.WriteLine("TEST HOOK: flipped one byte at offset " + off);
        }
        if (verify == "none") return 0;

        Json(new ProgressPhase("phase", "selfcheck", "Checking the result", 98.0));
        int vr = Verify(outPath, tree.Root, pfsSrc, entryWriters, paramSfo, verify == "full");
        Json(new ProgressPhase("phase", "selfcheck", vr == 0 ? "Done" : "Problem found", 100.0));
        return vr;
        }
        catch (Exception ex)
        {
            Json(new ProgressError("error", ex.Message));
            Console.Error.WriteLine(ex);
            return 1;
        }
    }
}

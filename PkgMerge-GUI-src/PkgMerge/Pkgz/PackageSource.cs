// Read-only view of a finished fake PKG, used by the .pkgz transform.
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using LibOrbisPkg.GP4;
using LibOrbisPkg.PFS;
using LibOrbisPkg.PKG;
using LibOrbisPkg.SFO;
using LibOrbisPkg.Util;

namespace FpkgZ.Pkgz;

public sealed class PackageSource : IDisposable
{
    public const string Zero = "00000000000000000000000000000000";

    readonly MemoryMappedFile mmf;
    readonly MemoryMappedViewAccessor outerAccessor;
    public Pkg Pkg { get; }
    public PfsReader Inner { get; }
    public PFSCReader Pfsc { get; }
    public byte[] Ekpfs { get; }

    PackageSource(MemoryMappedFile mmf, Pkg pkg, byte[] ekpfs, MemoryMappedViewAccessor va, PfsReader inner, PFSCReader pfsc)
    {
        this.mmf = mmf; Pkg = pkg; Ekpfs = ekpfs; outerAccessor = va; Inner = inner; Pfsc = pfsc;
    }

    public static PackageSource Open(string path)
    {
        var mmf = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0, MemoryMappedFileAccess.Read);
        try
        {
            Pkg pkg;
            byte[] ekpfs;
            using (var s = mmf.CreateViewStream(0, 0, MemoryMappedFileAccess.Read))
            {
                pkg = new PkgReader(s).ReadPkg();
                ekpfs = pkg.CheckPasscode(Zero)
                    ? Crypto.ComputeKeys(pkg.Header.content_id, Zero, 1)
                    : pkg.GetEkpfs();
            }
            if (ekpfs == null) throw new Exception("Cannot derive PFS key for " + path);
            var va = mmf.CreateViewAccessor((long)pkg.Header.pfs_image_offset, (long)pkg.Header.pfs_image_size, MemoryMappedFileAccess.Read);
            try
            {
                var outer = new PfsReader(va, pkg.Header.pfs_flags, ekpfs);
                var pfsc = new PFSCReader(outer.GetFile("pfs_image.dat").GetView());
                var inner = new PfsReader(pfsc);
                return new PackageSource(mmf, pkg, ekpfs, va, inner, pfsc);
            }
            catch { va.Dispose(); throw; }
        }
        catch { mmf.Dispose(); throw; }
    }

    public void Dispose()
    {
        Inner?.Dispose();
        Pfsc.Dispose();
        outerAccessor.Dispose();
        mmf.Dispose();
    }

    public IEnumerable<(string Path, PfsReader.File File)> Files()
    {
        IEnumerable<(string, PfsReader.File)> Walk(PfsReader.Dir d, string prefix)
        {
            foreach (var n in d.children)
            {
                string p = prefix == "" ? n.name : prefix + "/" + n.name;
                if (n is PfsReader.Dir sub) foreach (var x in Walk(sub, p)) yield return x;
                else if (n is PfsReader.File f)
                {
                    if (p == "sce_discmap_patch.plt") continue;   // same rule as the merge engine
                    if (f.size != f.compressed_size)
                        throw new NotSupportedException(p + ": per-file PFSC compression is not supported by .pkgz");
                    yield return (p, f);
                }
            }
        }
        return Walk(Inner.GetURoot(), "");
    }

    public IEnumerable<(string Path, PfsReader.Dir Dir)> Directories()
    {
        IEnumerable<(string, PfsReader.Dir)> Walk(PfsReader.Dir d, string prefix)
        {
            foreach (var n in d.children)
            {
                if (n is not PfsReader.Dir sub) continue;
                string p = prefix == "" ? n.name : prefix + "/" + n.name;
                yield return (p, sub);
                foreach (var x in Walk(sub, p)) yield return x;
            }
        }
        return Walk(Inner.GetURoot(), "");
    }

    public IEnumerable<(string Name, uint MetaId, bool Encrypted, byte[] Plain)> BodyEntries()
    {
        foreach (var m in Pkg.Metas.Metas)
        {
            if (Gp4Creator.GeneratedEntries.Contains(m.id) || !EntryNames.IdToName.ContainsKey(m.id)) continue;
            string name = EntryNames.IdToName[m.id];
            byte[] plain = ReadEntryPlain(name, m);
            yield return (name, (uint)m.id, m.Encrypted, plain);
        }
    }

    byte[] ReadEntryPlain(string name, MetaEntry m)
    {
        long padded = m.Encrypted ? ((m.DataSize + 15) & ~15L) : m.DataSize;
        var raw = new byte[padded];
        using (var v = mmf.CreateViewStream((long)m.DataOffset, padded, MemoryMappedFileAccess.Read))
        {
            int got = 0;
            while (got < raw.Length)
            {
                int n = v.Read(raw, got, raw.Length - got);
                if (n <= 0) break;
                got += n;
            }
        }
        if (!m.Encrypted) { Array.Resize(ref raw, (int)m.DataSize); return raw; }
        var plain = Entry.Decrypt(raw, Pkg.Header.content_id, Zero, m);
        Array.Resize(ref plain, (int)m.DataSize);
        return plain;
    }

    public string CreatedUtc()
    {
        foreach (var (name, _, _, plain) in BodyEntries())
        {
            if (name != "param.sfo" || plain.Length == 0) continue;
            try
            {
                var sfo = ParamSfo.FromStream(new MemoryStream(plain));
                var meta = sfo["PUBTOOLINFO"] as Utf8Value;
                if (meta == null) break;
                string cd = "", ct = "";
                foreach (var kv in meta.Value.Split(','))
                {
                    var p = kv.Split('=');
                    if (p.Length != 2) continue;
                    if (p[0] == "c_date" && p[1].Length >= 8)
                        cd = p[1].Substring(0, 4) + "-" + p[1].Substring(4, 2) + "-" + p[1].Substring(6, 2);
                    if (p[0] == "c_time" && p[1].Length >= 6)
                        ct = " " + p[1].Substring(0, 2) + ":" + p[1].Substring(2, 2) + ":" + p[1].Substring(4, 2);
                }
                if (cd != "")
                    return DateTime.Parse(cd + ct, System.Globalization.CultureInfo.InvariantCulture).ToUniversalTime().ToString("o");
            }
            catch { /* metadata is cosmetic; never fail the transform over it */ }
            break;
        }
        return "";
    }
}

public sealed class MemoryReaderBlobSource : IBlobSource
{
    readonly IMemoryReader reader;
    readonly long offset;
    public MemoryReaderBlobSource(IMemoryReader reader, long offset, long size)
    {
        this.reader = reader; this.offset = offset; Size = size;
    }
    public long Size { get; }
    public int Read(long position, byte[] buffer, int bufferOffset, int count)
    {
        reader.Read(offset + position, buffer, bufferOffset, count);
        return count;
    }
}

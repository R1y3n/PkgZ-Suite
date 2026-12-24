using System;
using System.Collections.Generic;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Linq;
using LibOrbisPkg.Rif;
using LibOrbisPkg.Util;
using System.Threading.Tasks;
using System.Security.Cryptography;

namespace LibOrbisPkg.PKG
{
  public class PkgBuilder
  {
    private PkgProperties project;
    private byte[] EKPFS;
    private Action<string> Logger;

    private PFS.PfsBuilder innerPfs;
    private PFS.PfsBuilder outerPfs;
    private Pkg pkg;

    public PkgBuilder(PkgProperties proj)
    {
      project = proj;
      EKPFS = Crypto.ComputeKeys(project.ContentId, project.Passcode, 1);
    }

    /// <summary>
    /// Writes your PKG to the given file.
    /// </summary>
    /// <param name="filename">Output filename</param>
    /// <param name="Logger">Log lines are written as calls to this function, if provided</param>
    /// <returns>Completed Pkg structure</returns>
    public Pkg Write(string filename, Action<string> logger = null)
    {
      Logger = logger ?? Console.WriteLine;
      InitPkg();
      var totalSize = (long)(pkg.Header.body_offset + pkg.Header.body_size + pkg.Header.pfs_image_size);
      Tuple<byte[], byte[]> precomputed = null;
      // Reserve the disk space up front (posix_fallocate on Linux): contiguous extents, no lazy allocation during the
      // page-fault storm, and a clean IOException instead of a SIGBUS crash if the disk fills mid-write.
      using (new FileStream(filename, new FileStreamOptions
      {
        Mode = FileMode.Create, Access = FileAccess.ReadWrite, Share = FileShare.None, PreallocationSize = totalSize
      })) { }
      var pkgFile = MemoryMappedFile.CreateFromFile(
        filename,
        FileMode.Open,
        mapName: null,
        totalSize);
      if (pkg.Header.content_type != ContentType.AL)
      {
        bool gd = pkg.Header.content_type == ContentType.GD;
        if (gd)
        {
          // PlayGo chunk digests are produced inside the signing workers (see PfsBuilder.ChunkDigestTarget)
          outerPfs.ChunkDigestTarget = pkg.ChunkSha.FileData;
          outerPfs.ChunkDigestBase = (long)pkg.Header.pfs_image_offset / 0x10000;
        }
        outerPfs.WriteImage(pkgFile, (long)pkg.Header.pfs_image_offset);
        Logger(gd && !outerPfs.ChunkDigestsComputed
          ? "Calculating PlayGo and image digests in one pass..."
          : "Calculating image digests...");
        precomputed = ComputeImageDigests(pkg, pkgFile, gd && !outerPfs.ChunkDigestsComputed);
      }
      using (var pkgStream = pkgFile.CreateViewStream(0, totalSize, MemoryMappedFileAccess.ReadWrite))
        FinishPkg(pkgStream, precomputed);

      pkgFile.Dispose();
      return pkg;
    }

    /// <summary>
    /// Writes your PKG to the given stream.
    /// Assumes exclusive use of the stream (writes are absolute, relative to 0)
    /// </summary>
    /// <param name="s">Output PKG stream</param>
    /// <param name="logger">Log lines are written as calls to this function, if provided</param>
    /// <returns>Completed Pkg structure</returns>
    public Pkg Write(Stream s, Action<string> logger = null)
    {
      Logger = logger ?? Console.WriteLine;
      s.SetLength(0);
      InitPkg();
      s.SetLength((long)(pkg.Header.body_offset + pkg.Header.body_size + pkg.Header.pfs_image_size));
      if (pkg.Header.content_type != ContentType.AL)
      {
        s.Position = (long)pkg.Header.pfs_image_offset;
        outerPfs.WriteImage(new OffsetStream(s, (long)pkg.Header.pfs_image_offset));
        if (pkg.Header.content_type == ContentType.GD)
        {
          Logger("Calculating PlayGo digests...");
          CalcPlaygoDigests(pkg, s);
        }
      }
      FinishPkg(s);
      return pkg;
    }

    /// <summary>
    /// Sets up the PKG header, body, and PFS images
    /// </summary>
    private void InitPkg()
    {
      if (project.VolumeType == GP4.VolumeType.pkg_ps4_ac_nodata)
      {
        Logger("Preparing PKG header and body...");
        BuildPkg(0);
      }
      else
      {
        // Write PFS first, to get stream length
        Logger("Preparing inner PFS...");
        innerPfs = new PFS.PfsBuilder(PFS.PfsProperties.MakeInnerPFSProps(project), x => Logger($" [innerpfs] {x}"));
        Logger("Preparing outer PFS...");
        outerPfs = new PFS.PfsBuilder(PFS.PfsProperties.MakeOuterPFSProps(project, innerPfs, EKPFS), x => Logger($" [outerpfs] {x}"));
        Logger("Preparing PKG header and body...");
        BuildPkg(outerPfs.CalculatePfsSize());
      }
    }

    /// <summary>
    /// Computes the final digests and writes them to the PKG
    /// </summary>
    /// <param name="pkgStream">PKG file stream</param>
    private void FinishPkg(Stream pkgStream, Tuple<byte[], byte[]> precomputed = null)
    {
      if (pkg.Header.content_type != ContentType.AL)
      {
        // Set PFS Image 1st block and full SHA256 hashes (mount image)
        if (precomputed != null)
        {
          pkg.Header.pfs_signed_digest = precomputed.Item1;
          pkg.Header.pfs_image_digest = precomputed.Item2;
        }
        else
        {
          Logger("Calculating SHA256 of finished outer PFS...");
          pkg.Header.pfs_signed_digest = Crypto.Sha256(pkgStream, (long)pkg.Header.pfs_image_offset, 0x10000);
          pkg.Header.pfs_image_digest = Crypto.Sha256(pkgStream, (long)pkg.Header.pfs_image_offset, (long)pkg.Header.pfs_image_size);
        }
      }

      foreach(var a in pkg.CalcGeneralDigests())
        pkg.GeneralDigests.Set(a.Key, a.Value);

      // Write body now because it will make calculating hashes easier.
      var writer = new PkgWriter(pkgStream);
      writer.WriteBody(pkg, project.ContentId, project.Passcode);

      CalcBodyDigests(pkg, pkgStream);

      // Now write header
      pkgStream.Position = 0;
      writer.WriteHeader(pkg.Header);

      // Final Pkg digest and signature
      pkg.HeaderDigest = Crypto.Sha256(pkgStream, 0, 0xFE0);
      pkgStream.Position = 0xFE0;
      pkgStream.Write(pkg.HeaderDigest, 0, pkg.HeaderDigest.Length);
      byte[] header_sha256 = Crypto.Sha256(pkgStream, 0, 0x1000);
      pkgStream.Position = 0x1000;
      pkgStream.Write(pkg.HeaderSignature = Crypto.RSA2048EncryptKey(Keys.PkgSignKey, header_sha256), 0, 256);
    }

    /// <summary>Path of a file relative to the root-level sce_sys directory ("changeinfo/changeinfo.xml"), or null.</summary>
    public static string SceSysRelPath(LibOrbisPkg.PFS.FSFile f)
    {
      var parts = new List<string> { f.name };
      var d = f.Parent;
      while (d != null && d.Parent != null) { parts.Insert(0, d.name); d = d.Parent; }
      if (parts.Count >= 2 && parts[0] == "sce_sys") { parts.RemoveAt(0); return string.Join("/", parts); }
      return null;
    }

    /// <summary>
    /// Calculates and writes the digests for the body (entries / SC filesystem)
    /// </summary>
    /// <param name="pkg"></param>
    /// <param name="s"></param>
    private static void CalcBodyDigests(Pkg pkg, Stream s)
    {
      // Entry digests
      var digests = pkg.Digests;
      var digestsOffset = pkg.Metas.Metas.Where(m => m.id == EntryId.DIGESTS).First().DataOffset;
      for (var i = 1; i < pkg.Metas.Metas.Count; i++)
      {
        var meta = pkg.Metas.Metas[i];
        // Encrypted entries are stored (and hashed by Sony's tools) as whole 16-byte blocks.
        var hashLen = meta.Encrypted ? ((meta.DataSize + 15) & ~15u) : meta.DataSize;
        var hash = Crypto.Sha256(s, meta.DataOffset, hashLen);
        Buffer.BlockCopy(hash, 0, digests.FileData, 32 * i, 32);
        s.Position = digestsOffset + 32 * i;
        s.Write(hash, 0, 32);
      }

      // Body Digest: SHA256 hash of entire body segment
      pkg.Header.body_digest = Crypto.Sha256(s, (long)pkg.Header.body_offset, (long)pkg.Header.body_size);
      // Digest table hash: SHA256 hash of digest table
      pkg.Header.digest_table_hash = Crypto.Sha256(pkg.Digests.FileData);

      using (var ms = new MemoryStream())
      {
        // SC Entries Hash 1: Hash of 5 SC entries
        foreach (var entry in new Entry[] { pkg.EntryKeys, pkg.ImageKey, pkg.GeneralDigests, pkg.Metas, pkg.Digests })
        {
          new SubStream(s, entry.meta.DataOffset, entry.meta.DataSize).CopyTo(ms);
        }
        pkg.Header.sc_entries1_hash = Crypto.Sha256(ms);
        if (ms.Length != pkg.Header.main_ent_data_size)
        {
          throw new Exception("main_ent_data_size did not match SC entries 1 size. Report this bug.");
        }
        // SC Entries Hash 2: Hash of 4 SC entries
        ms.SetLength(0);
        foreach (var entry in new Entry[] { pkg.EntryKeys, pkg.ImageKey, pkg.GeneralDigests, pkg.Metas })
        {
          long size = entry.meta.DataSize;
          if(entry.Id == EntryId.METAS)
          {
            size = pkg.Header.sc_entry_count * 0x20;
          }
          new SubStream(s, entry.meta.DataOffset, size).CopyTo(ms);
        }
        pkg.Header.sc_entries2_hash = Crypto.Sha256(ms);
      }
    }

    /// <summary>
    /// One read pass over the finished outer PFS image that produces everything derived from its final bytes:
    /// the first-block digest, the whole-image digest (inherently sequential, so it runs on its own task) and, for GD
    /// packages, the PlayGo per-64-KiB chunk digests (parallel across all cores). The image is walked in 4 MiB windows so
    /// both consumers hit the same cache-hot data, and it is hashed straight from the mapping (no copies).
    /// </summary>
    private unsafe Tuple<byte[], byte[]> ComputeImageDigests(Pkg pkg, MemoryMappedFile file, bool playgo)
    {
      const int CH = 0x10000;
      const int WINDOW = 64;   // chunks per window (4 MiB)
      long size = (long)pkg.Header.pfs_image_size;
      long chunkOffset = (long)pkg.Header.pfs_image_offset / CH;
      long nChunks = size / CH;
      var chunkSha = playgo ? pkg.ChunkSha.FileData : null;
      using (var view = file.CreateViewAccessor((long)pkg.Header.pfs_image_offset, size, MemoryMappedFileAccess.Read))
      using (var inc = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
      {
        var h = view.SafeMemoryMappedViewHandle;
        byte* acquired = null;
        h.AcquirePointer(ref acquired);
        try
        {
          nint root = (nint)(acquired + view.PointerOffset);
          var signed = SHA256.HashData(new ReadOnlySpan<byte>((byte*)root, (int)Math.Min(size, CH)));
          for (long c0 = 0; c0 < nChunks; c0 += WINDOW)
          {
            long c1 = Math.Min(nChunks, c0 + WINDOW);
            long a0 = c0;
            var seq = System.Threading.Tasks.Task.Run(() => inc.AppendData(new ReadOnlySpan<byte>((byte*)root + a0 * CH, (int)((c1 - a0) * CH))));
            if (chunkSha != null)
              Parallel.For(c0, c1, new ParallelOptions { MaxDegreeOfParallelism = PFS.PfsBuilder.Threads }, () => new byte[32], (c, st, tmp) =>
              {
                SHA256.HashData(new ReadOnlySpan<byte>((byte*)root + c * CH, CH), tmp);
                Buffer.BlockCopy(tmp, 0, chunkSha, (int)(chunkOffset + c) * 4, 4);
                return tmp;
              }, _ => { });
            seq.Wait();
          }
          if (size % CH != 0)   // never happens for PFS images (whole 64 KiB blocks) but keep the digest exact
            inc.AppendData(new ReadOnlySpan<byte>((byte*)root + nChunks * CH, (int)(size - nChunks * CH)));
          return Tuple.Create(signed, inc.GetHashAndReset());
        }
        finally { h.ReleasePointer(); }
      }
    }

    private static void CalcPlaygoDigests(Pkg pkg, Stream s)
    {
      const int CHUNK_SIZE = 0x10000;
      for(long i = (long)pkg.Header.pfs_image_offset / CHUNK_SIZE; i < s.Length / CHUNK_SIZE; i++)
      {
        Buffer.BlockCopy(Crypto.Sha256(s, i * CHUNK_SIZE, CHUNK_SIZE), 0, pkg.ChunkSha.FileData, (int)i * 4, 4);
      }
    }

    private static void CalcPlaygoDigests(Pkg pkg, MemoryMappedFile file)
    {
      const int CHUNK_SIZE = 0x10000;
      int totalChunks = (int)(pkg.Header.pfs_image_size / CHUNK_SIZE);
      int chunkOffset = (int)(pkg.Header.pfs_image_offset / CHUNK_SIZE);
      var FileData = pkg.ChunkSha.FileData;
      using (var view = file.CreateViewAccessor(0, (long)pkg.Header.package_size, MemoryMappedFileAccess.Read))
      {
        Parallel.ForEach(
          Enumerable.Range(chunkOffset, totalChunks),
          () => Tuple.Create(SHA256.Create(), new byte[CHUNK_SIZE]),
          (chunk, _, local) =>
          {
            var (sha, buffer) = local;
            view.ReadArray((long)chunk * CHUNK_SIZE, buffer, 0, CHUNK_SIZE);
            Buffer.BlockCopy(sha.ComputeHash(buffer), 0, FileData, chunk * 4, 4);
            return local;
          },
          buffer => { buffer.Item1.Dispose(); });
      }
    }

    private ulong Align(ulong value, ulong align)
    {
      var remainder = value % align;
      if (remainder != 0)
        value += align - remainder;
      return value;
    }
    private long Align(long value, long align)
    {
      var remainder = value % align;
      if (remainder != 0)
        value += align - remainder;
      return value;
    }

    /// <summary>
    /// Creates the Pkg object. Initializes the header and body.
    /// </summary>
    public void BuildPkg(long pfsSize)
    {
      pkg = new Pkg();
      var volType = project.VolumeType;
      pkg.Header = new Header
      {
        CNTMagic = "\u007fCNT",
        flags = PKGFlags.Unknown,
        unk_0x08 = 0,
        unk_0x0C = 0xF,
        entry_count = 6,
        sc_entry_count = 6,
        entry_count_2 = 6,
        entry_table_offset = 0x2A80,
        main_ent_data_size = 0xD00,
        body_offset = 0x2000,
        body_size = 0x7E000,
        content_id = project.ContentId,
        drm_type = DrmType.PS4,
        content_type = VolTypeToContentType(volType),
        content_flags = ContentFlags.Unk_x8000000 | VolTypeToContentFlags(volType),
        // TODO
        promote_size = 0,
        version_date = 0x20161020,
        version_hash = 0x1738551,
        unk_0x88 = 0,
        unk_0x8C = 0,
        unk_0x90 = 0,
        unk_0x94 = 0,
        iro_tag = IROTag.None,
        ekc_version = 1,
        sc_entries1_hash = new byte[32],
        sc_entries2_hash = new byte[32],
        digest_table_hash = new byte[32],
        body_digest = new byte[32],
        unk_0x400 = 1
      };
      if (pkg.Header.content_type != ContentType.AL)
      {
        pkg.Header.pfs_image_count = 1;
        // Note: bit 0x2000000000000000 selects an alternate PFS key derivation (not compression); the builder uses the standard one.
        pkg.Header.pfs_flags = 0x80000000000003CCUL;
        pkg.Header.pfs_image_offset = 0x80000;
        pkg.Header.pfs_image_size = (ulong)pfsSize;
        pkg.Header.mount_image_offset = 0;
        pkg.Header.mount_image_size = 0;
        pkg.Header.package_size = (ulong)(0x80000 + pfsSize);
        pkg.Header.pfs_signed_size = 0x10000;
        pkg.Header.pfs_cache_size = 0xD0000;
        pkg.Header.pfs_image_digest = new byte[32];
        pkg.Header.pfs_signed_digest = new byte[32];
        pkg.Header.pfs_split_size_nth_0 = 0;
        pkg.Header.pfs_split_size_nth_1 = 0;
      }
      pkg.HeaderDigest = new byte[32];
      pkg.HeaderSignature = new byte[0x100];
      pkg.EntryKeys = new KeysEntry(
        project.ContentId, 
        project.Passcode);
      pkg.ImageKey = new GenericEntry(EntryId.IMAGE_KEY)
      {
        FileData = Crypto.RSA2048EncryptKey(RSAKeyset.FakeKeyset.Modulus, EKPFS)
      };
      pkg.GeneralDigests = new GeneralDigestsEntry();
      pkg.Metas = new MetasEntry();
      pkg.Digests = new GenericEntry(EntryId.DIGESTS);
      pkg.EntryNames = new NameTableEntry();
      pkg.LicenseDat = GenLicense();
      pkg.LicenseInfo = new GenericEntry(EntryId.LICENSE_INFO) { FileData = GenLicenseInfo() };
      var paramSfoFile = project.RootDir.GetFile("sce_sys/param.sfo");
      if(paramSfoFile == null)
      {
        throw new Exception("Missing param.sfo!");
      }
      using (var paramSfo = new MemoryStream())
      {
        paramSfoFile.Write(paramSfo);
        paramSfo.Position = 0;
        var sfo = SFO.ParamSfo.FromStream(paramSfo);
        pkg.ParamSfo = new SfoEntry(sfo);
        string date = "", time = "";
        if(project.CreationDate == default)
        {
          date = "c_date=" + DateTime.UtcNow.ToString("yyyyMMdd");
          if (project.UseCreationTime)
            time = ",c_time=" + DateTime.UtcNow.ToString("HHmmss");
        }
        else
        {
          date = "c_date=" + project.CreationDate.ToString("yyyyMMdd");
          if (project.UseCreationTime)
            time = ",c_time=" + project.CreationDate.ToString("HHmmss");
        }
        var sizeInfo = pkg.Header.content_type != ContentType.AL ? $",img0_l0_size={(pkg.Header.package_size + 0xFFFFF) / (1024 * 1024)}" +
          $",img0_l1_size=0" +
          $",img0_sc_ksize=512" +
          $",img0_pc_ksize=832" : "";
        sfo["PUBTOOLINFO"] = new SFO.Utf8Value("PUBTOOLINFO", date+time+sizeInfo, 0x200);
        sfo["PUBTOOLVER"] = new SFO.IntegerValue("PUBTOOLVER", 0x02890000);
      }
      
      pkg.PsReservedDat = new GenericEntry(EntryId.PSRESERVED_DAT) { FileData = new byte[0x2000] };
      pkg.Entries = new List<Entry>
      {
        pkg.EntryKeys,
        pkg.ImageKey,
        pkg.GeneralDigests,
        pkg.Metas,
        pkg.Digests,
        pkg.EntryNames
      };
      if (pkg.Header.content_type == ContentType.GD)
      {
        pkg.ChunkDat = PlayGo.ChunkDat.FromProject(project.ContentId);
        pkg.ChunkSha = new GenericEntry(EntryId.PLAYGO_CHUNK_SHA, "playgo-chunk.sha");
        pkg.ChunkXml = new GenericEntry(EntryId.PLAYGO_MANIFEST_XML, "playgo-manifest.xml")
        {
          FileData = PlayGo.Manifest.Default
        };
        // Add playgo entries for GD PKGs
        pkg.Entries.AddRange(new Entry[]
        {
          pkg.ChunkDat,
          pkg.ChunkSha,
          pkg.ChunkXml
        });
      }
      pkg.Entries.AddRange(new Entry[]
      { 
        pkg.LicenseDat,
        pkg.LicenseInfo,
        pkg.ParamSfo,
        pkg.PsReservedDat
      });
      foreach(var file in project.RootDir.GetAllChildrenFiles())
      {
        var rel = SceSysRelPath(file);
        if (rel == null || !EntryNames.NameToId.ContainsKey(rel)) continue;
        if (rel == "param.sfo") continue;
        var entry = new FileEntry(EntryNames.NameToId[rel], file.Write, (uint)file.Size);
        pkg.Entries.Add(entry);
      }
      pkg.Digests.FileData = new byte[pkg.Entries.Count * Pkg.HASH_SIZE];

      // 1st pass: set names
      foreach (var entry in pkg.Entries.OrderBy(e => e.Name))
      {
        pkg.EntryNames.GetOffset(entry.Name);
      }
      // 2nd pass: set sizes, offsets in meta table
      var dataOffset = pkg.Header.body_offset;
      var flagMap = new Dictionary<EntryId,uint>() {
        { EntryId.DIGESTS, 0x40000000 },
        { EntryId.ENTRY_KEYS, 0x60000000 },
        { EntryId.IMAGE_KEY, 0xE0000000 },
        { EntryId.GENERAL_DIGESTS, 0x60000000 },
        { EntryId.METAS, 0x60000000 },
        { EntryId.ENTRY_NAMES, 0x40000000 },
        { EntryId.LICENSE_DAT, 0x80000000 },
        { EntryId.LICENSE_INFO, 0x80000000 },
        { EntryId.NPBIND_DAT, 0x80000000 },
        { EntryId.NPTITLE_DAT, 0x80000000 },
      };
      var keyMap = new Dictionary<EntryId, uint>
      {
        { EntryId.IMAGE_KEY, 3u << 12 },
        { EntryId.LICENSE_DAT, 3u << 12 },
        { EntryId.LICENSE_INFO, 2u << 12 },
        { EntryId.NPBIND_DAT, 3u << 12 },
        { EntryId.NPTITLE_DAT, 3u << 12 },
      };
      foreach (var entry in pkg.Entries)
      {
        var e = new MetaEntry
        {
          id = entry.Id,
          NameTableOffset = pkg.EntryNames.GetOffset(entry.Name),
          DataOffset = (uint)dataOffset,
          DataSize = entry.Length,
          // TODO
          Flags1 = flagMap.GetOrDefault(entry.Id),
          Flags2 = keyMap.GetOrDefault(entry.Id),
        };
        pkg.Metas.Metas.Add(e);
        if(entry == pkg.Metas)
        {
          e.DataSize = (uint)pkg.Entries.Count * 32;
        }
        if(entry == pkg.ChunkSha)
        {
          // Estimate size of PKG *including* the ChunkSHA table itself. The table lives in the body, so
          // it can push the body over a 0x80000 alignment boundary; iterate to a fixed point.
          long others = (long)pkg.Header.body_offset + pkg.Entries.Where(x => x != pkg.ChunkSha).Sum(x => Align(x.Length, 16));
          long shaSize = 0, pkgSize = 0;
          for (int it = 0; it < 8; it++)
          {
            pkgSize = Align(others + Align(shaSize, 16), 0x80000) + pfsSize;
            long ns = (pkgSize / 0x10000L) * 4 + 64;   // + slack
            if (ns == shaSize) break;
            shaSize = ns;
          }
          e.DataSize = (uint)shaSize;
        }

        dataOffset = Align(dataOffset + e.DataSize, 16);
        entry.meta = e;
      }
      ulong bodySize = dataOffset - pkg.Header.body_offset;
      pkg.Metas.Metas.Sort((e1, e2) => e1.id.CompareTo(e2.id));
      pkg.Header.entry_count = (uint)pkg.Entries.Count;
      pkg.Header.entry_count_2 = (ushort)pkg.Entries.Count;
      pkg.Header.body_size = Align(pkg.Header.body_offset + bodySize, 0x80000) - pkg.Header.body_offset;
      pkg.Header.main_ent_data_size = (uint)(new Entry[] { pkg.EntryKeys, pkg.ImageKey, pkg.GeneralDigests, pkg.Metas, pkg.Digests }).Sum(x => x.Length);
      if (pkg.Header.content_type != ContentType.AL)
      {
        pkg.Header.pfs_image_offset = pkg.Header.body_offset + pkg.Header.body_size;
        pkg.Header.package_size = pkg.Header.mount_image_size = pkg.Header.body_size + pkg.Header.body_offset + pkg.Header.pfs_image_size;
      }
      if (pkg.Header.content_type == ContentType.GD)
      {
        // Important sizes for PlayGo ChunkDat
        pkg.ChunkSha.FileData = new byte[4 * (pkg.Header.package_size / 0x10000)];
        if (pkg.ChunkSha.FileData.Length > pkg.ChunkSha.meta.DataSize)
        {
          throw new Exception("Playgo Chunk hash file was not allocated enough space. Report this as a bug");
        }
        pkg.ChunkSha.meta.DataSize = (uint)pkg.ChunkSha.FileData.Length;
        pkg.ChunkDat.MchunkAttrs[0].size = pkg.Header.package_size;
        pkg.ChunkDat.InnerMChunkAttrs[0].size = (ulong)innerPfs.CalculatePfsSize();
        // GD pkgs set promote_size to the size of the PKG before the PFS image?
        pkg.Header.promote_size = (uint)(pkg.Header.body_size + pkg.Header.body_offset);
      }
    }

    private LicenseDat GenLicense()
    {
      return new LicenseDat(
        pkg.Header.content_id,
        pkg.Header.content_type,
        project.EntitlementKey?.FromHexCompact());
    }

    private byte[] GenLicenseInfo()
    {
      var info = new LicenseInfo(
        pkg.Header.content_id,
        pkg.Header.content_type,
        project.EntitlementKey?.FromHexCompact());
      using (var ms = new MemoryStream())
      {
        new LicenseInfoWriter(ms).Write(info);
        ms.SetLength(0x200);
        return ms.ToArray();
      }
    }

    private ContentType VolTypeToContentType(GP4.VolumeType t)
    {
      switch (t)
      {
        case GP4.VolumeType.pkg_ps4_app:
          return ContentType.GD;
        case GP4.VolumeType.pkg_ps4_patch:
          return ContentType.DP;
        case GP4.VolumeType.pkg_ps4_remaster:
          return ContentType.DP;
        case GP4.VolumeType.pkg_ps4_ac_data:
        case GP4.VolumeType.pkg_ps4_sf_theme:
        case GP4.VolumeType.pkg_ps4_theme:
          return ContentType.AC;
        case GP4.VolumeType.pkg_ps4_ac_nodata:
          return ContentType.AL;
        default:
          return 0;
      }
    }

    private ContentFlags VolTypeToContentFlags(GP4.VolumeType t)
    {
      switch (t)
      {
        case GP4.VolumeType.pkg_ps4_app:
        case GP4.VolumeType.pkg_ps4_ac_data:
        case GP4.VolumeType.pkg_ps4_sf_theme:
        case GP4.VolumeType.pkg_ps4_theme:
          return ContentFlags.GD_AC;
        case GP4.VolumeType.pkg_ps4_patch:
        case GP4.VolumeType.pkg_ps4_remaster:
          // TODO
          return ContentFlags.SUBSEQUENT_PATCH;
        case GP4.VolumeType.pkg_ps4_ac_nodata:
          // TODO
          return 0;
        default:
          return 0;
      }
    }
  }
}

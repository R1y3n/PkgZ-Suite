// Writes the custom .pkgz container from a finished fake PKG.
using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LibOrbisPkg.SFO;

namespace FpkgZ.Pkgz;

public enum PkgzChunking
{
    /// <summary>Chunk only blobs too big for the single-buffer path (>= 1 GiB). Everything else is written exactly as format v1.</summary>
    Auto,
    /// <summary>Chunk every blob of 128 MiB or more: compression/verification of one big file then uses all cores. Needs a v2-aware reader.</summary>
    Always,
}

public static class PkgzWriter
{
    /// <summary>Set from the command line (--pkgz-chunked) or the PKGZ_CHUNKED=1 environment variable.</summary>
    public static PkgzChunking Chunking = Environment.GetEnvironmentVariable("PKGZ_CHUNKED") == "1" ? PkgzChunking.Always : PkgzChunking.Auto;
    static long EnvMiB(string name, long defMiB) => long.TryParse(Environment.GetEnvironmentVariable(name), out var v) && v > 0 ? v : defMiB;
    /// <summary>Raw bytes per chunk (PKGZ_CHUNK_MB overrides; mainly for testing).</summary>
    public static readonly long ChunkRawSize = EnvMiB("PKGZ_CHUNK_MB", 64) << 20;
    static readonly long AutoChunkThreshold = 1L << 30;
    /// <summary>Minimum blob size chunked in "always" mode (PKGZ_CHUNK_MIN_MB overrides; mainly for testing).</summary>
    static readonly long AlwaysChunkThreshold = EnvMiB("PKGZ_CHUNK_MIN_MB", 128) << 20;
    static bool UseChunked(long size) => size >= (Chunking == PkgzChunking.Always ? AlwaysChunkThreshold : AutoChunkThreshold);

    sealed class Pending
    {
        public IBlobSource Source;
        public PkgzBlob Blob;
        public PkgzCodec Codec;
    }

    /// <param name="phase">id, label, percent</param>
    /// <param name="tick">done, total, pctLo, pctHi</param>
    public static void Write(
        string pkgPath,
        string outPath,
        IEnumerable<PkgzSource> sources,
        Action<string> log,
        Action<string, string, double> phase,
        Action<long, long, double, double> tick,
        bool verify)
    {
        phase("analyzing", "Analyzing the package data", 56.0);
        using var src = PackageSource.Open(pkgPath);
        var manifest = new PkgzManifest
        {
            ContentId = src.Pkg.Header.content_id ?? "",
            Passcode = PackageSource.Zero,
            PfsFlags = src.Pkg.Header.pfs_flags,
            PfsSeed = Convert.ToBase64String(src.Inner.Header.Seed ?? Array.Empty<byte>()),
            Ekpfs = Convert.ToBase64String(src.Ekpfs),
            PfsBlockSize = src.Inner.Header.BlockSize,
            PfscSectorSize = (uint)src.Pfsc.SectorSize,
            Created = src.CreatedUtc(),
            Sources = new List<PkgzSource>(sources),
        };

        // category / app version from the merged param.sfo
        foreach (var (name, _, _, plain) in src.BodyEntries())
        {
            if (name != "param.sfo" || plain.Length == 0) continue;
            try
            {
                var sfo = ParamSfo.FromStream(new MemoryStream(plain));
                manifest.Category = (sfo["CATEGORY"] as Utf8Value)?.Value ?? "";
                manifest.AppVer = (sfo["APP_VER"] as Utf8Value)?.Value ?? "";
            }
            catch { /* cosmetic only */ }
            break;
        }

        var pending = new List<Pending>();
        foreach (var (name, metaId, encrypted, plain) in src.BodyEntries())
        {
            var blob = new PkgzBlob { RawSize = plain.Length };
            var entry = new PkgzEntry { Name = name, MetaId = metaId, Size = plain.Length, Encrypted = encrypted, Blob = manifest.Blobs.Count };
            manifest.Blobs.Add(blob);
            manifest.Entries.Add(entry);
            pending.Add(new Pending { Source = new BytesBlobSource(plain), Blob = blob });
        }

        foreach (var (path, f) in src.Files())
        {
            var blob = new PkgzBlob { RawSize = f.size };
            var info = src.Inner.GetInodeInfo(f.ino);
            var node = new PkgzNode
            {
                Path = path, Size = f.size, Ino = f.ino, Blob = manifest.Blobs.Count,
                Mode = info.Mode, Nlink = info.Nlink, Flags = info.Flags, Uid = info.Uid, Gid = info.Gid, Blocks = info.Blocks,
                Times = new[] { info.Time1Sec, info.Time2Sec, info.Time3Sec, info.Time4Sec },
                TimesNsec = new[] { info.Time1Nsec, info.Time2Nsec, info.Time3Nsec, info.Time4Nsec },
            };
            manifest.Blobs.Add(blob);
            manifest.Files.Add(node);
            pending.Add(new Pending { Source = new MemoryReaderBlobSource(f.GetView(), 0, f.size), Blob = blob });
        }

        foreach (var (path, d) in src.Directories())
        {
            var info = src.Inner.GetInodeInfo(d.ino);
            manifest.Directories.Add(new PkgzNode
            {
                Path = path, Ino = d.ino,
                Mode = info.Mode, Nlink = info.Nlink, Flags = info.Flags, Uid = info.Uid, Gid = info.Gid, Blocks = info.Blocks,
                Times = new[] { info.Time1Sec, info.Time2Sec, info.Time3Sec, info.Time4Sec },
                TimesNsec = new[] { info.Time1Nsec, info.Time2Nsec, info.Time3Nsec, info.Time4Nsec },
            });
        }

        string tempOut = outPath + ".partial";
        try
        {
            phase("compressing", "Compressing into .pkgz", 58.0);
            long dataOffset = PkgzFormat.HeaderSize;
            using (var fs = new FileStream(tempOut, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 20))
            {
                fs.SetLength(PkgzFormat.HeaderSize);
                fs.Position = dataOffset;
                // Blobs are analysed + compressed concurrently (bounded by core count and by raw bytes in flight) and
                // written strictly in manifest order, so the container layout is identical to the sequential version.
                // Each blob is read from the package exactly once; its raw SHA-256 comes from that same buffer.
                bool anyChunked = false;
                int window = Math.Max(1, Environment.ProcessorCount);
                long inflightCap = Math.Max(1L << 29, Math.Min(1L << 31, (long)GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 4));
                long inflight = 0;
                var queue = new Queue<(int idx, long size, System.Threading.Tasks.Task<BlobResult> task)>();

                void Drain()
                {
                    var (idx, size, task) = queue.Dequeue();
                    var r = task.GetAwaiter().GetResult();
                    inflight -= size;
                    var p = pending[idx];
                    p.Blob.Codec = PkgzAnalyzer.CodecName(r.Codec);
                    p.Blob.PackedSize = r.Packed.Length;
                    p.Blob.Offset = fs.Position;
                    p.Blob.Sha256 = r.PackedSha;
                    p.Blob.RawSha256 = r.RawSha;
                    fs.Write(r.Packed, 0, r.Packed.Length);

                    manifest.Stats.Blobs++;
                    manifest.Stats.BytesIn += p.Source.Size;
                    manifest.Stats.BytesOut += r.Packed.Length;
                    if (r.Codec == PkgzCodec.Xz) manifest.Stats.Xz++;
                    else if (r.Codec == PkgzCodec.Zstd) manifest.Stats.Zstd++;
                    else { manifest.Stats.Stored++; manifest.Stats.SkippedBytes += p.Source.Size; }
                    if ((idx + 1) % 8 == 0 || idx == pending.Count - 1)
                        tick(idx + 1, pending.Count, 58.0, 92.0);
                }

                for (int i = 0; i < pending.Count; i++)
                {
                    long size = pending[i].Source.Size;
                    // keep at least one blob in flight so a single huge blob can never deadlock the window
                    while (queue.Count > 0 && (queue.Count >= window || inflight + size > inflightCap)) Drain();
                    if (UseChunked(size))
                    {
                        // Streaming path for big blobs: keeps order by finishing everything queued first, then reads this
                        // blob chunk by chunk (never the whole blob in memory) and compresses the chunks on all cores.
                        while (queue.Count > 0) Drain();
                        var big = pending[i];
                        ProcessLarge(big.Source, big.Blob, fs, out var bcodec, out var bpacked);
                        manifest.Stats.Blobs++;
                        manifest.Stats.BytesIn += size;
                        manifest.Stats.BytesOut += bpacked;
                        if (bcodec == PkgzCodec.Xz) manifest.Stats.Xz++;
                        else if (bcodec == PkgzCodec.Zstd) manifest.Stats.Zstd++;
                        else { manifest.Stats.Stored++; manifest.Stats.SkippedBytes += size; }
                        anyChunked |= big.Blob.ChunkSize != 0;
                        if ((i + 1) % 8 == 0 || i == pending.Count - 1) tick(i + 1, pending.Count, 58.0, 92.0);
                        continue;
                    }
                    var blobSrc = pending[i].Source;
                    inflight += size;
                    queue.Enqueue((i, size, System.Threading.Tasks.Task.Run(() => ProcessBlob(blobSrc))));
                }
                while (queue.Count > 0) Drain();

                if (anyChunked) manifest.Version = PkgzFormat.ChunkedVersion;
                phase("finishing", "Writing .pkgz manifest", 94.0);
                long manifestOffset = fs.Position;
                byte[] json = JsonSerializer.SerializeToUtf8Bytes(manifest, ManifestJson.Options);
                fs.Write(json, 0, json.Length);
                long total = fs.Position;

                var header = new byte[PkgzFormat.HeaderSize];
                PutAscii(header, 0x00, PkgzFormat.Magic, 4);
                Put16(header, 0x04, manifest.Version);
                Put16(header, 0x06, PkgzFormat.HeaderSize);
                Put64(header, 0x08, (ulong)manifestOffset);
                Put64(header, 0x10, (ulong)json.Length);
                Put64(header, 0x18, (ulong)dataOffset);
                Put64(header, 0x20, (ulong)total);
                PutAscii(header, PkgzFormat.ContentIdOffset, manifest.ContentId, PkgzFormat.ContentIdLength);
                fs.Position = 0;
                fs.Write(header, 0, header.Length);
                fs.Flush(true);
            }

            if (verify) Verify(tempOut, log);
            File.Move(tempOut, outPath, true);
            log($"wrote {outPath}  {new FileInfo(outPath).Length / 1048576.0:F1} MiB " +
                $"(xz {manifest.Stats.Xz}, zstd {manifest.Stats.Zstd}, stored {manifest.Stats.Stored})");
        }
        finally
        {
            try { if (File.Exists(tempOut)) File.Delete(tempOut); } catch { /* best effort */ }
        }
    }

    /// <summary>
    /// Big blob, constant memory: sequential chunk reads, parallel per-chunk compression (bounded window), in-order output.
    /// Store blobs are copied straight through and keep the plain v1 layout. Compressed blobs become "chunked": each
    /// 64 MiB of raw data is an independent codec stream, listed in blob.Chunks (packed lengths).
    /// </summary>
    static void ProcessLarge(IBlobSource source, PkgzBlob blob, Stream fs, out PkgzCodec codecUsed, out long packedTotal)
    {
        var decision = PkgzAnalyzer.Analyze(source);
        var codec = decision.Codec;
        long size = source.Size;
        blob.Offset = fs.Position;
        using var rawHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var packedHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long total = 0;
        if (codec == PkgzCodec.Store)
        {
            var buf = new byte[1 << 20];
            for (long pos = 0; pos < size;)
            {
                int n = source.Read(pos, buf, 0, (int)Math.Min(buf.Length, size - pos));
                if (n <= 0) throw new EndOfStreamException("blob source ended early");
                rawHash.AppendData(buf, 0, n); packedHash.AppendData(buf, 0, n);
                fs.Write(buf, 0, n);
                pos += n;
            }
            total = size;
        }
        else
        {
            var chunks = new List<long>();
            int window = Math.Max(1, Math.Min(Environment.ProcessorCount, 8));
            var q = new Queue<System.Threading.Tasks.Task<byte[]>>();
            void Finish()
            {
                var packed = q.Dequeue().GetAwaiter().GetResult();
                packedHash.AppendData(packed); fs.Write(packed, 0, packed.Length);
                chunks.Add(packed.Length); total += packed.Length;
            }
            for (long pos = 0; pos < size; pos += ChunkRawSize)
            {
                int len = (int)Math.Min(ChunkRawSize, size - pos);
                var raw = new byte[len];
                for (int got = 0; got < len;)
                {
                    int n = source.Read(pos + got, raw, got, len - got);
                    if (n <= 0) throw new EndOfStreamException("blob source ended early");
                    got += n;
                }
                rawHash.AppendData(raw);
                var c = codec;
                q.Enqueue(System.Threading.Tasks.Task.Run(() =>
                {
                    var z = PkgzAnalyzer.Compress(new BytesBlobSource(raw), c);
                    return z.Length < raw.Length ? z : raw;   // packed length == raw length  <=>  chunk stored raw
                }));
                while (q.Count >= window) Finish();
            }
            while (q.Count > 0) Finish();
            blob.ChunkSize = ChunkRawSize;
            blob.Chunks = chunks;
        }
        blob.Codec = PkgzAnalyzer.CodecName(codec);
        packedTotal = total;
        blob.PackedSize = total;
        blob.Sha256 = Hex(packedHash.GetHashAndReset());
        blob.RawSha256 = Hex(rawHash.GetHashAndReset());
        codecUsed = codec;
    }

    /// <summary>Streaming verification of one blob (chunked, or stored): never holds more than one chunk in memory.</summary>
    static bool VerifyStreaming(Microsoft.Win32.SafeHandles.SafeFileHandle rh, PkgzBlob b)
    {
        using var rawHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var packedHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long off = b.Offset, rawDone = 0;
        var codec = PkgzAnalyzer.ParseCodec(b.Codec);
        if (b.Chunks == null)   // stored blob, any size
        {
            var buf = new byte[1 << 20];
            for (long done = 0; done < b.PackedSize;)
            {
                int n = RandomAccess.Read(rh, buf.AsSpan(0, (int)Math.Min(buf.Length, b.PackedSize - done)), b.Offset + done);
                if (n <= 0) return false;
                packedHash.AppendData(buf, 0, n); rawHash.AppendData(buf, 0, n); done += n;
            }
            rawDone = b.PackedSize;
        }
        else
        {
            if (b.ChunkSize <= 0) return false;
            foreach (long plen in b.Chunks)
            {
                var packed = new byte[plen];
                for (int got = 0; got < plen;)
                {
                    int n = RandomAccess.Read(rh, packed.AsSpan(got), off + got);
                    if (n <= 0) return false;
                    got += n;
                }
                off += plen;
                packedHash.AppendData(packed);
                long rawLen = Math.Min(b.ChunkSize, b.RawSize - rawDone);
                var raw = plen == rawLen ? packed : PkgzAnalyzer.Decompress(packed, codec, (int)rawLen);
                if (raw.Length != rawLen) return false;
                rawHash.AppendData(raw); rawDone += rawLen;
            }
        }
        return rawDone == b.RawSize && Hex(packedHash.GetHashAndReset()) == b.Sha256
            && (b.RawSha256 == "" || Hex(rawHash.GetHashAndReset()) == b.RawSha256);
    }

    sealed class BlobResult { public PkgzCodec Codec; public byte[] Packed; public string PackedSha, RawSha; }

    static BlobResult ProcessBlob(IBlobSource source)
    {
        byte[] raw = PkgzAnalyzer.ReadAll(source);                    // the only read of this blob
        var mem = new BytesBlobSource(raw);
        var decision = PkgzAnalyzer.Analyze(mem);
        byte[] packed = decision.Codec == PkgzCodec.Store ? raw : PkgzAnalyzer.Compress(mem, decision.Codec);
        if (decision.Codec != PkgzCodec.Store && packed.Length >= raw.Length * PkgzAnalyzer.MinGain)
        {
            packed = raw;
            decision.Codec = PkgzCodec.Store;
        }
        string rawSha = Hex(SHA256.HashData(raw));
        string packedSha = ReferenceEquals(packed, raw) ? rawSha : Hex(SHA256.HashData(packed));
        return new BlobResult { Codec = decision.Codec, Packed = packed, PackedSha = packedSha, RawSha = rawSha };
    }

    public static void Verify(string path, Action<string> log)
    {
        using var fs = File.OpenRead(path);
        var header = new byte[PkgzFormat.HeaderSize];
        fs.ReadExactly(header, 0, header.Length);
        if (Encoding.ASCII.GetString(header, 0, 4) != PkgzFormat.Magic) throw new InvalidDataException("not a .pkgz file");
        long manifestOffset = (long)Get64(header, 0x08);
        int manifestLength = (int)Get64(header, 0x10);
        fs.Position = manifestOffset;
        var json = new byte[manifestLength];
        fs.ReadExactly(json, 0, json.Length);
        var m = JsonSerializer.Deserialize<PkgzManifest>(json, ManifestJson.Options)
            ?? throw new InvalidDataException("empty .pkgz manifest");
        int bad = 0;
        // Verification reads each blob independently, so check several at once (positional reads, no shared file position).
        using var rh = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);
        System.Threading.Tasks.Parallel.ForEach(m.Blobs,
            new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) },
            b =>
            {
                if (b.Chunks != null || b.PackedSize > (1L << 30))
                {
                    if (!VerifyStreaming(rh, b)) System.Threading.Interlocked.Increment(ref bad);
                    return;
                }
                var packed = new byte[b.PackedSize];
                int got = 0;
                while (got < packed.Length) { int n = RandomAccess.Read(rh, packed.AsSpan(got), b.Offset + got); if (n <= 0) break; got += n; }
                bool ok = got == packed.Length && Hex(SHA256.HashData(packed)) == b.Sha256;
                if (ok)
                {
                    var raw = PkgzAnalyzer.Decompress(packed, PkgzAnalyzer.ParseCodec(b.Codec), (int)b.RawSize);
                    ok = raw.Length == b.RawSize && (b.RawSha256 == "" || Hex(SHA256.HashData(raw)) == b.RawSha256);
                }
                if (!ok) System.Threading.Interlocked.Increment(ref bad);
            });
        if (bad > 0) throw new InvalidDataException($"{bad} .pkgz blob(s) failed verification");
        log("  .pkgz verification: all " + m.Blobs.Count + " blobs round-trip");
    }

    static string Hex(byte[] b) => Convert.ToHexString(b);

    static void Put16(byte[] b, int off, int v) { b[off] = (byte)v; b[off + 1] = (byte)(v >> 8); }
    static void Put64(byte[] b, int off, ulong v) { for (int i = 0; i < 8; i++) b[off + i] = (byte)(v >> (8 * i)); }
    static ulong Get64(byte[] b, int off) { ulong v = 0; for (int i = 0; i < 8; i++) v |= (ulong)b[off + i] << (8 * i); return v; }
    static void PutAscii(byte[] b, int off, string s, int max)
    {
        var bytes = Encoding.ASCII.GetBytes(s ?? "");
        Array.Copy(bytes, 0, b, off, Math.Min(bytes.Length, max));
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LibOrbisPkg.Util;

namespace LibOrbisPkg.PFS
{
  /// <summary>
  /// Says where the already-PFSC-compressed sectors holding a file's data live in a SOURCE inner image,
  /// so the builder can copy them verbatim instead of decompressing and recompressing.
  /// </summary>
  public class PfscSectorSource
  {
    public PFSCReader Reader;
    /// <summary>For each 64 KiB block of the file: the block index inside the source inner image.</summary>
    public int[] Blocks;
    /// <summary>Re-deflate blocks the source stored compressed with ZlibEngine (level 6, 4 KiB window) instead of copying them.</summary>
    public bool Recompress;
  }

  /// <summary>A write-mostly stream that only remembers the 64 KiB blocks that were actually written.</summary>
  class SparseBlockStream : Stream
  {
    readonly int bs;
    readonly Dictionary<long, byte[]> blocks = new Dictionary<long, byte[]>();
    long pos, len;
    public SparseBlockStream(int blockSize) { bs = blockSize; }
    public Dictionary<long, byte[]> Blocks { get { return blocks; } }
    public override bool CanRead { get { return true; } }
    public override bool CanSeek { get { return true; } }
    public override bool CanWrite { get { return true; } }
    public override long Length { get { return len; } }
    public override long Position { get { return pos; } set { pos = value; } }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin)
    {
      pos = origin == SeekOrigin.Begin ? offset : origin == SeekOrigin.Current ? pos + offset : len + offset;
      return pos;
    }
    public override void SetLength(long value) { len = value; }
    public override int Read(byte[] buffer, int offset, int count)
    {
      int done = 0;
      while (done < count)
      {
        long b = pos / bs; int o = (int)(pos % bs); int n = Math.Min(count - done, bs - o);
        byte[] blk;
        if (blocks.TryGetValue(b, out blk)) Buffer.BlockCopy(blk, o, buffer, offset + done, n);
        else Array.Clear(buffer, offset + done, n);
        pos += n; done += n;
      }
      return done;
    }
    public override void Write(byte[] buffer, int offset, int count)
    {
      int done = 0;
      while (done < count)
      {
        long b = pos / bs; int o = (int)(pos % bs); int n = Math.Min(count - done, bs - o);
        byte[] blk;
        if (!blocks.TryGetValue(b, out blk)) { blk = new byte[bs]; blocks[b] = blk; }
        Buffer.BlockCopy(buffer, offset + done, blk, o, n);
        pos += n; done += n;
      }
      if (pos > len) len = pos;
    }
  }

  /// <summary>
  /// Builds the PFSC-wrapped inner image (pfs_image.dat) by transplanting compressed sectors from source images.
  /// Blocks that no source provides (inodes, dirents, generated files) are stored uncompressed.
  /// </summary>
  class PfscAssembler
  {
    const int BS = 0x10000;
    readonly long blocksTotal;
    readonly long headerSize;
    readonly int[] sizes;
    readonly PfscSectorSource[] srcFile;
    readonly int[] srcBlock;
    readonly bool[] recompress;
    readonly SparseBlockStream meta;
    // Pass A already deflated every recompressed block; keep the results (bounded) so pass B does not deflate them again.
    byte[][] zcache;
    long zcacheBudget = 1L << 30;
    void CacheZ(long i, byte[] z)
    {
      if (z.Length >= BS) return;
      if (System.Threading.Interlocked.Add(ref zcacheBudget, -z.Length) < 0) { System.Threading.Interlocked.Add(ref zcacheBudget, z.Length); return; }
      zcache[i] = z;
    }
    public readonly long TotalSize;
    public readonly long LogicalSize;

    public PfscAssembler(PfsBuilder b)
    {
      LogicalSize = b.CalculatePfsSize();
      blocksTotal = (LogicalSize + BS - 1) / BS;
      headerSize = new PFSCWriter(LogicalSize).HeaderSize;
      sizes = new int[blocksTotal];
      for (long i = 0; i < blocksTotal; i++) sizes[i] = BS;
      srcFile = new PfscSectorSource[blocksTotal];
      srcBlock = new int[blocksTotal];
      recompress = new bool[blocksTotal];

      // Run the inner builder once: files that have a transplant source write nothing, so only
      // generated blocks (header, inodes, dirents, keystone ...) land in 'meta'.
      meta = new SparseBlockStream(BS);
      b.WriteImage(meta);

      foreach (var f in b.InnerFiles)
      {
        var t = f.Transplant;
        if (t == null || t.Blocks.Length == 0) continue;
        if (t.Blocks.Length != (int)f.ino.Blocks)
          throw new InvalidOperationException(f.name + ": block count mismatch for transplant");
        for (int j = 0; j < t.Blocks.Length; j++)
        {
          long ob = f.ino.StartBlock + j;
          srcFile[ob] = t; srcBlock[ob] = t.Blocks[j];
          sizes[ob] = t.Reader.SectorStoredLength(t.Blocks[j]);
          // blocks the source stores raw (executables, incompressible data) stay raw; compressed ones are re-deflated
          if (t.Recompress && !t.Reader.IsZeroSector(t.Blocks[j]) && sizes[ob] < BS) recompress[ob] = true;
        }
      }
      // Pass A: learn the exact recompressed sizes (data is discarded; Write() regenerates it identically)
      var todo = new List<long>();
      for (long i = 0; i < blocksTotal; i++) if (recompress[i]) todo.Add(i);
      if (Environment.GetEnvironmentVariable("PKGMERGE_DEBUG") != null) Console.Error.WriteLine("[pfsc] blocks to recompress: " + todo.Count + " of " + blocksTotal);
      if (todo.Count > 0)
      {
        zcache = new byte[blocksTotal][];
        Parallel.ForEach(todo, new ParallelOptions { MaxDegreeOfParallelism = PfsBuilder.Threads },
          () => new byte[BS],
          (i, st, buf) =>
          {
            srcFile[i].Reader.ReadBlockLogical(srcBlock[i], buf);
            var z = ZlibEngine.Compress(buf, 0, BS);
            sizes[i] = z.Length < BS ? z.Length : BS;
            CacheZ(i, z);
            return buf;
          },
          buf => { });
      }
      long total = headerSize;
      for (long i = 0; i < blocksTotal; i++) total += sizes[i];
      TotalSize = total;
      ProgressState.PfscTotal = total;
    }

    /// <summary>
    /// Memory-mapped output: every block's destination offset is known up front (prefix sum of sizes), so all cores
    /// decrypt/copy/deflate their blocks straight into the output mapping. No temporary blocks, no sequential copy.
    /// Source sectors are XTS-decrypted directly into the destination.
    /// </summary>
    unsafe bool WriteDirect(Stream s, long start)
    {
      System.IO.MemoryMappedFiles.MemoryMappedViewStream view;
      long posOff, avail;
      if (!MappedStreamAccess.TryGetView(s, out view, out posOff, out avail)) return false;
      long dataLen = TotalSize - headerSize;
      if (avail < dataLen) return false;
      var offs = new long[blocksTotal + 1];
      for (long i = 0; i < blocksTotal; i++) offs[i + 1] = offs[i] + sizes[i];
      var h = view.SafeMemoryMappedViewHandle;
      byte* basePtr = null;
      h.AcquirePointer(ref basePtr);
      try
      {
        nint root = (nint)(basePtr + posOff);
        const int RANGE = 16;
        long ranges = (blocksTotal + RANGE - 1) / RANGE;
        Parallel.For(0L, ranges, new ParallelOptions { MaxDegreeOfParallelism = PfsBuilder.Threads },
          () => new byte[BS],
          (rg, st, scratch) =>
          {
            long end = Math.Min(blocksTotal, (rg + 1) * RANGE), bytes = 0;
            for (long i = rg * RANGE; i < end; i++)
            {
              var dst = new Span<byte>((byte*)root + offs[i], sizes[i]);
              bytes += sizes[i];
              if (srcFile[i] != null)
              {
                var r = srcFile[i].Reader; int idx = srcBlock[i];
                if (r.IsZeroSector(idx)) dst.Clear();
                else if (recompress[i])
                {
                  byte[] z = zcache != null ? zcache[i] : null;
                  if (z == null) { r.ReadBlockLogical(idx, scratch); z = ZlibEngine.Compress(scratch, 0, BS); }
                  if (z.Length < BS) z.CopyTo(dst);
                  else { r.ReadBlockLogical(idx, scratch); scratch.AsSpan(0, BS).CopyTo(dst); z = null; }
                  if (dst.Length != sizes[i]) throw new InvalidOperationException("recompressed block size changed between passes (non-deterministic deflate?)");
                  if (z != null && z.Length != sizes[i]) throw new InvalidOperationException("recompressed block size changed between passes (non-deterministic deflate?)");
                }
                else r.ReadSectorRaw(idx, dst);
              }
              else
              {
                byte[] blk;
                if (meta.Blocks.TryGetValue(i, out blk)) blk.AsSpan(0, BS).CopyTo(dst); else dst.Clear();
              }
            }
            System.Threading.Interlocked.Add(ref ProgressState.PfscWritten, bytes);
            return scratch;
          },
          _ => { });
      }
      finally { h.ReleasePointer(); }
      s.Position = start + TotalSize;
      return true;
    }

    public void Write(Stream s)
    {
      long start = s.Position;
      s.WriteInt32BE(0x50465343);   // 'PFSC'
      s.WriteLE(0);
      s.WriteLE(2);                 // same value orbis-pub-cmd writes for compressed images
      s.WriteLE(BS);
      s.WriteLE((long)BS);
      s.WriteLE(0x400L);
      s.WriteLE(headerSize);
      s.WriteLE(blocksTotal * BS);
      s.Position = start + 0x400L;
      long off = headerSize;
      for (long i = 0; i < blocksTotal; i++) { s.WriteLE(off); off += sizes[i]; }
      s.WriteLE(off);
      s.Position = start + headerSize;

      if (WriteDirect(s, start)) return;

      // Fallback (non-memory-mapped output): source sectors are read on all cores, one batch ahead of the sequential write.
      const int BATCH = 256;
      var zeros = new byte[BS];
      var opts = new ParallelOptions { MaxDegreeOfParallelism = PfsBuilder.Threads };
      Func<long, byte[][]> readBatch = bstart =>
      {
        long count = Math.Min(BATCH, blocksTotal - bstart);
        var res = new byte[count][];
        Parallel.For(0, (int)count, opts, j =>
        {
          long i = bstart + j;
          if (srcFile[i] != null)
          {
            var r = srcFile[i].Reader; int idx = srcBlock[i];
            if (r.IsZeroSector(idx)) res[j] = zeros;
            else if (recompress[i])
            {
              var raw = new byte[BS]; r.ReadBlockLogical(idx, raw);
              var z = zcache != null && zcache[i] != null ? zcache[i] : ZlibEngine.Compress(raw, 0, BS);
              res[j] = z.Length < BS ? z : raw;
              if (res[j].Length != sizes[i]) throw new InvalidOperationException("recompressed block size changed between passes (non-deterministic deflate?)");
            }
            else { var b = new byte[sizes[i]]; r.ReadSectorRaw(idx, b); res[j] = b; }
          }
          else
          {
            byte[] blk;
            res[j] = meta.Blocks.TryGetValue(i, out blk) ? blk : zeros;
          }
        });
        return res;
      };
      Task<byte[][]> next = blocksTotal > 0 ? Task.Run(() => readBatch(0)) : null;
      for (long bstart = 0; bstart < blocksTotal; bstart += BATCH)
      {
        var cur = next.Result;
        long following = bstart + BATCH;
        if (following < blocksTotal) next = Task.Run(() => readBatch(following));
        for (int j = 0; j < cur.Length; j++)
        {
          long i = bstart + j;
          s.Write(cur[j], 0, cur[j].Length);
        }
        System.Threading.Interlocked.Add(ref ProgressState.PfscWritten, cur.Sum(x => (long)x.Length));
      }
    }
  }
}

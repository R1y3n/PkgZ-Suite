using System;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace LibOrbisPkg.Util
{
  /// <summary>
  /// zlib compression with a controllable window size (.NET's ZLibStream cannot do windowBits = 12, which is what
  /// Sony's PFSC blocks use). Calls the deflate that ships inside the .NET runtime
  /// (System.IO.Compression.Native), so it needs no extra DLLs on Windows or Linux.
  /// Deterministic for a given runtime build. Thread-safe (every call has its own stream state).
  /// </summary>
  public static class ZlibEngine
  {
    [StructLayout(LayoutKind.Sequential)]
    private struct PalZStream
    {
      public IntPtr NextIn, NextOut, Msg, InternalState;
      public uint AvailIn, AvailOut;
    }
    private const string Lib = "System.IO.Compression.Native";
    [DllImport(Lib, EntryPoint = "CompressionNative_DeflateInit2_")]
    private static extern int DeflateInit2(ref PalZStream s, int level, int method, int windowBits, int memLevel, int strategy);
    [DllImport(Lib, EntryPoint = "CompressionNative_Deflate")]
    private static extern int Deflate(ref PalZStream s, int flush);
    [DllImport(Lib, EntryPoint = "CompressionNative_DeflateEnd")]
    private static extern int DeflateEnd(ref PalZStream s);
    [DllImport(Lib, EntryPoint = "CompressionNative_InflateInit2_")]
    private static extern int InflateInit2(ref PalZStream s, int windowBits);
    [DllImport(Lib, EntryPoint = "CompressionNative_Inflate")]
    private static extern int Inflate(ref PalZStream s, int flush);
    [DllImport(Lib, EntryPoint = "CompressionNative_InflateEnd")]
    private static extern int InflateEnd(ref PalZStream s);

    /// <summary>Compresses src into a complete zlib stream (header, deflate data, adler32).</summary>
    public static byte[] Compress(byte[] src, int offset, int count, int level = 6, int windowBits = 12, int memLevel = 8)
    {
      var outBuf = new byte[count + (count >> 8) + 64];   // deflate bound for small inputs
      var inH = GCHandle.Alloc(src, GCHandleType.Pinned);
      var outH = GCHandle.Alloc(outBuf, GCHandleType.Pinned);
      var s = new PalZStream();
      try
      {
        int rc = DeflateInit2(ref s, level, 8 /*Z_DEFLATED*/, windowBits, memLevel, 0 /*default strategy*/);
        if (rc != 0) throw new InvalidOperationException("deflateInit2 failed: " + rc);
        try
        {
          s.NextIn = inH.AddrOfPinnedObject() + offset; s.AvailIn = (uint)count;
          s.NextOut = outH.AddrOfPinnedObject(); s.AvailOut = (uint)outBuf.Length;
          rc = Deflate(ref s, 4 /*Z_FINISH*/);
          if (rc != 1 /*Z_STREAM_END*/) throw new InvalidOperationException("deflate did not finish: " + rc);
          var res = new byte[outBuf.Length - (int)s.AvailOut];
          Buffer.BlockCopy(outBuf, 0, res, 0, res.Length);
          return res;
        }
        finally { DeflateEnd(ref s); }
      }
      finally { inH.Free(); outH.Free(); }
    }

    private static volatile bool nativeInflateBroken;

    /// <summary>Inflates a zlib stream (as found in PFSC sectors) into dst; returns bytes written.</summary>
    public static int Decompress(byte[] src, int offset, int count, byte[] dst)
      => Decompress(new ReadOnlySpan<byte>(src, offset, count), new Span<byte>(dst));

    /// <summary>
    /// Inflates a zlib stream into dst; returns bytes written. Calls the runtime's inflate directly on the caller's
    /// buffers (no MemoryStream / DeflateStream objects and their internal buffers per call). Semantics match the old
    /// implementation: the 2-byte zlib header is skipped, the data is read as raw deflate, no checksum is verified.
    /// </summary>
    public static unsafe int Decompress(ReadOnlySpan<byte> src, Span<byte> dst)
    {
      if (src.Length < 2) return 0;
      if (!nativeInflateBroken)
      {
        try
        {
          var s = new PalZStream();
          fixed (byte* pin = src)
          fixed (byte* pout = dst)
          {
            if (InflateInit2(ref s, -15) == 0)
            {
              try
              {
                s.NextIn = (IntPtr)(pin + 2); s.AvailIn = (uint)(src.Length - 2);
                s.NextOut = (IntPtr)pout; s.AvailOut = (uint)dst.Length;
                int rc = Inflate(ref s, 0 /*Z_NO_FLUSH*/);
                // 1 = stream end, 0 = ok (output full / more to do), -5 = no progress possible (output full or input truncated)
                if (rc == 1 || rc == 0 || rc == -5) return dst.Length - (int)s.AvailOut;
              }
              finally { InflateEnd(ref s); }
            }
          }
        }
        catch (EntryPointNotFoundException) { nativeInflateBroken = true; }
        catch (DllNotFoundException) { nativeInflateBroken = true; }
      }
      return DecompressFallback(src, dst);
    }

    private static int DecompressFallback(ReadOnlySpan<byte> src, Span<byte> dst)
    {
      using (var ms = new MemoryStream(src.Slice(2).ToArray(), false))   // skip the 2-byte zlib header
      using (var ds = new DeflateStream(ms, CompressionMode.Decompress))
      {
        int got = 0;
        while (got < dst.Length) { int n = ds.Read(dst.Slice(got)); if (n <= 0) break; got += n; }
        return got;
      }
    }
  }
}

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

    /// <summary>Inflates a zlib stream (as found in PFSC sectors) into dst; returns bytes written.</summary>
    public static int Decompress(byte[] src, int offset, int count, byte[] dst)
    {
      using (var ms = new MemoryStream(src, offset + 2, count - 2, false))   // skip the 2-byte zlib header
      using (var ds = new DeflateStream(ms, CompressionMode.Decompress))
      {
        int got = 0;
        while (got < dst.Length) { int n = ds.Read(dst, got, dst.Length - got); if (n <= 0) break; got += n; }
        return got;
      }
    }
  }
}

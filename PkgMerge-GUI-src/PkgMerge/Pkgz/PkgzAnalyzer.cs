// Smart, data-driven compression chooser. Decisions are based purely on sampled bytes,
// never on file names or extensions. See STEP2_RESEARCH.md for the measurements behind
// these thresholds.
using System;
using System.IO;
using LzmaNet;
using ZstdSharp;

namespace FpkgZ.Pkgz;

public interface IBlobSource
{
    long Size { get; }
    int Read(long position, byte[] buffer, int offset, int count);
}

public sealed class BytesBlobSource : IBlobSource
{
    readonly byte[] data;
    public BytesBlobSource(byte[] bytes) { data = bytes; }
    public long Size => data.Length;
    public int Read(long position, byte[] buffer, int offset, int count)
    {
        int n = (int)Math.Min(count, data.Length - position);
        if (n > 0) Buffer.BlockCopy(data, (int)position, buffer, offset, n);
        return n;
    }
}

/// <summary>Read-only stream over an IBlobSource, used to feed streaming compressors.</summary>
public sealed class BlobReadStream : Stream
{
    readonly IBlobSource src;
    long pos;
    public BlobReadStream(IBlobSource source) { src = source; }
    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => src.Size;
    public override long Position { get => pos; set => pos = Math.Clamp(value, 0, src.Size); }
    public override void Flush() { }
    public override int Read(byte[] buffer, int offset, int count)
    {
        if (count <= 0 || pos >= src.Size) return 0;
        int n = (int)Math.Min(count, src.Size - pos);
        src.Read(pos, buffer, offset, n);
        pos += n;
        return n;
    }
    public override int Read(Span<byte> buffer)
    {
        if (buffer.Length == 0 || pos >= src.Size) return 0;
        int n = (int)Math.Min(buffer.Length, src.Size - pos);
        var tmp = System.Buffers.ArrayPool<byte>.Shared.Rent(n);
        try { src.Read(pos, tmp, 0, n); tmp.AsSpan(0, n).CopyTo(buffer); }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(tmp); }
        pos += n;
        return n;
    }
    public override long Seek(long offset, SeekOrigin origin)
    {
        pos = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => pos + offset, _ => src.Size + offset };
        pos = Math.Clamp(pos, 0, src.Size);
        return pos;
    }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

public enum PkgzCodec { Store, Xz, Zstd }

public sealed class PkgzDecision
{
    public PkgzCodec Codec;
    public string Reason = "";
    public double Entropy;
    public double ZeroFraction;
    public double SampleRatio;
    public double XzRatio;
    public double ZstdRatio;
}

public static class PkgzAnalyzer
{
    // All tunables live here; change these, not call sites, when a new corpus shows a better split.
    public const long MinSizeToAnalyze = 4096;
    public const int SampleWindow = 128 * 1024;
    public const int SampleWindows = 4;
    public const double EntropyReject = 7.55;
    public const double ZeroFractionReject = 0.02;
    public const double RatioReject = 0.93;
    public const double XzAdvantage = 0.92;
    public const long MaxXzSize = 128L << 20;
    public const double MinGain = 0.98;
    public const int ZstdLevel = 12;
    public const int XzPreset = 6;

    public static PkgzDecision Analyze(IBlobSource src)
    {
        var d = new PkgzDecision { Codec = PkgzCodec.Store };
        if (src.Size < MinSizeToAnalyze) { d.Reason = "small"; return d; }

        int wanted = (int)Math.Min(src.Size, (long)SampleWindow * SampleWindows);
        var sample = new byte[wanted];
        int filled = 0;
        int win = (int)Math.Min(SampleWindow, wanted);
        if (src.Size <= wanted)
        {
            src.Read(0, sample, 0, wanted);
            filled = wanted;
        }
        else
        {
            long[] starts = { 0, src.Size / 3, src.Size * 2 / 3, src.Size - win };
            foreach (long start in starts)
            {
                if (filled + win > wanted) break;
                src.Read(start, sample, filled, win);
                filled += win;
            }
        }
        if (filled > wanted) Array.Resize(ref sample, wanted);
        else if (filled < wanted) Array.Resize(ref sample, filled);
        if (sample.Length == 0) { d.Reason = "empty"; return d; }

        var hist = new long[256];
        long zeros = 0;
        foreach (byte b in sample) { hist[b]++; if (b == 0) zeros++; }
        long entropyScaled = 0;
        foreach (long c in hist)
        {
            if (c == 0) continue;
            double p = (double)c / sample.Length;
            entropyScaled += (long)(p * Math.Log2(p) * 1_000_000);
        }
        d.Entropy = -entropyScaled / 1_000_000.0;
        d.ZeroFraction = (double)zeros / sample.Length;

        if (d.Entropy > EntropyReject && d.ZeroFraction < ZeroFractionReject)
        {
            d.Reason = "high entropy / already compressed";
            return d;
        }

        byte[] zprobe, xprobe;
        using (var c = new Compressor(3)) zprobe = c.Wrap(sample).ToArray();
        xprobe = XzCompressor.Compress(sample, new XzCompressOptions { Preset = 1, Threads = 1 });
        d.ZstdRatio = (double)zprobe.Length / sample.Length;
        d.XzRatio = (double)xprobe.Length / sample.Length;
        d.SampleRatio = Math.Min(d.ZstdRatio, d.XzRatio);

        if (d.SampleRatio > RatioReject)
        {
            d.Reason = "sample not worth compressing";
            return d;
        }

        if (d.XzRatio <= d.ZstdRatio * XzAdvantage && src.Size <= MaxXzSize)
        {
            d.Codec = PkgzCodec.Xz;
            d.Reason = "xz wins on sample";
        }
        else
        {
            d.Codec = PkgzCodec.Zstd;
            d.Reason = "zstd wins on sample";
        }
        return d;
    }

    public static byte[] Compress(IBlobSource src, PkgzCodec codec)
    {
        if (codec == PkgzCodec.Store) return ReadAll(src);
        using var output = new MemoryStream();
        using (Stream z = codec == PkgzCodec.Xz
            ? new XzCompressStream(output, new XzCompressOptions { Preset = XzPreset, Threads = 0 })
            : new CompressionStream(output, ZstdLevel))
        {
            using var input = new BlobReadStream(src);
            input.CopyTo(z, 1 << 20);
        }
        return output.ToArray();
    }

    public static byte[] Decompress(byte[] packed, PkgzCodec codec, int rawSize)
    {
        if (codec == PkgzCodec.Store) return packed;
        if (codec == PkgzCodec.Xz) return XzCompressor.Decompress(packed);
        using var d = new Decompressor();
        // Do NOT pass rawSize as maxDecompressedSize: ZstdSharp compares it against the frame's
        // declared (block-rounded) content size, which is larger than the real size for any
        // non-block-aligned blob. The caller checks the actual length against rawSize instead.
        return d.Unwrap(packed).ToArray();
    }

    public static byte[] ReadAll(IBlobSource src)
    {
        var bytes = new byte[src.Size];
        int off = 0;
        while (off < bytes.Length)
        {
            int n = src.Read(off, bytes, off, Math.Min(1 << 20, bytes.Length - off));
            if (n <= 0) throw new EndOfStreamException("blob source ended early");
            off += n;
        }
        return bytes;
    }

    public static PkgzCodec ParseCodec(string name) => name switch
    {
        PkgzFormat.CodecXz => PkgzCodec.Xz,
        PkgzFormat.CodecZstd => PkgzCodec.Zstd,
        _ => PkgzCodec.Store,
    };

    public static string CodecName(PkgzCodec codec) => codec switch
    {
        PkgzCodec.Xz => PkgzFormat.CodecXz,
        PkgzCodec.Zstd => PkgzFormat.CodecZstd,
        _ => PkgzFormat.CodecStore,
    };
}

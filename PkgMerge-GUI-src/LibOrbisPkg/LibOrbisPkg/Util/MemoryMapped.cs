using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;

namespace LibOrbisPkg.Util
{
  static class MemoryReaderExtensions
  {
    public static void Read<T>(this IMemoryReader reader, long pos, out T value) where T : struct
    {
      int sizeOfT = Marshal.SizeOf(typeof(T));
      var buf = new byte[sizeOfT];
      reader.Read(pos, buf, 0, sizeOfT);
      value = ByteArrayToStructure<T>(buf, 0);
    }

    public static void ReadArray<T>(this IMemoryReader reader, long pos, T[] value, int offset, int count) where T : struct
    {
      // Fast path for bytes
      if (value is byte[] b)
      {
        reader.Read(pos, b, offset, count);
        return;
      }
      // Fast path for 64-bit offset tables (PFSC sector map): read straight into the array
      if (value is long[] lv)
      {
        reader.ReadSpan(pos, System.Runtime.InteropServices.MemoryMarshal.AsBytes(new Span<long>(lv, offset, count)));
        return;
      }
      // Slow path
      int sizeOfT = Marshal.SizeOf(typeof(T));
      var buf = new byte[sizeOfT * count];
      reader.Read(pos, buf, 0, sizeOfT * count);
      for (var i = 0; i < count; i++)
      {
        value[i] = ByteArrayToStructure<T>(buf, i * sizeOfT);
      }
    }

    // https://stackoverflow.com/a/2887
    private static unsafe T ByteArrayToStructure<T>(byte[] bytes, int offset) where T : struct
    {
      fixed (byte* ptr = &bytes[offset])
      {
        return (T)Marshal.PtrToStructure((IntPtr)ptr, typeof(T));
      }
    }
  }
  public interface IMemoryAccessor : IMemoryReader
  {
    void Read<T>(long pos, out T value) where T : struct;
    void ReadArray<T>(long pos, T[] value, int offset, int count) where T : struct;
  }
  public interface IMemoryReader : IDisposable
  {
    void Read(long pos, byte[] buf, int offset, int count);
  }
  /// <summary>
  /// Optional fast path: readers that can fill a caller-provided Span directly (no intermediate array, no extra copy).
  /// </summary>
  public interface ISpanReader
  {
    void Read(long pos, Span<byte> dst);
  }
  public static class SpanReaderExtensions
  {
    /// <summary>Reads dst.Length bytes at pos. Uses the reader's Span path when it has one, else a pooled temporary.</summary>
    public static void ReadSpan(this IMemoryReader reader, long pos, Span<byte> dst)
    {
      if (reader is ISpanReader sr) { sr.Read(pos, dst); return; }
      var tmp = System.Buffers.ArrayPool<byte>.Shared.Rent(dst.Length);
      try { reader.Read(pos, tmp, 0, dst.Length); new ReadOnlySpan<byte>(tmp, 0, dst.Length).CopyTo(dst); }
      finally { System.Buffers.ArrayPool<byte>.Shared.Return(tmp); }
    }
  }
  class MemoryAccessor : IMemoryAccessor, ISpanReader
  {
    private IMemoryReader reader;
    private long offset;
    public MemoryAccessor(IMemoryReader mr, long offset = 0)
    {
      // Efficient nesting of MemoryAccessors: eliminating long call chains to the base IMemoryReader
      if(mr is MemoryAccessor ma)
      {
        this.offset = offset + ma.offset;
        this.reader = ma.reader;
      }
      else
      {
        this.offset = offset;
        this.reader = mr;
      }
    }
    public void Dispose() { }
    public void Read<T>(long pos, out T value) where T : struct
    {
      reader.Read(pos + offset, out value);
    }
    public void Read(long pos, byte[] buf, int offset, int count)
    {
      reader.Read(pos + this.offset, buf, offset, count);
    }
    public void Read(long pos, Span<byte> dst)
    {
      reader.ReadSpan(pos + this.offset, dst);
    }
    public void ReadArray<T>(long pos, T[] value, int offset, int count) where T : struct
    {
      reader.ReadArray(pos + this.offset, value, offset, count);
    }
  }
  class ChunkedMemoryReader : IMemoryReader, ISpanReader
  {
    private int chunkSize;
    private int[] chunks;
    private IMemoryReader reader;
    public ChunkedMemoryReader(IMemoryReader mr, int chunkSize, int[] chunks)
    {
      this.chunks = chunks;
      this.chunkSize = chunkSize;
      this.reader = mr;
    }

    public void Dispose()
    {
    }

    public void Read(long pos, byte[] buf, int offset, int count)
    {
      Read(pos, new Span<byte>(buf, offset, count));
    }

    public void Read(long pos, Span<byte> dst)
    {
      var chunkIdx = pos / chunkSize;
      while (dst.Length > 0)
      {
        int offsetIntoChunk = (int)(pos % chunkSize);
        int toReadFromChunk = Math.Min(chunkSize - offsetIntoChunk, dst.Length);
        reader.ReadSpan((long)chunks[chunkIdx++] * chunkSize + offsetIntoChunk, dst.Slice(0, toReadFromChunk));
        pos += toReadFromChunk;
        dst = dst.Slice(toReadFromChunk);
      }
    }
  }
  /// <summary>
  /// Non-thread safe buffered reader
  /// </summary>
  class BufferedMemoryReader : IMemoryReader
  {
    private long bufferStart;
    private byte[] buffer;
    private IMemoryReader reader;
    public BufferedMemoryReader(IMemoryReader mr, int bufferSize)
    {
      buffer = new byte[bufferSize];
      reader = mr;
      bufferStart = -buffer.Length - 1;
    }

    public void Dispose()
    {
    }

    public void Read(long pos, byte[] buf, int offset, int count)
    {
      while (count > 0 && pos > 0)
      {
        if (bufferStart > pos || pos >= bufferStart + buffer.Length)
        {
          bufferStart = pos;
          reader.Read(pos, buffer, 0, buffer.Length);
        }
        int offsetIntoBuffer = (int)(pos - bufferStart);
        int toReadFromChunk = Math.Min(buffer.Length - offsetIntoBuffer, count);
        Buffer.BlockCopy(buffer, offsetIntoBuffer, buf, offset, toReadFromChunk);
        pos += toReadFromChunk;
        offset += toReadFromChunk;
        count -= toReadFromChunk;
      }
    }
  }
  public class MemoryMappedViewAccessor_ : IMemoryAccessor, ISpanReader
  {
    private MemoryMappedViewAccessor _va;
    private bool shouldDispose;
    public MemoryMappedViewAccessor_(MemoryMappedViewAccessor v, bool shouldDispose = false)
    {
      _va = v;
      this.shouldDispose = shouldDispose;
    }

    public void Dispose()
    {
      if(shouldDispose)
        _va.Dispose();
    }

    public void Read<T>(long pos, out T value) where T : struct
    {
      _va.Read(pos, out value);
    }

    public void ReadArray<T>(long pos, T[] value, int offset, int count) where T : struct
    {
      _va.ReadArray(pos, value, offset, count);
    }

    public void Read(long pos, byte[] buf, int offset, int count)
    {
      Read(pos, new Span<byte>(buf, offset, count));
    }

    /// <summary>One pointer acquire + one memcpy per call (the generic ReadArray does extra bookkeeping per call).</summary>
    public unsafe void Read(long pos, Span<byte> dst)
    {
      if (pos < 0 || pos + dst.Length > _va.Capacity) throw new ArgumentOutOfRangeException(nameof(pos));
      byte* p = null;
      var h = _va.SafeMemoryMappedViewHandle;
      try
      {
        h.AcquirePointer(ref p);
        new ReadOnlySpan<byte>(p + _va.PointerOffset + pos, dst.Length).CopyTo(dst);
      }
      finally { if (p != null) h.ReleasePointer(); }
    }
  }

  public class StreamReader : IMemoryReader
  {
    bool owns;
    long startOffset;
    System.IO.Stream stream;

    public StreamReader(System.IO.Stream s, long offset = 0, bool takeOwnership = false)
    {
      stream = s;
      owns = takeOwnership;
      startOffset = offset;
    }
    public void Dispose()
    {
      if(owns)
      {
        stream.Dispose();
      }
    }

    public void Read(long pos, byte[] buf, int offset, int count)
    {
      stream.Position = pos + startOffset;
      stream.Read(buf, offset, count);
    }
  }
  public class StreamWrapper : Stream
  {
    private IMemoryReader reader;
    public StreamWrapper(IMemoryReader r, long size)
    {
      reader = r;
      Length = size;
    }
    private long position = 0;
    public override bool CanRead => true;

    public override bool CanSeek => true;

    public override bool CanWrite => false;

    public override long Length { get; }

    public override long Position { get => position; set => position = value; }

    public override void Flush()
    {
      throw new NotImplementedException();
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
      reader.Read(position, buffer, offset, count);
      position += count;
      return count;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
      switch (origin)
      {
        case SeekOrigin.Begin:
          position = offset;
          break;
        case SeekOrigin.Current:
          position += offset;
          break;
        case SeekOrigin.End:
          position = Length + offset;
          break;
      }
      return position;
    }

    public override void SetLength(long value)
    {
      throw new NotImplementedException();
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
      throw new NotImplementedException();
    }
  }
}

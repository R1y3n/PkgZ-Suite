using System.IO;

namespace LibOrbisPkg.Util
{
  /// <summary>
  /// A stream that acts as a window to another stream at the given offset.
  /// Seek operations will be relative to the offset. Size operations will
  /// pretend any part of the stream previous doesn't exist.
  /// </summary>
  public class OffsetStream : Stream
  {
    /// <summary>
    /// Creates an offset stream. Does not own the parent stream.
    /// </summary>
    /// <param name="src"></param>
    /// <param name="offset"></param>
    public OffsetStream(Stream s, long offset)
    {
      src = s;
      if(src.Length < offset)
      {
        src.SetLength(offset);
      }
      this.offset = offset;
    }
    private Stream src;
    private long offset;
    internal Stream Inner => src;

    public override bool CanRead => src.CanRead;

    public override bool CanSeek => src.CanSeek;

    public override bool CanWrite => src.CanWrite;

    public override long Length => src.Length - offset;

    public override long Position { get => src.Position - offset; set => src.Position = value + offset; }

    public override void Flush() => src.Flush();

    public override int Read(byte[] buffer, int offset, int count)
    {
      return src.Read(buffer, offset, count);
    }

    public override long Seek(long where, SeekOrigin origin)
    {
      switch (origin)
      {
        case SeekOrigin.Begin:
          src.Seek(where + offset, origin);
          break;
        case SeekOrigin.Current:
          src.Seek(where, origin);
          break;
        case SeekOrigin.End:
          src.Seek(where, origin);
          break;
        default:
          break;
      }
      return Position;
    }

    public override void SetLength(long value)
    {
      src.SetLength(value + offset);
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
      src.Write(buffer, offset, count);
    }
  }

  /// <summary>Lets bulk writers reach the raw memory behind a memory-mapped view stream (possibly wrapped in OffsetStreams).</summary>
  static class MappedStreamAccess
  {
    /// <summary>
    /// If s is (a wrapper around) a MemoryMappedViewStream, returns the view handle and the offset, inside the handle's
    /// mapping, of s's current position, plus the number of bytes available from there.
    /// </summary>
    public static bool TryGetView(Stream s, out System.IO.MemoryMappedFiles.MemoryMappedViewStream view, out long offsetOfPosition, out long available)
    {
      while (s is OffsetStream os) s = os.Inner;
      view = s as System.IO.MemoryMappedFiles.MemoryMappedViewStream;
      if (view == null) { offsetOfPosition = 0; available = 0; return false; }
      offsetOfPosition = view.PointerOffset + view.Position;
      available = view.Length - view.Position;
      return true;
    }
  }
}

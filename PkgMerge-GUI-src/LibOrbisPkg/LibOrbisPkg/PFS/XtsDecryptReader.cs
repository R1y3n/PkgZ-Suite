using System;
using System.Security.Cryptography;
using LibOrbisPkg.Util;

namespace LibOrbisPkg.PFS
{
  /// <summary>
  /// Provides XTS decryption on an IMemoryReader
  /// </summary>
  public class XtsDecryptReader : IMemoryReader, ISpanReader
  {
    private byte[] dataKey;
    private byte[] tweakKey;
    /// <summary>
    /// Size of each XEX sector
    /// </summary>
    private uint sectorSize;
    /// <summary>
    /// Sector at and after which the encryption is active
    /// </summary>
    private uint cryptStartSector;
    private IMemoryReader reader;
    private readonly System.Threading.ThreadLocal<XtsBlockTransform> xts;
    private static byte[] zeroes = new byte[16];

    /// <summary>
    /// Creates an AES-XTS-128 stream.
    /// Reads will decrypt data.
    /// </summary>
    public XtsDecryptReader(
      IMemoryReader r,
      byte[] dataKey,
      byte[] tweakKey, uint startSector = 16, uint sectorSize = 0x1000)
    {
      cryptStartSector = startSector;
      this.sectorSize = sectorSize;
      this.dataKey = dataKey;
      this.tweakKey = tweakKey;
      reader = r;
      xts = new System.Threading.ThreadLocal<XtsBlockTransform>(() => new XtsBlockTransform(dataKey, tweakKey));
    }

    public static unsafe void DecryptSector(
      Ctx context,
      byte[] sector,
      ulong sectorNum)
    {
      byte[] tweak = context.tweak,
        encryptedTweak = context.encryptedTweak,
        xor = context.xor;

      // Reset tweak to sector number
      Buffer.BlockCopy(BitConverter.GetBytes(sectorNum), 0, tweak, 0, 8);
      Buffer.BlockCopy(zeroes, 0, tweak, 8, 8);
      using (var tweakEncryptor = context.tweakCipher.CreateEncryptor())
      using (var decryptor = context.cipher.CreateDecryptor())
      {
        tweakEncryptor.TransformBlock(tweak, 0, 16, encryptedTweak, 0);
        for (int plaintextOffset = 0; plaintextOffset < sector.Length; plaintextOffset += 16)
        {
          fixed(byte* xor_ = xor)
          fixed(byte* encryptedTweak_ = encryptedTweak)
          fixed(byte* sector_ = &sector[plaintextOffset])
          {
            *((ulong*)xor_) = *((ulong*)sector_) ^ *((ulong*)encryptedTweak_);
            *((ulong*)xor_+1) = *((ulong*)sector_+1) ^ *((ulong*)encryptedTweak_+1);
          }
          decryptor.TransformBlock(xor, 0, 16, xor, 0);
          fixed (byte* xor_ = xor)
          fixed (byte* encryptedTweak_ = encryptedTweak)
          fixed (byte* sector_ = &sector[plaintextOffset])
          {
            *((ulong*)sector_) = *((ulong*)xor_) ^ *((ulong*)encryptedTweak_);
            *((ulong*)sector_ + 1) = *((ulong*)xor_ + 1) ^ *((ulong*)encryptedTweak_ + 1);
          }
          // GF-Multiply Tweak
          int feedback = 0;
          for (int k = 0; k < 16; k++)
          {
            byte tmp = encryptedTweak[k];
            encryptedTweak[k] = (byte)(2 * encryptedTweak[k] | feedback);
            feedback = (tmp & 0x80) >> 7;
          }
          if (feedback != 0)
            encryptedTweak[0] ^= 0x87;
        }
      }
    }

    public class Ctx
    {
      public SymmetricAlgorithm cipher;
      public SymmetricAlgorithm tweakCipher;
      public byte[] tweak;
      public byte[] xor;
      public byte[] encryptedTweak;
    }

    private Ctx MakeCtx() => new Ctx
    {
      cipher = new AesManaged
      {
        Mode = CipherMode.ECB,
        KeySize = 128,
        Key = dataKey,
        Padding = PaddingMode.None,
        BlockSize = 128,
      },
      tweakCipher = new AesManaged
      {
        Mode = CipherMode.ECB,
        KeySize = 128,
        Key = tweakKey,
        Padding = PaddingMode.None,
        BlockSize = 128,
      },
      xor = new byte[16],
      encryptedTweak = new byte[16],
      tweak = new byte[16]
    };

    public void Read(long position, byte[] buffer, int offset, int count)
    {
      Read(position, new Span<byte>(buffer, offset, count));
    }

    /// <summary>
    /// Reads and decrypts dst.Length bytes at position. Sector-aligned reads (the common case: 64 KiB blocks) are read
    /// straight into dst and decrypted in place, all sectors of the request in one batch - no per-sector allocation,
    /// no staging copy. Unaligned reads go through a pooled scratch buffer.
    /// </summary>
    public void Read(long position, Span<byte> dst)
    {
      if (dst.Length == 0) return;
      var x = xts.Value;   // per-thread transform: Read() is safe to call from several threads
      long ss = sectorSize;
      if (position % ss == 0 && dst.Length % ss == 0)
      {
        reader.ReadSpan(position, dst);
        DecryptRun(x, dst, position / ss);
        return;
      }
      long first = position / ss, last = (position + dst.Length - 1) / ss;
      int span = (int)((last - first + 1) * ss);
      var tmp = System.Buffers.ArrayPool<byte>.Shared.Rent(span);
      try
      {
        var t = new Span<byte>(tmp, 0, span);
        reader.ReadSpan(first * ss, t);
        DecryptRun(x, t, first);
        t.Slice((int)(position - first * ss), dst.Length).CopyTo(dst);
      }
      finally { System.Buffers.ArrayPool<byte>.Shared.Return(tmp); }
    }

    /// <summary>Decrypts a run of whole sectors starting at sector number firstSector (sectors below the crypt start stay plaintext).</summary>
    private void DecryptRun(XtsBlockTransform x, Span<byte> run, long firstSector)
    {
      long skip = Math.Max(0, (long)cryptStartSector - firstSector);   // leading plaintext sectors
      long total = run.Length / sectorSize;
      if (skip >= total) return;
      x.CryptSectors(run.Slice((int)(skip * sectorSize)), (ulong)(firstSector + skip), (int)sectorSize, false);
    }

    public void Dispose()
    {
      // We don't own the IMemoryReader, so do nothing.
    }
  }
}

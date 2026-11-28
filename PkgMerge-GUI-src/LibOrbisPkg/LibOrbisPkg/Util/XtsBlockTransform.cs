using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace LibOrbisPkg.Util
{
  /// <summary>
  /// AES-128-XTS for one sector at a time. Bulk implementation: the tweaks for a whole sector are generated first,
  /// then ONE ECB call transforms the sector (the previous version made one cipher call per 16-byte block).
  /// An instance is NOT thread-safe; use one per thread.
  /// </summary>
  public class XtsBlockTransform
  {
    private readonly Aes cipher;       // data key (ECB)
    private readonly Aes tweakCipher;  // tweak key (ECB)
    private readonly byte[] tweakBlock = new byte[16];
    private readonly byte[] encTweak = new byte[16];
    private byte[] tweaks = new byte[0];
    private byte[] tmpIn = new byte[0];
    private byte[] tmpOut = new byte[0];

    public XtsBlockTransform(byte[] dataKey, byte[] tweakKey)
    {
      cipher = Aes.Create();
      cipher.Key = dataKey;
      tweakCipher = Aes.Create();
      tweakCipher.Key = tweakKey;
    }

    public void EncryptSector(byte[] sector, ulong sectorNum) => CryptSector(sector, 0, sector.Length, sectorNum, true);
    public void DecryptSector(byte[] sector, ulong sectorNum) => CryptSector(sector, 0, sector.Length, sectorNum, false);
    public void CryptSector(byte[] sector, ulong sectorNum, bool encrypt = false) => CryptSector(sector, 0, sector.Length, sectorNum, encrypt);

    /// <summary>Transforms buf[offset .. offset+length) in place as XTS sector number sectorNum.</summary>
    public void CryptSector(byte[] buf, int offset, int length, ulong sectorNum, bool encrypt)
    {
      if ((length & 15) != 0) throw new ArgumentException("XTS length must be a multiple of 16");
      if (tweaks.Length < length)
      {
        tweaks = new byte[length]; tmpIn = new byte[length]; tmpOut = new byte[length];
      }
      Array.Clear(tweakBlock, 0, 16);
      for (int k = 0; k < 8; k++) tweakBlock[k] = (byte)(sectorNum >> (8 * k));
      tweakCipher.EncryptEcb(tweakBlock, encTweak, PaddingMode.None);
      ulong lo = BitConverter.ToUInt64(encTweak, 0), hi = BitConverter.ToUInt64(encTweak, 8);

      var tw = MemoryMarshal.Cast<byte, ulong>(new Span<byte>(tweaks, 0, length));
      for (int i = 0; i < tw.Length; i += 2)
      {
        tw[i] = lo; tw[i + 1] = hi;
        // multiply the tweak by x in GF(2^128) (little-endian, reduction polynomial 0x87)
        ulong carry = hi >> 63;
        hi = (hi << 1) | (lo >> 63);
        lo <<= 1;
        if (carry != 0) lo ^= 0x87;
      }
      var data = MemoryMarshal.Cast<byte, ulong>(new Span<byte>(buf, offset, length));
      var tin = MemoryMarshal.Cast<byte, ulong>(new Span<byte>(tmpIn, 0, length));
      for (int i = 0; i < data.Length; i++) tin[i] = data[i] ^ tw[i];
      if (encrypt) cipher.EncryptEcb(new ReadOnlySpan<byte>(tmpIn, 0, length), new Span<byte>(tmpOut, 0, length), PaddingMode.None);
      else cipher.DecryptEcb(new ReadOnlySpan<byte>(tmpIn, 0, length), new Span<byte>(tmpOut, 0, length), PaddingMode.None);
      var tout = MemoryMarshal.Cast<byte, ulong>(new Span<byte>(tmpOut, 0, length));
      for (int i = 0; i < data.Length; i++) data[i] = tout[i] ^ tw[i];
    }
  }
}

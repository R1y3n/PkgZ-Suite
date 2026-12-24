using System;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Security.Cryptography;
using X86Aes = System.Runtime.Intrinsics.X86.Aes;

namespace LibOrbisPkg.Util
{
  /// <summary>
  /// AES-128-XTS, bulk implementation. Bit-for-bit compatible with the previous implementation.
  ///
  /// Per sector the work is:  T = AES_tweakKey(sectorNumber);  data ^= T*x^i;  ECB(data);  data ^= T*x^i.
  /// What makes it fast:
  ///  * the whole 4 KiB sector goes through ONE AES-ECB call (platform AES-NI / VAES pipeline) instead of one per 16 B,
  ///  * the in-place ECB call needs no staging copies (input == output is allowed for ECB),
  ///  * the GF(2^128) tweak sequence is produced with four independent dependency chains (multiply by x^4 per step),
  ///    so the CPU can overlap them instead of waiting on one 128-bit shift chain,
  ///  * the XOR passes are 256/512-bit SIMD and the 4 KiB working set stays in L1,
  ///  * the tweak seeds of many sectors are encrypted in a single ECB call (CryptSectors).
  /// An instance is NOT thread-safe; use one per thread.
  /// </summary>
  public class XtsBlockTransform
  {
    private readonly System.Security.Cryptography.Aes cipher;       // data key (ECB) - fallback path only
    private readonly System.Security.Cryptography.Aes tweakCipher;  // tweak key (ECB) - fallback path only
    private readonly bool useNi;       // AES-NI kernel available
    private readonly Vector128<byte>[] encRk = new Vector128<byte>[11];   // data key: encryption round keys
    private readonly Vector128<byte>[] decRk = new Vector128<byte>[11];   // data key: equivalent-inverse-cipher round keys
    private readonly Vector128<byte>[] tweakRk = new Vector128<byte>[11]; // tweak key: encryption round keys
    private byte[] tweaks = new byte[4096];   // per-sector tweak table (one sector worth)
    private byte[] seeds = new byte[16 * 16]; // sector-number blocks -> encrypted tweak seeds

    // carry-less multiply of the 4 bits shifted out of the top of a tweak by the GF(2^128) reduction polynomial 0x87
    private static readonly ushort[] Reduce4 = BuildReduce4();
    private static ushort[] BuildReduce4()
    {
      var t = new ushort[16];
      for (int c = 0; c < 16; c++)
      {
        int r = 0;
        for (int b = 0; b < 4; b++) if ((c & (1 << b)) != 0) r ^= 0x87 << b;
        t[c] = (ushort)r;
      }
      return t;
    }

    public XtsBlockTransform(byte[] dataKey, byte[] tweakKey)
    {
      if (dataKey.Length == 16 && tweakKey.Length == 16 && X86Aes.IsSupported && Sse2.IsSupported)
      {
        useNi = true;
        ExpandKey(dataKey, encRk);
        decRk[0] = encRk[10];
        for (int i = 1; i < 10; i++) decRk[i] = X86Aes.InverseMixColumns(encRk[10 - i]);
        decRk[10] = encRk[0];
        ExpandKey(tweakKey, tweakRk);
      }
      else
      {
        cipher = System.Security.Cryptography.Aes.Create();
        cipher.Key = dataKey;
        tweakCipher = System.Security.Cryptography.Aes.Create();
        tweakCipher.Key = tweakKey;
      }
    }

    // ---- AES-128 key schedule with AES-NI -------------------------------------------------------------------
    private static Vector128<byte> ExpandStep(Vector128<byte> key, Vector128<byte> assist)
    {
      assist = Sse2.Shuffle(assist.AsInt32(), 0xFF).AsByte();
      key = Sse2.Xor(key, Sse2.ShiftLeftLogical128BitLane(key, 4));
      key = Sse2.Xor(key, Sse2.ShiftLeftLogical128BitLane(key, 4));
      key = Sse2.Xor(key, Sse2.ShiftLeftLogical128BitLane(key, 4));
      return Sse2.Xor(key, assist);
    }
    private static void ExpandKey(byte[] key, Vector128<byte>[] rk)
    {
      var k = Vector128.Create(key);
      rk[0] = k;
      k = ExpandStep(k, X86Aes.KeygenAssist(k, 0x01)); rk[1] = k;
      k = ExpandStep(k, X86Aes.KeygenAssist(k, 0x02)); rk[2] = k;
      k = ExpandStep(k, X86Aes.KeygenAssist(k, 0x04)); rk[3] = k;
      k = ExpandStep(k, X86Aes.KeygenAssist(k, 0x08)); rk[4] = k;
      k = ExpandStep(k, X86Aes.KeygenAssist(k, 0x10)); rk[5] = k;
      k = ExpandStep(k, X86Aes.KeygenAssist(k, 0x20)); rk[6] = k;
      k = ExpandStep(k, X86Aes.KeygenAssist(k, 0x40)); rk[7] = k;
      k = ExpandStep(k, X86Aes.KeygenAssist(k, 0x80)); rk[8] = k;
      k = ExpandStep(k, X86Aes.KeygenAssist(k, 0x1b)); rk[9] = k;
      k = ExpandStep(k, X86Aes.KeygenAssist(k, 0x36)); rk[10] = k;
    }

    public void EncryptSector(byte[] sector, ulong sectorNum) => CryptSector(sector, 0, sector.Length, sectorNum, true);
    public void DecryptSector(byte[] sector, ulong sectorNum) => CryptSector(sector, 0, sector.Length, sectorNum, false);
    public void CryptSector(byte[] sector, ulong sectorNum, bool encrypt = false) => CryptSector(sector, 0, sector.Length, sectorNum, encrypt);

    /// <summary>Transforms buf[offset .. offset+length) in place as XTS sector number sectorNum.</summary>
    public void CryptSector(byte[] buf, int offset, int length, ulong sectorNum, bool encrypt)
      => CryptSector(new Span<byte>(buf, offset, length), sectorNum, encrypt);

    /// <summary>Transforms one XTS sector in place.</summary>
    public void CryptSector(Span<byte> data, ulong sectorNum, bool encrypt)
    {
      if ((data.Length & 15) != 0) throw new ArgumentException("XTS length must be a multiple of 16");
      if (data.Length == 0) return;
      EnsureTweakBuffer(data.Length);
      // tweak seed = AES_tweakKey(sector number as a 128-bit little-endian value)
      Span<byte> seed = stackalloc byte[16];
      seed.Clear();
      BinaryPrimitives.WriteUInt64LittleEndian(seed, sectorNum);
      EncryptSeeds(seed);
      CryptWithSeed(data, seed, encrypt);
    }

    /// <summary>
    /// Transforms data in place as consecutive XTS sectors of sectorSize bytes, numbered firstSector, firstSector+1, ...
    /// Equivalent to calling CryptSector once per sector, but all tweak seeds are produced with one cipher call.
    /// </summary>
    public void CryptSectors(Span<byte> data, ulong firstSector, int sectorSize, bool encrypt)
    {
      if (sectorSize <= 0 || (sectorSize & 15) != 0) throw new ArgumentException("XTS sector size must be a multiple of 16");
      if (data.Length % sectorSize != 0) throw new ArgumentException("data length must be a whole number of sectors");
      int n = data.Length / sectorSize;
      if (n == 0) return;
      EnsureTweakBuffer(sectorSize);
      if (seeds.Length < n * 16) seeds = new byte[n * 16];
      var seedSpan = new Span<byte>(seeds, 0, n * 16);
      seedSpan.Clear();
      for (int i = 0; i < n; i++) BinaryPrimitives.WriteUInt64LittleEndian(seedSpan.Slice(i * 16, 8), firstSector + (ulong)i);
      EncryptSeeds(seedSpan);
      for (int i = 0; i < n; i++)
        CryptWithSeed(data.Slice(i * sectorSize, sectorSize), seedSpan.Slice(i * 16, 16), encrypt);
    }

    private void EnsureTweakBuffer(int length)
    {
      if (tweaks.Length < length) tweaks = new byte[length];
    }

    private void CryptWithSeed(Span<byte> data, ReadOnlySpan<byte> seed, bool encrypt)
    {
      int length = data.Length;
      if (useNi && (length & 127) == 0)
      {
        ulong sl = BinaryPrimitives.ReadUInt64LittleEndian(seed), sh = BinaryPrimitives.ReadUInt64LittleEndian(seed.Slice(8));
        if (encrypt) EncryptNiFused(data, sl, sh); else DecryptNiFused(data, sl, sh);
        return;
      }
      var tw = new Span<byte>(tweaks, 0, length);
      FillTweaks(tw, BinaryPrimitives.ReadUInt64LittleEndian(seed), BinaryPrimitives.ReadUInt64LittleEndian(seed.Slice(8)));
      if (useNi) { if (encrypt) EncryptNi(data, tw); else DecryptNi(data, tw); return; }
      Xor(data, tw);
      if (encrypt) cipher.EncryptEcb(data, data, PaddingMode.None);
      else cipher.DecryptEcb(data, data, PaddingMode.None);
      Xor(data, tw);
    }

    // Fused + software-pipelined: the tweaks of group g+1 are generated (scalar ALU ports) while the AES units work on
    // group g, so tweak generation is hidden behind the AES latency/throughput instead of being added to it.
    private void EncryptNiFused(Span<byte> data, ulong seedLo, ulong seedHi)
    {
      ref byte d = ref MemoryMarshal.GetReference(data);
      var k = encRk;
      Vector128<byte> k0 = k[0], k1 = k[1], k2 = k[2], k3 = k[3], k4 = k[4], k5 = k[5], k6 = k[6], k7 = k[7], k8 = k[8], k9 = k[9], k10 = k[10];
      Span<byte> ring = stackalloc byte[256];
      ref byte r0 = ref MemoryMarshal.GetReference(ring);
      var c = new TweakChains(seedLo, seedHi);
      c.Gen8(ref r0);
      int n = data.Length, i = 0, cur = 0;
      for (; i < n; i += 128)
      {
        nuint o = (nuint)i;
        int nxt = cur ^ 128;
        if (i + 128 < n) c.Gen8(ref Unsafe.Add(ref r0, nxt));
        ref byte t = ref Unsafe.Add(ref r0, cur);
        var t0 = Vector128.LoadUnsafe(ref t); var t1 = Vector128.LoadUnsafe(ref t, 16);
        var t2 = Vector128.LoadUnsafe(ref t, 32); var t3 = Vector128.LoadUnsafe(ref t, 48);
        var t4 = Vector128.LoadUnsafe(ref t, 64); var t5 = Vector128.LoadUnsafe(ref t, 80);
        var t6 = Vector128.LoadUnsafe(ref t, 96); var t7 = Vector128.LoadUnsafe(ref t, 112);
        var a0 = Vector128.LoadUnsafe(ref d, o) ^ t0 ^ k0; var a1 = Vector128.LoadUnsafe(ref d, o + 16) ^ t1 ^ k0;
        var a2 = Vector128.LoadUnsafe(ref d, o + 32) ^ t2 ^ k0; var a3 = Vector128.LoadUnsafe(ref d, o + 48) ^ t3 ^ k0;
        var a4 = Vector128.LoadUnsafe(ref d, o + 64) ^ t4 ^ k0; var a5 = Vector128.LoadUnsafe(ref d, o + 80) ^ t5 ^ k0;
        var a6 = Vector128.LoadUnsafe(ref d, o + 96) ^ t6 ^ k0; var a7 = Vector128.LoadUnsafe(ref d, o + 112) ^ t7 ^ k0;
        a0 = X86Aes.Encrypt(a0, k1); a1 = X86Aes.Encrypt(a1, k1); a2 = X86Aes.Encrypt(a2, k1); a3 = X86Aes.Encrypt(a3, k1); a4 = X86Aes.Encrypt(a4, k1); a5 = X86Aes.Encrypt(a5, k1); a6 = X86Aes.Encrypt(a6, k1); a7 = X86Aes.Encrypt(a7, k1);
        a0 = X86Aes.Encrypt(a0, k2); a1 = X86Aes.Encrypt(a1, k2); a2 = X86Aes.Encrypt(a2, k2); a3 = X86Aes.Encrypt(a3, k2); a4 = X86Aes.Encrypt(a4, k2); a5 = X86Aes.Encrypt(a5, k2); a6 = X86Aes.Encrypt(a6, k2); a7 = X86Aes.Encrypt(a7, k2);
        a0 = X86Aes.Encrypt(a0, k3); a1 = X86Aes.Encrypt(a1, k3); a2 = X86Aes.Encrypt(a2, k3); a3 = X86Aes.Encrypt(a3, k3); a4 = X86Aes.Encrypt(a4, k3); a5 = X86Aes.Encrypt(a5, k3); a6 = X86Aes.Encrypt(a6, k3); a7 = X86Aes.Encrypt(a7, k3);
        a0 = X86Aes.Encrypt(a0, k4); a1 = X86Aes.Encrypt(a1, k4); a2 = X86Aes.Encrypt(a2, k4); a3 = X86Aes.Encrypt(a3, k4); a4 = X86Aes.Encrypt(a4, k4); a5 = X86Aes.Encrypt(a5, k4); a6 = X86Aes.Encrypt(a6, k4); a7 = X86Aes.Encrypt(a7, k4);
        a0 = X86Aes.Encrypt(a0, k5); a1 = X86Aes.Encrypt(a1, k5); a2 = X86Aes.Encrypt(a2, k5); a3 = X86Aes.Encrypt(a3, k5); a4 = X86Aes.Encrypt(a4, k5); a5 = X86Aes.Encrypt(a5, k5); a6 = X86Aes.Encrypt(a6, k5); a7 = X86Aes.Encrypt(a7, k5);
        a0 = X86Aes.Encrypt(a0, k6); a1 = X86Aes.Encrypt(a1, k6); a2 = X86Aes.Encrypt(a2, k6); a3 = X86Aes.Encrypt(a3, k6); a4 = X86Aes.Encrypt(a4, k6); a5 = X86Aes.Encrypt(a5, k6); a6 = X86Aes.Encrypt(a6, k6); a7 = X86Aes.Encrypt(a7, k6);
        a0 = X86Aes.Encrypt(a0, k7); a1 = X86Aes.Encrypt(a1, k7); a2 = X86Aes.Encrypt(a2, k7); a3 = X86Aes.Encrypt(a3, k7); a4 = X86Aes.Encrypt(a4, k7); a5 = X86Aes.Encrypt(a5, k7); a6 = X86Aes.Encrypt(a6, k7); a7 = X86Aes.Encrypt(a7, k7);
        a0 = X86Aes.Encrypt(a0, k8); a1 = X86Aes.Encrypt(a1, k8); a2 = X86Aes.Encrypt(a2, k8); a3 = X86Aes.Encrypt(a3, k8); a4 = X86Aes.Encrypt(a4, k8); a5 = X86Aes.Encrypt(a5, k8); a6 = X86Aes.Encrypt(a6, k8); a7 = X86Aes.Encrypt(a7, k8);
        a0 = X86Aes.Encrypt(a0, k9); a1 = X86Aes.Encrypt(a1, k9); a2 = X86Aes.Encrypt(a2, k9); a3 = X86Aes.Encrypt(a3, k9); a4 = X86Aes.Encrypt(a4, k9); a5 = X86Aes.Encrypt(a5, k9); a6 = X86Aes.Encrypt(a6, k9); a7 = X86Aes.Encrypt(a7, k9);
        (X86Aes.EncryptLast(a0, k10) ^ t0).StoreUnsafe(ref d, o); (X86Aes.EncryptLast(a1, k10) ^ t1).StoreUnsafe(ref d, o + 16);
        (X86Aes.EncryptLast(a2, k10) ^ t2).StoreUnsafe(ref d, o + 32); (X86Aes.EncryptLast(a3, k10) ^ t3).StoreUnsafe(ref d, o + 48);
        (X86Aes.EncryptLast(a4, k10) ^ t4).StoreUnsafe(ref d, o + 64); (X86Aes.EncryptLast(a5, k10) ^ t5).StoreUnsafe(ref d, o + 80);
        (X86Aes.EncryptLast(a6, k10) ^ t6).StoreUnsafe(ref d, o + 96); (X86Aes.EncryptLast(a7, k10) ^ t7).StoreUnsafe(ref d, o + 112);
        cur = nxt;
      }
    }

    // Fused + software-pipelined: the tweaks of group g+1 are generated (scalar ALU ports) while the AES units work on
    // group g, so tweak generation is hidden behind the AES latency/throughput instead of being added to it.
    private void DecryptNiFused(Span<byte> data, ulong seedLo, ulong seedHi)
    {
      ref byte d = ref MemoryMarshal.GetReference(data);
      var k = decRk;
      Vector128<byte> k0 = k[0], k1 = k[1], k2 = k[2], k3 = k[3], k4 = k[4], k5 = k[5], k6 = k[6], k7 = k[7], k8 = k[8], k9 = k[9], k10 = k[10];
      Span<byte> ring = stackalloc byte[256];
      ref byte r0 = ref MemoryMarshal.GetReference(ring);
      var c = new TweakChains(seedLo, seedHi);
      c.Gen8(ref r0);
      int n = data.Length, i = 0, cur = 0;
      for (; i < n; i += 128)
      {
        nuint o = (nuint)i;
        int nxt = cur ^ 128;
        if (i + 128 < n) c.Gen8(ref Unsafe.Add(ref r0, nxt));
        ref byte t = ref Unsafe.Add(ref r0, cur);
        var t0 = Vector128.LoadUnsafe(ref t); var t1 = Vector128.LoadUnsafe(ref t, 16);
        var t2 = Vector128.LoadUnsafe(ref t, 32); var t3 = Vector128.LoadUnsafe(ref t, 48);
        var t4 = Vector128.LoadUnsafe(ref t, 64); var t5 = Vector128.LoadUnsafe(ref t, 80);
        var t6 = Vector128.LoadUnsafe(ref t, 96); var t7 = Vector128.LoadUnsafe(ref t, 112);
        var a0 = Vector128.LoadUnsafe(ref d, o) ^ t0 ^ k0; var a1 = Vector128.LoadUnsafe(ref d, o + 16) ^ t1 ^ k0;
        var a2 = Vector128.LoadUnsafe(ref d, o + 32) ^ t2 ^ k0; var a3 = Vector128.LoadUnsafe(ref d, o + 48) ^ t3 ^ k0;
        var a4 = Vector128.LoadUnsafe(ref d, o + 64) ^ t4 ^ k0; var a5 = Vector128.LoadUnsafe(ref d, o + 80) ^ t5 ^ k0;
        var a6 = Vector128.LoadUnsafe(ref d, o + 96) ^ t6 ^ k0; var a7 = Vector128.LoadUnsafe(ref d, o + 112) ^ t7 ^ k0;
        a0 = X86Aes.Decrypt(a0, k1); a1 = X86Aes.Decrypt(a1, k1); a2 = X86Aes.Decrypt(a2, k1); a3 = X86Aes.Decrypt(a3, k1); a4 = X86Aes.Decrypt(a4, k1); a5 = X86Aes.Decrypt(a5, k1); a6 = X86Aes.Decrypt(a6, k1); a7 = X86Aes.Decrypt(a7, k1);
        a0 = X86Aes.Decrypt(a0, k2); a1 = X86Aes.Decrypt(a1, k2); a2 = X86Aes.Decrypt(a2, k2); a3 = X86Aes.Decrypt(a3, k2); a4 = X86Aes.Decrypt(a4, k2); a5 = X86Aes.Decrypt(a5, k2); a6 = X86Aes.Decrypt(a6, k2); a7 = X86Aes.Decrypt(a7, k2);
        a0 = X86Aes.Decrypt(a0, k3); a1 = X86Aes.Decrypt(a1, k3); a2 = X86Aes.Decrypt(a2, k3); a3 = X86Aes.Decrypt(a3, k3); a4 = X86Aes.Decrypt(a4, k3); a5 = X86Aes.Decrypt(a5, k3); a6 = X86Aes.Decrypt(a6, k3); a7 = X86Aes.Decrypt(a7, k3);
        a0 = X86Aes.Decrypt(a0, k4); a1 = X86Aes.Decrypt(a1, k4); a2 = X86Aes.Decrypt(a2, k4); a3 = X86Aes.Decrypt(a3, k4); a4 = X86Aes.Decrypt(a4, k4); a5 = X86Aes.Decrypt(a5, k4); a6 = X86Aes.Decrypt(a6, k4); a7 = X86Aes.Decrypt(a7, k4);
        a0 = X86Aes.Decrypt(a0, k5); a1 = X86Aes.Decrypt(a1, k5); a2 = X86Aes.Decrypt(a2, k5); a3 = X86Aes.Decrypt(a3, k5); a4 = X86Aes.Decrypt(a4, k5); a5 = X86Aes.Decrypt(a5, k5); a6 = X86Aes.Decrypt(a6, k5); a7 = X86Aes.Decrypt(a7, k5);
        a0 = X86Aes.Decrypt(a0, k6); a1 = X86Aes.Decrypt(a1, k6); a2 = X86Aes.Decrypt(a2, k6); a3 = X86Aes.Decrypt(a3, k6); a4 = X86Aes.Decrypt(a4, k6); a5 = X86Aes.Decrypt(a5, k6); a6 = X86Aes.Decrypt(a6, k6); a7 = X86Aes.Decrypt(a7, k6);
        a0 = X86Aes.Decrypt(a0, k7); a1 = X86Aes.Decrypt(a1, k7); a2 = X86Aes.Decrypt(a2, k7); a3 = X86Aes.Decrypt(a3, k7); a4 = X86Aes.Decrypt(a4, k7); a5 = X86Aes.Decrypt(a5, k7); a6 = X86Aes.Decrypt(a6, k7); a7 = X86Aes.Decrypt(a7, k7);
        a0 = X86Aes.Decrypt(a0, k8); a1 = X86Aes.Decrypt(a1, k8); a2 = X86Aes.Decrypt(a2, k8); a3 = X86Aes.Decrypt(a3, k8); a4 = X86Aes.Decrypt(a4, k8); a5 = X86Aes.Decrypt(a5, k8); a6 = X86Aes.Decrypt(a6, k8); a7 = X86Aes.Decrypt(a7, k8);
        a0 = X86Aes.Decrypt(a0, k9); a1 = X86Aes.Decrypt(a1, k9); a2 = X86Aes.Decrypt(a2, k9); a3 = X86Aes.Decrypt(a3, k9); a4 = X86Aes.Decrypt(a4, k9); a5 = X86Aes.Decrypt(a5, k9); a6 = X86Aes.Decrypt(a6, k9); a7 = X86Aes.Decrypt(a7, k9);
        (X86Aes.DecryptLast(a0, k10) ^ t0).StoreUnsafe(ref d, o); (X86Aes.DecryptLast(a1, k10) ^ t1).StoreUnsafe(ref d, o + 16);
        (X86Aes.DecryptLast(a2, k10) ^ t2).StoreUnsafe(ref d, o + 32); (X86Aes.DecryptLast(a3, k10) ^ t3).StoreUnsafe(ref d, o + 48);
        (X86Aes.DecryptLast(a4, k10) ^ t4).StoreUnsafe(ref d, o + 64); (X86Aes.DecryptLast(a5, k10) ^ t5).StoreUnsafe(ref d, o + 80);
        (X86Aes.DecryptLast(a6, k10) ^ t6).StoreUnsafe(ref d, o + 96); (X86Aes.DecryptLast(a7, k10) ^ t7).StoreUnsafe(ref d, o + 112);
        cur = nxt;
      }
    }

    private struct TweakChains
    {
      private ulong l0, h0, l1, h1, l2, h2, l3, h3;
      public TweakChains(ulong lo, ulong hi)
      {
        l0 = lo; h0 = hi;
        Mul2(l0, h0, out l1, out h1);
        Mul2(l1, h1, out l2, out h2);
        Mul2(l2, h2, out l3, out h3);
      }
      /// <summary>Emits the next 8 tweaks (128 bytes) and advances all four chains by x^8.</summary>
      [MethodImpl(MethodImplOptions.AggressiveInlining)]
      public void Gen8(ref byte dst)
      {
        ref ushort red = ref MemoryMarshal.GetArrayDataReference(Reduce4);
        ref ulong p = ref Unsafe.As<byte, ulong>(ref dst);
        for (int g = 0; g < 2; g++)
        {
          Unsafe.Add(ref p, g * 8) = l0; Unsafe.Add(ref p, g * 8 + 1) = h0;
          Unsafe.Add(ref p, g * 8 + 2) = l1; Unsafe.Add(ref p, g * 8 + 3) = h1;
          Unsafe.Add(ref p, g * 8 + 4) = l2; Unsafe.Add(ref p, g * 8 + 5) = h2;
          Unsafe.Add(ref p, g * 8 + 6) = l3; Unsafe.Add(ref p, g * 8 + 7) = h3;
          ulong c0 = h0 >> 60, c1 = h1 >> 60, c2 = h2 >> 60, c3 = h3 >> 60;
          h0 = (h0 << 4) | (l0 >> 60); l0 = (l0 << 4) ^ Unsafe.Add(ref red, (nint)c0);
          h1 = (h1 << 4) | (l1 >> 60); l1 = (l1 << 4) ^ Unsafe.Add(ref red, (nint)c1);
          h2 = (h2 << 4) | (l2 >> 60); l2 = (l2 << 4) ^ Unsafe.Add(ref red, (nint)c2);
          h3 = (h3 << 4) | (l3 >> 60); l3 = (l3 << 4) ^ Unsafe.Add(ref red, (nint)c3);
        }
      }
    }

    /// <summary>Encrypts 16-byte blocks of 'seeds' (sector numbers) with the tweak key, in place.</summary>
    private void EncryptSeeds(Span<byte> seeds)
    {
      if (!useNi) { tweakCipher.EncryptEcb(seeds, seeds, PaddingMode.None); return; }
      ref byte p = ref MemoryMarshal.GetReference(seeds);
      for (int off = 0; off < seeds.Length; off += 16)
      {
        var v = Vector128.LoadUnsafe(ref p, (nuint)off) ^ tweakRk[0];
        for (int r = 1; r < 10; r++) v = X86Aes.Encrypt(v, tweakRk[r]);
        X86Aes.EncryptLast(v, tweakRk[10]).StoreUnsafe(ref p, (nuint)off);
      }
    }

    // data = ECB_enc(data ^ T) ^ T, 8 blocks in flight so the AES units stay saturated; tweak xor is folded into round 0.
    private void EncryptNi(Span<byte> data, ReadOnlySpan<byte> tw)
    {
      ref byte d = ref MemoryMarshal.GetReference(data);
      ref byte t = ref MemoryMarshal.GetReference(tw);
      var k = encRk;
      Vector128<byte> k0 = k[0], k1 = k[1], k2 = k[2], k3 = k[3], k4 = k[4], k5 = k[5], k6 = k[6], k7 = k[7], k8 = k[8], k9 = k[9], k10 = k[10];
      int n = data.Length, i = 0;
      for (; i + 128 <= n; i += 128)
      {
        nuint o = (nuint)i;
        var t0 = Vector128.LoadUnsafe(ref t, o); var t1 = Vector128.LoadUnsafe(ref t, o + 16);
        var t2 = Vector128.LoadUnsafe(ref t, o + 32); var t3 = Vector128.LoadUnsafe(ref t, o + 48);
        var t4 = Vector128.LoadUnsafe(ref t, o + 64); var t5 = Vector128.LoadUnsafe(ref t, o + 80);
        var t6 = Vector128.LoadUnsafe(ref t, o + 96); var t7 = Vector128.LoadUnsafe(ref t, o + 112);
        var a0 = Vector128.LoadUnsafe(ref d, o) ^ t0 ^ k0; var a1 = Vector128.LoadUnsafe(ref d, o + 16) ^ t1 ^ k0;
        var a2 = Vector128.LoadUnsafe(ref d, o + 32) ^ t2 ^ k0; var a3 = Vector128.LoadUnsafe(ref d, o + 48) ^ t3 ^ k0;
        var a4 = Vector128.LoadUnsafe(ref d, o + 64) ^ t4 ^ k0; var a5 = Vector128.LoadUnsafe(ref d, o + 80) ^ t5 ^ k0;
        var a6 = Vector128.LoadUnsafe(ref d, o + 96) ^ t6 ^ k0; var a7 = Vector128.LoadUnsafe(ref d, o + 112) ^ t7 ^ k0;
        a0 = X86Aes.Encrypt(a0, k1); a1 = X86Aes.Encrypt(a1, k1); a2 = X86Aes.Encrypt(a2, k1); a3 = X86Aes.Encrypt(a3, k1); a4 = X86Aes.Encrypt(a4, k1); a5 = X86Aes.Encrypt(a5, k1); a6 = X86Aes.Encrypt(a6, k1); a7 = X86Aes.Encrypt(a7, k1);
        a0 = X86Aes.Encrypt(a0, k2); a1 = X86Aes.Encrypt(a1, k2); a2 = X86Aes.Encrypt(a2, k2); a3 = X86Aes.Encrypt(a3, k2); a4 = X86Aes.Encrypt(a4, k2); a5 = X86Aes.Encrypt(a5, k2); a6 = X86Aes.Encrypt(a6, k2); a7 = X86Aes.Encrypt(a7, k2);
        a0 = X86Aes.Encrypt(a0, k3); a1 = X86Aes.Encrypt(a1, k3); a2 = X86Aes.Encrypt(a2, k3); a3 = X86Aes.Encrypt(a3, k3); a4 = X86Aes.Encrypt(a4, k3); a5 = X86Aes.Encrypt(a5, k3); a6 = X86Aes.Encrypt(a6, k3); a7 = X86Aes.Encrypt(a7, k3);
        a0 = X86Aes.Encrypt(a0, k4); a1 = X86Aes.Encrypt(a1, k4); a2 = X86Aes.Encrypt(a2, k4); a3 = X86Aes.Encrypt(a3, k4); a4 = X86Aes.Encrypt(a4, k4); a5 = X86Aes.Encrypt(a5, k4); a6 = X86Aes.Encrypt(a6, k4); a7 = X86Aes.Encrypt(a7, k4);
        a0 = X86Aes.Encrypt(a0, k5); a1 = X86Aes.Encrypt(a1, k5); a2 = X86Aes.Encrypt(a2, k5); a3 = X86Aes.Encrypt(a3, k5); a4 = X86Aes.Encrypt(a4, k5); a5 = X86Aes.Encrypt(a5, k5); a6 = X86Aes.Encrypt(a6, k5); a7 = X86Aes.Encrypt(a7, k5);
        a0 = X86Aes.Encrypt(a0, k6); a1 = X86Aes.Encrypt(a1, k6); a2 = X86Aes.Encrypt(a2, k6); a3 = X86Aes.Encrypt(a3, k6); a4 = X86Aes.Encrypt(a4, k6); a5 = X86Aes.Encrypt(a5, k6); a6 = X86Aes.Encrypt(a6, k6); a7 = X86Aes.Encrypt(a7, k6);
        a0 = X86Aes.Encrypt(a0, k7); a1 = X86Aes.Encrypt(a1, k7); a2 = X86Aes.Encrypt(a2, k7); a3 = X86Aes.Encrypt(a3, k7); a4 = X86Aes.Encrypt(a4, k7); a5 = X86Aes.Encrypt(a5, k7); a6 = X86Aes.Encrypt(a6, k7); a7 = X86Aes.Encrypt(a7, k7);
        a0 = X86Aes.Encrypt(a0, k8); a1 = X86Aes.Encrypt(a1, k8); a2 = X86Aes.Encrypt(a2, k8); a3 = X86Aes.Encrypt(a3, k8); a4 = X86Aes.Encrypt(a4, k8); a5 = X86Aes.Encrypt(a5, k8); a6 = X86Aes.Encrypt(a6, k8); a7 = X86Aes.Encrypt(a7, k8);
        a0 = X86Aes.Encrypt(a0, k9); a1 = X86Aes.Encrypt(a1, k9); a2 = X86Aes.Encrypt(a2, k9); a3 = X86Aes.Encrypt(a3, k9); a4 = X86Aes.Encrypt(a4, k9); a5 = X86Aes.Encrypt(a5, k9); a6 = X86Aes.Encrypt(a6, k9); a7 = X86Aes.Encrypt(a7, k9);
        (X86Aes.EncryptLast(a0, k10) ^ t0).StoreUnsafe(ref d, o); (X86Aes.EncryptLast(a1, k10) ^ t1).StoreUnsafe(ref d, o + 16);
        (X86Aes.EncryptLast(a2, k10) ^ t2).StoreUnsafe(ref d, o + 32); (X86Aes.EncryptLast(a3, k10) ^ t3).StoreUnsafe(ref d, o + 48);
        (X86Aes.EncryptLast(a4, k10) ^ t4).StoreUnsafe(ref d, o + 64); (X86Aes.EncryptLast(a5, k10) ^ t5).StoreUnsafe(ref d, o + 80);
        (X86Aes.EncryptLast(a6, k10) ^ t6).StoreUnsafe(ref d, o + 96); (X86Aes.EncryptLast(a7, k10) ^ t7).StoreUnsafe(ref d, o + 112);
      }
      for (; i < n; i += 16)
      {
        nuint o = (nuint)i;
        var tt = Vector128.LoadUnsafe(ref t, o);
        var a = Vector128.LoadUnsafe(ref d, o) ^ tt ^ k0;
        a = X86Aes.Encrypt(a, k1); a = X86Aes.Encrypt(a, k2); a = X86Aes.Encrypt(a, k3); a = X86Aes.Encrypt(a, k4); a = X86Aes.Encrypt(a, k5);
        a = X86Aes.Encrypt(a, k6); a = X86Aes.Encrypt(a, k7); a = X86Aes.Encrypt(a, k8); a = X86Aes.Encrypt(a, k9);
        (X86Aes.EncryptLast(a, k10) ^ tt).StoreUnsafe(ref d, o);
      }
    }

    private void DecryptNi(Span<byte> data, ReadOnlySpan<byte> tw)
    {
      ref byte d = ref MemoryMarshal.GetReference(data);
      ref byte t = ref MemoryMarshal.GetReference(tw);
      var k = decRk;
      Vector128<byte> k0 = k[0], k1 = k[1], k2 = k[2], k3 = k[3], k4 = k[4], k5 = k[5], k6 = k[6], k7 = k[7], k8 = k[8], k9 = k[9], k10 = k[10];
      int n = data.Length, i = 0;
      for (; i + 128 <= n; i += 128)
      {
        nuint o = (nuint)i;
        var t0 = Vector128.LoadUnsafe(ref t, o); var t1 = Vector128.LoadUnsafe(ref t, o + 16);
        var t2 = Vector128.LoadUnsafe(ref t, o + 32); var t3 = Vector128.LoadUnsafe(ref t, o + 48);
        var t4 = Vector128.LoadUnsafe(ref t, o + 64); var t5 = Vector128.LoadUnsafe(ref t, o + 80);
        var t6 = Vector128.LoadUnsafe(ref t, o + 96); var t7 = Vector128.LoadUnsafe(ref t, o + 112);
        var a0 = Vector128.LoadUnsafe(ref d, o) ^ t0 ^ k0; var a1 = Vector128.LoadUnsafe(ref d, o + 16) ^ t1 ^ k0;
        var a2 = Vector128.LoadUnsafe(ref d, o + 32) ^ t2 ^ k0; var a3 = Vector128.LoadUnsafe(ref d, o + 48) ^ t3 ^ k0;
        var a4 = Vector128.LoadUnsafe(ref d, o + 64) ^ t4 ^ k0; var a5 = Vector128.LoadUnsafe(ref d, o + 80) ^ t5 ^ k0;
        var a6 = Vector128.LoadUnsafe(ref d, o + 96) ^ t6 ^ k0; var a7 = Vector128.LoadUnsafe(ref d, o + 112) ^ t7 ^ k0;
        a0 = X86Aes.Decrypt(a0, k1); a1 = X86Aes.Decrypt(a1, k1); a2 = X86Aes.Decrypt(a2, k1); a3 = X86Aes.Decrypt(a3, k1); a4 = X86Aes.Decrypt(a4, k1); a5 = X86Aes.Decrypt(a5, k1); a6 = X86Aes.Decrypt(a6, k1); a7 = X86Aes.Decrypt(a7, k1);
        a0 = X86Aes.Decrypt(a0, k2); a1 = X86Aes.Decrypt(a1, k2); a2 = X86Aes.Decrypt(a2, k2); a3 = X86Aes.Decrypt(a3, k2); a4 = X86Aes.Decrypt(a4, k2); a5 = X86Aes.Decrypt(a5, k2); a6 = X86Aes.Decrypt(a6, k2); a7 = X86Aes.Decrypt(a7, k2);
        a0 = X86Aes.Decrypt(a0, k3); a1 = X86Aes.Decrypt(a1, k3); a2 = X86Aes.Decrypt(a2, k3); a3 = X86Aes.Decrypt(a3, k3); a4 = X86Aes.Decrypt(a4, k3); a5 = X86Aes.Decrypt(a5, k3); a6 = X86Aes.Decrypt(a6, k3); a7 = X86Aes.Decrypt(a7, k3);
        a0 = X86Aes.Decrypt(a0, k4); a1 = X86Aes.Decrypt(a1, k4); a2 = X86Aes.Decrypt(a2, k4); a3 = X86Aes.Decrypt(a3, k4); a4 = X86Aes.Decrypt(a4, k4); a5 = X86Aes.Decrypt(a5, k4); a6 = X86Aes.Decrypt(a6, k4); a7 = X86Aes.Decrypt(a7, k4);
        a0 = X86Aes.Decrypt(a0, k5); a1 = X86Aes.Decrypt(a1, k5); a2 = X86Aes.Decrypt(a2, k5); a3 = X86Aes.Decrypt(a3, k5); a4 = X86Aes.Decrypt(a4, k5); a5 = X86Aes.Decrypt(a5, k5); a6 = X86Aes.Decrypt(a6, k5); a7 = X86Aes.Decrypt(a7, k5);
        a0 = X86Aes.Decrypt(a0, k6); a1 = X86Aes.Decrypt(a1, k6); a2 = X86Aes.Decrypt(a2, k6); a3 = X86Aes.Decrypt(a3, k6); a4 = X86Aes.Decrypt(a4, k6); a5 = X86Aes.Decrypt(a5, k6); a6 = X86Aes.Decrypt(a6, k6); a7 = X86Aes.Decrypt(a7, k6);
        a0 = X86Aes.Decrypt(a0, k7); a1 = X86Aes.Decrypt(a1, k7); a2 = X86Aes.Decrypt(a2, k7); a3 = X86Aes.Decrypt(a3, k7); a4 = X86Aes.Decrypt(a4, k7); a5 = X86Aes.Decrypt(a5, k7); a6 = X86Aes.Decrypt(a6, k7); a7 = X86Aes.Decrypt(a7, k7);
        a0 = X86Aes.Decrypt(a0, k8); a1 = X86Aes.Decrypt(a1, k8); a2 = X86Aes.Decrypt(a2, k8); a3 = X86Aes.Decrypt(a3, k8); a4 = X86Aes.Decrypt(a4, k8); a5 = X86Aes.Decrypt(a5, k8); a6 = X86Aes.Decrypt(a6, k8); a7 = X86Aes.Decrypt(a7, k8);
        a0 = X86Aes.Decrypt(a0, k9); a1 = X86Aes.Decrypt(a1, k9); a2 = X86Aes.Decrypt(a2, k9); a3 = X86Aes.Decrypt(a3, k9); a4 = X86Aes.Decrypt(a4, k9); a5 = X86Aes.Decrypt(a5, k9); a6 = X86Aes.Decrypt(a6, k9); a7 = X86Aes.Decrypt(a7, k9);
        (X86Aes.DecryptLast(a0, k10) ^ t0).StoreUnsafe(ref d, o); (X86Aes.DecryptLast(a1, k10) ^ t1).StoreUnsafe(ref d, o + 16);
        (X86Aes.DecryptLast(a2, k10) ^ t2).StoreUnsafe(ref d, o + 32); (X86Aes.DecryptLast(a3, k10) ^ t3).StoreUnsafe(ref d, o + 48);
        (X86Aes.DecryptLast(a4, k10) ^ t4).StoreUnsafe(ref d, o + 64); (X86Aes.DecryptLast(a5, k10) ^ t5).StoreUnsafe(ref d, o + 80);
        (X86Aes.DecryptLast(a6, k10) ^ t6).StoreUnsafe(ref d, o + 96); (X86Aes.DecryptLast(a7, k10) ^ t7).StoreUnsafe(ref d, o + 112);
      }
      for (; i < n; i += 16)
      {
        nuint o = (nuint)i;
        var tt = Vector128.LoadUnsafe(ref t, o);
        var a = Vector128.LoadUnsafe(ref d, o) ^ tt ^ k0;
        a = X86Aes.Decrypt(a, k1); a = X86Aes.Decrypt(a, k2); a = X86Aes.Decrypt(a, k3); a = X86Aes.Decrypt(a, k4); a = X86Aes.Decrypt(a, k5);
        a = X86Aes.Decrypt(a, k6); a = X86Aes.Decrypt(a, k7); a = X86Aes.Decrypt(a, k8); a = X86Aes.Decrypt(a, k9);
        (X86Aes.DecryptLast(a, k10) ^ tt).StoreUnsafe(ref d, o);
      }
    }

    /// <summary>
    /// Writes T, T*x, T*x^2, ... (one 16-byte block each) into dst, where T = (hi:lo) little-endian 128-bit.
    /// Four chains advance by x^4 per step so their latencies overlap.
    /// </summary>
    private static void FillTweaks(Span<byte> dst, ulong lo, ulong hi)
    {
      int blocks = dst.Length >> 4;
      ref ulong d = ref Unsafe.As<byte, ulong>(ref MemoryMarshal.GetReference(dst));
      int i = 0;
      if (blocks >= 4)
      {
        ulong l0 = lo, h0 = hi, l1, h1, l2, h2, l3, h3;
        Mul2(l0, h0, out l1, out h1);
        Mul2(l1, h1, out l2, out h2);
        Mul2(l2, h2, out l3, out h3);
        ref ushort red = ref MemoryMarshal.GetArrayDataReference(Reduce4);
        for (; i + 4 <= blocks; i += 4)
        {
          ref ulong p = ref Unsafe.Add(ref d, i * 2);
          p = l0; Unsafe.Add(ref p, 1) = h0;
          Unsafe.Add(ref p, 2) = l1; Unsafe.Add(ref p, 3) = h1;
          Unsafe.Add(ref p, 4) = l2; Unsafe.Add(ref p, 5) = h2;
          Unsafe.Add(ref p, 6) = l3; Unsafe.Add(ref p, 7) = h3;
          // multiply each chain by x^4: shift left 4, fold the 4 bits that left the top back in via the polynomial
          ulong c0 = h0 >> 60, c1 = h1 >> 60, c2 = h2 >> 60, c3 = h3 >> 60;
          h0 = (h0 << 4) | (l0 >> 60); l0 = (l0 << 4) ^ Unsafe.Add(ref red, (nint)c0);
          h1 = (h1 << 4) | (l1 >> 60); l1 = (l1 << 4) ^ Unsafe.Add(ref red, (nint)c1);
          h2 = (h2 << 4) | (l2 >> 60); l2 = (l2 << 4) ^ Unsafe.Add(ref red, (nint)c2);
          h3 = (h3 << 4) | (l3 >> 60); l3 = (l3 << 4) ^ Unsafe.Add(ref red, (nint)c3);
        }
        lo = l0; hi = h0;   // chain 0 now points at block index i
      }
      for (; i < blocks; i++)
      {
        ref ulong p = ref Unsafe.Add(ref d, i * 2);
        p = lo; Unsafe.Add(ref p, 1) = hi;
        Mul2(lo, hi, out lo, out hi);
      }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Mul2(ulong lo, ulong hi, out ulong nlo, out ulong nhi)
    {
      ulong carry = hi >> 63;
      nhi = (hi << 1) | (lo >> 63);
      nlo = (lo << 1) ^ (carry * 0x87UL);
    }

    /// <summary>a ^= b (same length, multiple of 16), SIMD.</summary>
    private static void Xor(Span<byte> a, ReadOnlySpan<byte> b)
    {
      int n = a.Length, i = 0;
      ref byte pa = ref MemoryMarshal.GetReference(a);
      ref byte pb = ref MemoryMarshal.GetReference(b);
      if (Vector512.IsHardwareAccelerated)
        for (; i <= n - 64; i += 64)
          (Vector512.LoadUnsafe(ref pa, (nuint)i) ^ Vector512.LoadUnsafe(ref pb, (nuint)i)).StoreUnsafe(ref pa, (nuint)i);
      if (Vector256.IsHardwareAccelerated)
        for (; i <= n - 32; i += 32)
          (Vector256.LoadUnsafe(ref pa, (nuint)i) ^ Vector256.LoadUnsafe(ref pb, (nuint)i)).StoreUnsafe(ref pa, (nuint)i);
      for (; i <= n - 16; i += 16)
        (Vector128.LoadUnsafe(ref pa, (nuint)i) ^ Vector128.LoadUnsafe(ref pb, (nuint)i)).StoreUnsafe(ref pa, (nuint)i);
    }
  }
}

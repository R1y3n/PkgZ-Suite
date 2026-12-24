# Sony PS4 `.pkg` and `.pkgz` Format Specification

This document describes the binary structure of both formats from head to toe:

1. **Sony's normal `.pkg`** — the encrypted, signed container the PS4 console installs.
2. **`.pkgz`** — the custom lossless compressed container produced by FpkgZ (this project), which holds the logical contents of a finished merged fake PKG.

> This document describes the **structure of the formats themselves**, not the implementation code.

---

## 1. Sony PS4 `.pkg` — Normal Format

A `.pkg` is an encrypted, signed filesystem container used by Sony for PS4 games, updates, DLC, and themes. It is organized as:

```
[PKG Header 0x5A0][Header Digest 32][Header Signature 256][Entry Keys][Metas Table][Name Table][Body Entries...][PFS Image][...]
```

All multi-byte integers in the on-disk tables are **big-endian**, except the PFS image inside which is **little-endian**.

---

### 1.1 High-Level File Layout

| Offset | Size | Description |
|--------|------|-------------|
| `0x000` | `0x5A0` (1440) | PKG Header |
| `0xFE0` | 32 | Header Digest (SHA-256) |
| `0x1000` | 256 | Header Signature (RSA) |
| `0x2000` | 0x600 | Entry Keys (encrypted keyset, 7 keys) |
| `0x2600` | 0x100 | Image Key |
| `0x2700` | variable | General Digests |
| `0x2800` | variable | Metas Table (entry directory) |
| variable | variable | Entry Names Table |
| variable | variable | Body Entries (license.dat, param.sfo, icons, etc.) |
| variable | variable | PFS Image (inner filesystem, XTS-encrypted for fake PKGs) |

The header contains offsets to the entry table, body start, and PFS image. Entries reference data by absolute offset within the file.

---

### 1.2 PKG Header (0x000 – 0x5A0)

All fields below are read at the fixed offsets shown. Multi-byte integers are big-endian unless noted.

| Offset | Size | Type | Field | Meaning |
|--------|------|------|-------|---------|
| `0x00` | 4 | char[4] | `CNTMagic` | Magic: `\x7FCNT` (0x7F, 'C', 'N', 'T') |
| `0x04` | 4 | uint32 BE | `flags` | PKGFlags (see 1.2.1) |
| `0x08` | 4 | uint32 BE | `unk_0x08` | Unknown |
| `0x0C` | 4 | uint32 BE | `unk_0x0C` | Usually 0xF |
| `0x10` | 4 | uint32 BE | `entry_count` | Number of entries in the metas table |
| `0x14` | 2 | uint16 BE | `sc_entry_count` | Secure entry count |
| `0x16` | 2 | uint16 BE | `entry_count_2` | Duplicate of entry_count |
| `0x18` | 4 | uint32 BE | `entry_table_offset` | Offset to metas table |
| `0x1C` | 4 | uint32 BE | `main_ent_data_size` | |
| `0x20` | 8 | uint64 BE | `body_offset` | Start of body data |
| `0x28` | 8 | uint64 BE | `body_size` | Size of body data |
| `0x40` | 48 | char[48] | `content_id` | 36-char PS4 Content ID, NUL-padded |
| `0x70` | 4 | uint32 BE | `drm_type` | DRM type (see 1.2.2) |
| `0x74` | 4 | uint32 BE | `content_type` | Content type (see 1.2.3) |
| `0x78` | 4 | uint32 BE | `content_flags` | Content flags (see 1.2.4) |
| `0x7C` | 4 | uint32 BE | `promote_size` | |
| `0x80` | 4 | uint32 BE | `version_date` | |
| `0x84` | 4 | uint32 BE | `version_hash` | |
| `0x88` | 4 | uint32 BE | `unk_0x88` | Delta patch only? |
| `0x8C` | 4 | uint32 BE | `unk_0x8C` | Delta patch only? |
| `0x90` | 4 | uint32 BE | `unk_0x90` | Delta patch only? |
| `0x94` | 4 | uint32 BE | `unk_0x94` | Delta patch only? |
| `0x98` | 4 | uint32 BE | `iro_tag` | IRO tag (None / SF_THEME / SS_THEME) |
| `0x9C` | 4 | uint32 BE | `ekc_version` | DRM type version |
| `0x100` | 32 | byte[32] | `sc_entries1_hash` | |
| `0x120` | 32 | byte[32] | `sc_entries2_hash` | |
| `0x140` | 32 | byte[32] | `digest_table_hash` | |
| `0x160` | 32 | byte[32] | `body_digest` | |
| `0x400` | 4 | uint32 BE | `unk_0x400` | |
| `0x404` | 4 | uint32 BE | `pfs_image_count` | |
| `0x408` | 8 | uint64 BE | `pfs_flags` | PFS flags |
| `0x410` | 8 | uint64 BE | `pfs_image_offset` | Offset to PFS image |
| `0x418` | 8 | uint64 BE | `pfs_image_size` | Size of PFS image |
| `0x420` | 8 | uint64 BE | `mount_image_offset` | |
| `0x428` | 8 | uint64 BE | `mount_image_size` | |
| `0x430` | 8 | uint64 BE | `package_size` | Total package size |
| `0x438` | 4 | uint32 BE | `pfs_signed_size` | |
| `0x43C` | 4 | uint32 BE | `pfs_cache_size` | |
| `0x440` | 32 | byte[32] | `pfs_image_digest` | SHA-256 of PFS image |
| `0x460` | 32 | byte[32] | `pfs_signed_digest` | |
| `0x480` | 8 | uint64 BE | `pfs_split_size_nth_0` | |
| `0x488` | 8 | uint64 BE | `pfs_split_size_nth_1` | |

Header extends from 0x000 to 0x5A0 (1440 bytes). Fields from 0x400 onward are described by the code as possibly belonging to a container array (TODO comment in source).

#### 1.2.1 PKGFlags (flags, offset 0x04)

| Bit | Name | Meaning |
|-----|------|---------|
| `0x00000001` | Unknown | |
| `0x01000000` | VER_1 | Version 1 |
| `0x02000000` | VER_2 | Version 2 |
| `0x40000000` | INTERNAL | Internal build |
| `0x80000000` | FINALIZED | Finalized (release) |

#### 1.2.2 DrmType (offset 0x70)

| Value | Name | Meaning |
|-------|------|---------|
| `0x0` | NONE | No DRM |
| `0xF` | PS4 | PS4 DRM |

#### 1.2.3 ContentType (offset 0x74)

| Value | Name | Meaning |
|-------|------|---------|
| `0x1A` | GD | Game Data (app / patch / remaster) |
| `0x1B` | AC | Add-on Content (themes, etc.) |
| `0x1C` | AL | Add-on License (no data) |
| `0x1E` | DP | Delta Patch |

#### 1.2.4 ContentFlags (offset 0x78)

| Bit | Name | Meaning |
|-----|------|---------|
| `0x00100000` | FIRST_PATCH | First patch |
| `0x00200000` | PATCHGO | PlayGo patch |
| `0x00400000` | REMASTER | Remaster |
| `0x00800000` | PS_CLOUD | PS Cloud |
| `0x02000000` | GD_AC | GD+AC combined |
| `0x04000000` | NON_GAME | Non-game content |
| `0x08000000` | Unk_x8000000 | Unknown, possibly has data |
| `0x40000000` | SUBSEQUENT_PATCH | Subsequent patch |
| `0x41000000` | DELTA_PATCH | Delta patch |
| `0x60000000` | CUMULATIVE_PATCH | Cumulative patch |

---

### 1.3 Header Digest and Signature

| Offset | Size | Description |
|--------|------|-------------|
| `0xFE0` | 32 | Header Digest — SHA-256 computed over bytes `0x00-0x3F` and `0x400-0x47F` of the header |
| `0x1000` | 256 | Header Signature — RSA signature over the header digest |

The digest is computed by hashing the first 64 bytes and the 128 bytes starting at 0x400, skipping the middle region.

---

### 1.4 Entry Keys (offset 0x2000, size 0x600)

The Entry Keys entry (EntryId `0x00000010`) holds 7 RSA-2048-encrypted derived keys plus a seed digest. Total size is 2048 bytes (0x800) but the layout read from the metas table is:

| Offset | Size | Description |
|--------|------|-------------|
| `0x00` | 32 | `seedDigest` — SHA-256 of content ID padded to 48 bytes |
| `0x20` | 7×32 | 7 × 32-byte key digests |
| `0x160` | 7×256 | 7 × 256-byte RSA-encrypted keys |

Each key has a `digest` (SHA-256 of the derived key XOR'd with the derived key itself) and a `key` (RSA-2048 encrypted). Key index 0's key field is the RSA-encrypted passcode itself.

Key derivation: `DK(i) = ComputeKeys(contentId, passcode, i)` for i = 0..6.

To verify a passcode: compute `DK(0)`, then `SHA-256(DK(0)) XOR DK(0)` and compare against `Keys[0].digest`.

---

### 1.5 Metas Table (Entry Directory)

The metas table is an array of 32-byte `MetaEntry` structures at `entry_table_offset`. Each entry describes one body entry:

| Offset | Size | Type | Field | Meaning |
|--------|------|------|-------|---------|
| `0x00` | 4 | uint32 BE | `id` | EntryId (see 1.6) |
| `0x04` | 4 | uint32 BE | `NameTableOffset` | Offset into entry names table |
| `0x08` | 4 | uint32 BE | `Flags1` | Flags (bit 31 = encrypted) |
| `0x0C` | 4 | uint32 BE | `Flags2` | Flags (bits 12-15 = key index) |
| `0x10` | 4 | uint32 BE | `DataOffset` | Absolute offset of entry data |
| `0x14` | 4 | uint32 BE | `DataSize` | Size of entry data |
| `0x18` | 8 | — | pad | Zero-padding |

- **Encrypted** = `(Flags1 & 0x80000000) != 0`
- **KeyIndex** = `(Flags2 & 0xF000) >> 12`

Entry data is AES-CBC-CFB-128 encrypted when the encrypted flag is set. The IV/key is derived from `SHA-256(meta_bytes || derived_key)` where the meta bytes are the 32-byte MetaEntry serialized.

---

### 1.6 Entry IDs

Entry IDs identify the type of each body entry:

| ID (hex) | Name | On-disk name |
|----------|------|--------------|
| `0x00000001` | DIGESTS | `.digests` |
| `0x00000010` | ENTRY_KEYS | `.entry_keys` |
| `0x00000020` | IMAGE_KEY | `.image_key` |
| `0x00000080` | GENERAL_DIGESTS | `.general_digests` |
| `0x00000100` | METAS | `.metas` |
| `0x00000200` | ENTRY_NAMES | `.entry_names` |
| `0x00000400` | LICENSE_DAT | `license.dat` |
| `0x00000401` | LICENSE_INFO | `license.info` |
| `0x00000402` | NPTITLE_DAT | `nptitle.dat` |
| `0x00000403` | NPBIND_DAT | `npbind.dat` |
| `0x00000404` | SELFINFO_DAT | `selfinfo.dat` |
| `0x00000406` | IMAGEINFO_DAT | `imageinfo.dat` |
| `0x00000409` | PSRESERVED_DAT | `psreserved.dat` |
| `0x00001000` | PARAM_SFO | `param.sfo` |
| `0x00001001` | PLAYGO_CHUNK_DAT | `playgo-chunk.dat` |
| `0x00001002` | PLAYGO_CHUNK_SHA | `playgo-chunk.sha` |
| `0x00001003` | PLAYGO_MANIFEST_XML | `playgo-manifest.xml` |
| `0x00001007` | PUBTOOLINFO_DAT | `pubtoolinfo.dat` |
| `0x0000100B` | SHAREPARAM_JSON | `shareparam.json` |
| `0x00001006` | PIC1_PNG | `pic1.png` |
| `0x00001200+` | ICON0_PNG.. | `icon0.png`, `icon0_00.png`…`icon0_30.png` |
| `0x00001220` | PIC0_PNG | `pic0.png` |
| `0x00001240` | SND0_AT9 | `snd0.at9` |
| `0x00001241+` | PIC1_00_PNG.. | `pic1_00.png`… |
| `0x00001280+` | ICON0_DDS.. | `icon0.dds`… |
| `0x00001400+` | TROPHY__TROPHY00_TRP.. | `trophy/trophy00.trp`… |
| `0x00001600+` | KEYMAP_RP__.. | `keymap_rp/01.png`… |

PlayGo (streaming install) entries: `playgo-chunk.dat`, `playgo-chunk.sha`, `playgo-manifest.xml`, and `app/` variants.

---

### 1.7 Notable Body Entries

#### `param.sfo` (EntryId `0x00001000`)

The SFO (System File Object) contains key-value metadata. Key fields used by the merge tool:

| Key | Type | Meaning |
|-----|------|---------|
| `CATEGORY` | string | Content category (e.g. `gd`, `dp`) |
| `APP_VER` | string | Application version (e.g. `01.00`) |
| `ATTRIBUTE` | string | |
| `ATTRIBUTE2` | string | |
| `FORMAT` | string | |
| `PUBTOOLVER` | string | Publisher tool version |

The `CATEGORY` value determines whether the PKG is a game (`gd`) or patch (`dp`).

#### `license.dat` (EntryId `0x00000400`)

Encrypted license data. Contains the .rif (license file) for the content. Decrypted with entry key 3.

#### `pubtoolinfo.dat` (EntryId `0x00001007`)

Publisher tool info. Contains the creation date used for the `.pkgz` manifest `created` field (ISO-8601 UTC).

#### Image Key (EntryId `0x00000020`)

256-byte encrypted image key. Decrypting it (via RSA-2048 with the fake keyset) yields `ekpfs`, the PFS encryption key used to decrypt the inner PFS image.

#### General Digests (EntryId `0x00000080`)

Contains multiple SHA-256 digests:
- ContentDigest, GameDigest, HeaderDigest, SystemDigest, MajorParamDigest, ParamDigest
- Plus (if type > 0x100): PlaygoDigest, TrophyDigest, ManualDigest, KeymapDigest

---

### 1.8 PFS Image (Inner Filesystem)

The PKG contains a PFS (Package File System) image at `pfs_image_offset` with size `pfs_image_size`. For fake PKGs, this is XTS-encrypted using `ekpfs` (derived from the Image Key).

#### 1.8.1 PFS Superblock Header

The PFS header starts at offset 0 of the PFS image (after decryption). All fields are little-endian.

| Offset | Size | Type | Field | Meaning |
|--------|------|------|-------|---------|
| `0x00` | 8 | int64 LE | Version | PFS version (always 1) |
| `0x08` | 8 | int64 LE | Magic | `20130315` (March 15, 2013) |
| `0x10` | 8 | int64 LE | Id | Filesystem ID |
| `0x18` | 1 | byte | Fmode | |
| `0x19` | 1 | byte | Clean | |
| `0x1A` | 1 | byte | ReadOnly | |
| `0x1B` | 1 | byte | Rsv | Reserved |
| `0x1C` | 2 | uint16 LE | Mode | PfsMode flags |
| `0x1E` | 2 | uint16 LE | Unk1 | |
| `0x20` | 4 | uint32 LE | BlockSize | Filesystem block size (typically 0x10000 = 64 KiB) |
| `0x24` | 4 | uint32 LE | NBackup | |
| `0x28` | 8 | int64 LE | NBlock | |
| `0x30` | 8 | int64 LE | DinodeCount | Number of inodes |
| `0x38` | 8 | int64 LE | Ndblock | |
| `0x40` | 8 | int64 LE | DinodeBlockCount | Number of inode blocks |
| `0x48` | 8 | — | — | Zero (8 bytes) |
| `0x50` | 0x31C | — | InodeBlockSig | Signature inode (32-bit signed: 0x2C8 bytes; 64-bit signed: 0x310 bytes) |
| `0x36C` | 4 | int32 LE | UnknownIndex | Usually 1 |
| `0x370` | 16 | byte[16] | Seed | PFS seed (for XTS key derivation) |

#### 1.8.2 PfsMode Flags

| Bit | Name | Meaning |
|-----|------|---------|
| `0x1` | Signed | Signed PFS (block signatures present) |
| `0x2` | Is64Bit | 64-bit inodes |
| `0x4` | Encrypted | XTS-encrypted |
| `0x8` | UnknownFlagAlwaysSet | Always set |

#### 1.8.3 Inodes

Inodes describe files and directories. Three on-disk formats exist:

| Format | Size | Used When |
|--------|------|-----------|
| `DinodeD32` | 0xA8 (168) | Unsigned, 32-bit |
| `DinodeS32` | 0x2C8 (712) | Signed, 32-bit |
| `DinodeS64` | 0x310 (784) | Signed, 64-bit |

**Common inode fields** (all little-endian):

| Offset | Size | Type | Field |
|--------|------|------|-------|
| `0x00` | 2 | uint16 LE | Mode (InodeMode) |
| `0x02` | 2 | uint16 LE | Nlink |
| `0x04` | 4 | uint32 LE | Flags (InodeFlags) |
| `0x08` | 8 | int64 LE | Size (logical bytes) |
| `0x10` | 8 | int64 LE | SizeCompressed |
| `0x18` | 8 | int64 LE | Time1_sec |
| `0x20` | 8 | int64 LE | Time2_sec |
| `0x28` | 8 | int64 LE | Time3_sec |
| `0x30` | 8 | int64 LE | Time4_sec |
| `0x38` | 4 | uint32 LE | Time1_nsec |
| `0x3C` | 4 | uint32 LE | Time2_nsec |
| `0x40` | 4 | uint32 LE | Time3_nsec |
| `0x44` | 4 | uint32 LE | Time4_nsec |
| `0x48` | 4 | uint32 LE | Uid |
| `0x4C` | 4 | uint32 LE | Gid |
| `0x50` | 8 | uint64 LE | Unk1 |
| `0x58` | 8 | uint64 LE | Unk2 |
| `0x60` | 4 | uint32 LE | Blocks |

Then direct blocks (12 entries) and indirect blocks (5 entries). For signed formats, each block entry is preceded by a 32-byte signature.

**InodeMode** (permissions + file type):

| Bit | Name | Value |
|-----|------|-------|
| `0x0001` | o_read | Other read |
| `0x0002` | o_write | Other write |
| `0x0004` | o_execute | Other execute |
| `0x0008` | g_read | Group read |
| `0x0010` | g_write | Group write |
| `0x0020` | g_execute | Group execute |
| `0x0040` | u_read | User/owner read |
| `0x0080` | u_write | User/owner write |
| `0x0100` | u_execute | User/owner execute |
| `0x4000` | dir | Directory |
| `0x8000` | file | Regular file |

Default mode is `0x16D` (555 octal: r-xr-xr-x).

**InodeFlags**:

| Bit | Name |
|-----|------|
| `0x1` | compressed |
| `0x10` | readonly |
| `0x20000` | internal |
| (others are `unk1` through `unk15`) |

#### 1.8.4 Directory Entries (Dirents)

Directories are stored as blocks of `PfsDirent` structures. Each dirent is 8-byte aligned:

| Offset | Size | Type | Field |
|--------|------|------|-------|
| `0x00` | 4 | uint32 LE | InodeNumber |
| `0x04` | 4 | int32 LE | Type (DirentType) |
| `0x08` | 4 | int32 LE | NameLength |
| `0x0C` | 4 | int32 LE | EntSize (total entry size, padded to 8) |
| `0x10` | NameLength | char[] | Name (ASCII, not NUL-terminated within EntSize) |
| … | pad | byte[] | Zero padding to EntSize |

`EntSize = NameLength + 17`, rounded up to a multiple of 8.

**DirentType**:

| Value | Name | Meaning |
|-------|------|---------|
| `2` | File | Regular file |
| `3` | Directory | Subdirectory |
| `4` | Dot | `.` (self) |
| `5` | DotDot | `..` (parent) |

The PFS tree has a super-root containing `uroot`, which is the actual filesystem root. All user files live under `uroot/`.

---

### 1.9 PFSC — Per-File Compression (Inside PFS)

The inner PFS may use PFSC (PFS Compression) to compress individual 64 KiB blocks. The `PFSCReader` sits between the raw block reader and the file data:

- Files marked with the `compressed` inode flag have `Size != SizeCompressed`.
- Each 64 KiB block is independently deflate-compressed.
- A file whose blocks are already compressed by PFSC appears "raw" to the outer reader; recompressing it with xz/zstd yields little gain and is explicitly avoided by the `.pkgz` analyzer.

---

## 2. `.pkgz` — Custom Lossless Container

`.pkgz` is a **lossless, self-describing container** produced by FpkgZ. It holds the logical contents of a finished merged fake PKG: the inner PFS files, PKG body entries, and metadata. It is **not** a PKG and cannot be installed by the console's standard installer — a dedicated reader must consume it.

**Notable design decision:** compression codec is chosen **per file from pure data statistics**, never from file names or extensions. Already-compressed/encrypted data (FSB5, PNG, DDS, high-entropy ciphertext) is detected and stored raw rather than pointlessly recompressed.

---

### 2.1 High-Level Layout

```
[header 128 bytes][blob 0][blob 1]...[blob N-1][JSON manifest]
```

All multi-byte integers are **little-endian**. No per-blob framing exists between blobs; the manifest's `blobs[]` array gives each blob's offset and size.

---

### 2.2 Header (128 bytes, offset 0x00)

| Offset | Size | Type | Field | Meaning |
|--------|------|------|-------|---------|
| `0x00` | 4 | char[4] | Magic | `"PKGZ"` |
| `0x04` | 2 | uint16 LE | Version | Format version (`1` or `2`) |
| `0x06` | 2 | uint16 LE | HeaderSize | `128` |
| `0x08` | 8 | uint64 LE | ManifestOffset | Absolute offset of JSON manifest |
| `0x10` | 8 | uint64 LE | ManifestLength | Manifest size in bytes |
| `0x18` | 8 | uint64 LE | DataOffset | Start of blob data (`128`) |
| `0x20` | 8 | uint64 LE | TotalSize | Total `.pkgz` file size |
| `0x28` | 40 | char[40] | ContentId | PS4 Content ID, ASCII, NUL-padded |
| `0x50` | 2 | uint16 LE | Flags | Reserved (`0`) |
| `0x52` | 46 | byte[46] | Reserved | Zero |

- **Version 1**: standard layout, all blobs contiguous.
- **Version 2**: at least one blob uses the chunked layout (see section 2.7). Mixed: chunked and non-chunked blobs can coexist in a v2 file.

From `DataOffset` onward are the compressed/raw blobs concatenated. The JSON manifest starts at `ManifestOffset` and runs for `ManifestLength` bytes. Nothing follows the manifest.

---

### 2.3 Manifest (UTF-8 JSON)

The manifest is self-describing. Numeric fields are JSON numbers; binary fields are base64 strings; hashes are lowercase hex.

#### Top-level manifest fields

| Field | Type | Meaning |
|-------|------|---------|
| `format` | string | `"pkgz"` |
| `version` | int | `1` or `2` |
| `contentId` | string | Full content ID (e.g. `EP3316-CUSA11826_00-STICKFIGHTGAME00`) |
| `category` | string | From merged `param.sfo` `CATEGORY` |
| `appVer` | string | From merged `param.sfo` `APP_VER` |
| `passcode` | string | Fake passcode used to derive `ekpfs` (32 chars, `"000…0"`) |
| `pfsFlags` | ulong | Outer PFS flags from the PKG header |
| `pfsSeed` | base64 (16 B) | Inner PFS seed |
| `ekpfs` | base64 (32 B) | Decrypted PFS key |
| `pfsBlockSize` | uint | PFS block size (65536) |
| `pfscSectorSize` | uint | PFSC sector size (65536) |
| `created` | string | ISO-8601 UTC creation date from `pubtoolinfo.dat`, may be empty |
| `sources` | array | Input PKG path/size/contentId (provenance only) |
| `entries` | array | PKG body entries (see 2.4) |
| `directories` | array | PFS directory inodes (see 2.5) |
| `files` | array | PFS file inodes + blob index (see 2.5) |
| `blobs` | array | Per-blob codec/offset/size/hash (see 2.6) |
| `stats` | object | Codec counts and byte totals (informational) |

#### 2.4 `entries[]` — PKG Body Entries

```json
{ "name": "param.sfo", "metaId": 6, "size": 1704, "encrypted": false, "blob": 2 }
```

| Field | Type | Meaning |
|-------|------|---------|
| `name` | string | Entry name (e.g. `param.sfo`, `license.dat`) |
| `metaId` | uint | Entry's key/meta index |
| `size` | int | Logical size in bytes (exact) |
| `encrypted` | bool | Whether the original PKG entry was encrypted with the fake passcode |
| `blob` | int | Index into `blobs[]` |

The blob contains **decrypted** bytes of exactly `size` bytes. A reader that rebuilds a PKG must re-encrypt flagged entries using `contentId`, `passcode`, and the original `metaId`. A direct reader can ignore this flag.

Generated entries (PlayGo, etc.) are excluded from the manifest.

#### 2.5 `files[]` / `directories[]` — PFS Tree

Each node carries:
- `path` — forward slashes, relative to the inner PFS root (under `uroot/`)
- `ino` — inode number
- `mode` — InodeMode (permissions + type)
- `nlink` — link count
- `flags` — InodeFlags
- `uid` / `gid` — owner
- `blocks` — block count
- `times` — 4 × Unix seconds (Time1..Time4_sec)
- `timesNsec` — 4 × nanosecond components

**Files** additionally have:
- `size` — logical size (always equals `blobs[blob].rawSize`)
- `blob` — index into `blobs[]` (≥ 0)

**Directories** have `blob: -1`.

`sce_discmap_patch.plt` is intentionally absent — the merge engine omits it, and the container mirrors that.

#### 2.6 `blobs[]` — Per-Block Data Descriptors

```json
{ "codec": "xz", "rawSize": 32117645, "packedSize": 6424184,
  "offset": 128, "sha256": "...", "rawSha256": "..." }
```

| Field | Type | Meaning |
|-------|------|---------|
| `codec` | string | `"store"` / `"xz"` / `"zstd"` |
| `rawSize` | int | Exact logical byte count (authoritative) |
| `packedSize` | int | Stored byte count on disk |
| `offset` | int | Absolute offset from start of `.pkgz` file |
| `sha256` | string (hex) | SHA-256 of the **packed** bytes as stored |
| `rawSha256` | string (hex) | SHA-256 of the **decompressed** bytes (equals `sha256` for `store`) |

**Codec IDs:**

| Id | Payload | Decompress with |
|----|---------|-----------------|
| `store` | Raw bytes, `rawSize == packedSize` | Copy verbatim |
| `xz` | Standard `.xz` stream (LZMA2) | Any xz reader, or `LzmaNet.XzCompressor.Decompress(bytes)` |
| `zstd` | Standard zstd frame | `ZstdSharp.Decompressor.Unwrap(bytes)` |

> **Important for zstd readers:** do not pass `rawSize` as a maximum-output hint. ZstdSharp's `Unwrap(span, maxDecompressedSize)` compares the limit against the frame's block-rounded *declared* content size, which is larger than the real size for non-block-aligned blobs. Call `Unwrap(span)` and compare the returned length to `rawSize` yourself.

#### 2.7 Chunked Blobs (Format Version 2)

Blobs of 1 GiB or more (always), or ≥ 128 MiB when `--pkgz-chunked` / `PKGZ_CHUNKED=1` is set, may be written in a chunked layout:

| Field | Type | Meaning |
|-------|------|---------|
| `chunkSize` | int | Raw bytes per chunk (64 MiB default; last chunk may be shorter) |
| `chunks` | array[int] | Packed byte length of every chunk, in order |

Chunk *i* starts at `offset + sum(chunks[0..i-1])`. Each chunk is an independent codec stream (`zstd` or `xz`). A chunk whose packed length equals its raw length is stored raw and copied, not decompressed. `packedSize` is the sum of `chunks`; `sha256` covers concatenated packed bytes; `rawSha256` covers reassembled raw data. `store` blobs never use chunks.

---

### 2.8 Reader Algorithm

1. Read and validate the 128-byte header: magic `"PKGZ"`, version ≤ known, `dataOffset`, `manifestOffset`, `manifestLength`, `totalSize`.
2. Parse the UTF-8 JSON manifest.
3. For each node in `files[]`: locate `blobs[node.blob]`, read `packedSize` bytes at `blob.offset`, verify `sha256`, decode per `codec`, verify decoded length equals `rawSize` and `rawSha256` matches.
4. For each `entries[]` item: same process; these are PKG body entries.
5. Materialize the directory tree from `directories[]`, applying inode metadata if the target filesystem supports it.
6. Hand byte-exact files to the installer / virtual filesystem. No PKG reconstruction is needed for a direct reader.

If a reader wants to rebuild a legacy PKG, it can use `pfsSeed`, `ekpfs`, `pfsFlags`, inode metadata, body entries (re-encrypting flagged ones), and `sources` as provenance — but that path is out of scope for FpkgZ itself.

---

### 2.9 Codec Selection (Analyzer)

The analyzer decides **purely from sampled bytes**, never from file names or extensions:

1. Blobs under 4 KiB → `store` (frame overhead dominates).
2. Sample four 128 KiB windows (head, ⅓, ⅔, tail), up to 512 KiB total.
3. Compute Shannon entropy and zero-byte fraction.
4. If `entropy > 7.55` **and** `zeroFraction < 0.02` → `store` (catches FSB5, PNG, DDS, AT9, TRP, and genuinely random ciphertext).
5. Otherwise compress the sample with xz preset 1 and zstd level 3. If the better ratio is `> 0.93` → `store` (not worth it).
6. Choose `xz` only when its probe is at least 8% better than zstd's (and size ≤ 128 MiB); otherwise `zstd`.
7. Compress the full blob once. If the result is not at least 2% smaller than raw → fall back to `store`.

**Measured on the test title** (merged v1.00 + v1.01):

| | Count | |
|---|-------|---|
| Blobs | 466 | xz 324, zstd 116, stored 26 |
| Bytes in | 330,999,661 | |
| Bytes out | 86,900,119 | (26.3% of input) |
| Final `.pkgz` | 87,102,558 B | vs. legacy merged PKG 149,618,688 B (**41.8% smaller**) |

---

### 2.10 `stats` Object

| Field | Type | Meaning |
|-------|------|---------|
| `blobs` | int | Total blob count |
| `stored` | int | Blobs stored raw (`store`) |
| `xz` | int | Blobs compressed with xz |
| `zstd` | int | Blobs compressed with zstd |
| `bytesIn` | int | Total raw input bytes |
| `bytesOut` | int | Total packed output bytes |
| `skippedBytes` | int | Bytes skipped (stored raw) |

---

### 2.11 Robustness Notes

- Every blob carries a packed SHA-256; `--verify-pkgz` additionally inflates every blob and checks raw SHA-256 and exact decoded size.
- Version 1 has no checksum over the manifest itself; blob hashes and the header's total size catch truncation. Future versions can add a manifest signature without breaking v1 readers (which should ignore unknown trailing bytes after the manifest if the header version is greater).
- On creation failure, the temporary `.pkgz.partial` and intermediate `.pkg` are deleted. On success, the temporary `.pkg` is deleted before reporting completion.
- A blob whose source PFS reports `size != compressed_size` (per-file PFSC compression mismatch) is rejected rather than silently misread.

---

## 3. Comparison Summary

| Aspect | Sony `.pkg` | `.pkgz` |
|--------|-------------|---------|
| Purpose | Console-installable package | Lossless compressed archive for merged fake PKGs |
| Encryption | AES-CBC-CFB per entry + XTS PFS | None (data stored compressed or raw) |
| Signature | RSA header signature | None |
| Endianness | Big-endian (tables), little-endian (PFS) | Little-endian throughout |
| Container | Header + entries + body + PFS image | Header + blobs + JSON manifest |
| Compression | PFSC per 64 KiB block (inside PFS) | Per-file xz / zstd / store |
| Codec choice | Fixed (PFSC deflate) | Data-driven per file |
| Installable on PS4 | Yes | No — needs dedicated reader |
| Self-describing | Partially (SFO, entry table) | Fully (JSON manifest) |
| Extensible | No | Yes (version field, v2 chunked) |

---

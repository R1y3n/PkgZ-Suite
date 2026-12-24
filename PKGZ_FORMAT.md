# `.pkgz` format v1 — external reader spec

`.pkgz` is a lossless, self-describing container produced by FpkgZ. It holds the **logical contents** of a finished merged fake PKG: the inner PFS files, the PKG body entries, and the metadata needed to rebuild a PS4-compatible layout. It is **not** a PKG and cannot be installed by the console's standard installer. A dedicated reader must consume it and present the files directly.

All multi-byte integers are little-endian. The format is versioned; v1 is described here.

## 1. File layout

```
0x00  4  magic "PKGZ"
0x04  2  format version = 1
0x06  2  header size = 128
0x08  8  manifest offset
0x10  8  manifest length (bytes)
0x18  8  data offset = 128
0x20  8  total file size
0x28  40 content ID, ASCII, NUL padded (40 bytes because PS4 content IDs are 36 chars)
0x50  2  flags (reserved, 0)
0x52  46 reserved, zero
```

From `dataOffset` onward are the compressed/raw blobs, concatenated with **no per-blob framing**. The JSON manifest starts at `manifestOffset` and runs for `manifestLength` bytes. Nothing follows the manifest.

```
[header 128 B][blob 0][blob 1]...[blob N-1][JSON manifest]
```

## 2. Manifest

UTF-8 JSON, no indentation. Numeric fields are JSON numbers; binary fields are base64 strings; hashes are lowercase hex.

| Field | Type | Meaning |
|---|---|---|
| `format` | string | `"pkgz"` |
| `version` | int | `1` |
| `contentId` | string | Full content ID, e.g. `EP3316-CUSA11826_00-STICKFIGHTGAME00` |
| `category` / `appVer` | string | From the merged `param.sfo` (`CATEGORY`, `APP_VER`) |
| `passcode` | string | Fake passcode used to derive `ekpfs` (`000…0`, 32 chars) |
| `pfsFlags` | ulong | Outer PFS flags from the PKG header |
| `pfsSeed` | base64 (16 B) | Inner PFS seed |
| `ekpfs` | base64 (32 B) | Decrypted PFS key |
| `pfsBlockSize` / `pfscSectorSize` | uint | Both 65536 in current output |
| `created` | string | ISO-8601 UTC creation date from `PUBTOOLINFO`, may be empty |
| `sources` | array | Input PKG path, size and content ID, for provenance only |
| `entries` | array | PKG body entries (see below) |
| `directories` / `files` | array | Inner PFS tree with inode metadata (see below) |
| `blobs` | array | Offset/codec/size/hash for every blob |
| `stats` | object | Codec counts and byte totals, informational |

### 2.1 `blobs[]`

```json
{ "codec": "xz", "rawSize": 32117645, "packedSize": 6424184,
  "offset": 128, "sha256": "...", "rawSha256": "..." }
```

- `offset` is absolute from the start of the `.pkgz` file.
- `sha256` covers the **packed** bytes exactly as stored.
- `rawSha256` covers the **decompressed** bytes. For `store` blobs it equals `sha256`.
- `rawSize` is the exact number of logical bytes. It is authoritative; decompressors must return exactly this many bytes.

Codec ids:

| Id | Payload | Decompress with |
|---|---|---|
| `store` | Raw bytes, `rawSize == packedSize` | Copy verbatim |
| `xz` | Standard `.xz` stream (LZMA2) | Any xz reader, or `LzmaNet.XzCompressor.Decompress(bytes)` |
| `zstd` | Standard zstd frame | `ZstdSharp.Decompressor.Unwrap(bytes)` |

**Important for zstd readers:** do not pass `rawSize` as a maximum-output hint when using ZstdSharp. Its `Unwrap(span, maxDecompressedSize)` compares the limit against the frame's *declared*, block-rounded content size, which is larger than the real size for non-block-aligned blobs. Call `Unwrap(span)` and compare the returned length to `rawSize` yourself.

### 2.2 `files[]` / `directories[]`

Each node carries a `path` (forward slashes, relative to the inner PFS root), an inode number `ino`, and full on-disk metadata: `mode`, `nlink`, `flags`, `uid`, `gid`, `blocks`, `times` (4 × Unix seconds) and `timesNsec`. Files additionally have `size` and a `blob` index; directories have `blob: -1`.

`files[].size` is the logical size and always equals `blobs[blob].rawSize`.

`sce_discmap_patch.plt` is intentionally absent — the merge engine omits it, and the container mirrors that.

### 2.3 `entries[]` (PKG body entries)

```json
{ "name": "param.sfo", "metaId": 6, "size": 1704, "encrypted": false, "blob": 2 }
```

These are the `sce_sys/*` and other PKG body entries. The blob contains **decrypted** bytes of exactly `size` bytes. `encrypted: true` means the original PKG entry was encrypted with the fake passcode; a reader that rebuilds a PKG must re-encrypt using `contentId`, `passcode` and the original `metaId`. A reader that installs files directly can ignore this flag.

Generated entries (PlayGo, etc.) are excluded, exactly as in the merge engine.

## 3. Reader algorithm

1. Read and validate the 128-byte header: magic, version ≤ 1, `dataOffset`, `manifestOffset`, `manifestLength`, `total file size`.
2. Parse the JSON manifest.
3. For each node in `files[]`, locate `blobs[node.blob]`, read `packedSize` bytes at `blob.offset`, verify `sha256`, decode according to `codec`, and verify the decoded length equals `rawSize` and `rawSha256` matches.
4. For each `entries[]` item, do the same; these are the PKG body entries.
5. Materialize the directory tree from `directories[]`, applying inode metadata if the target filesystem supports it.
6. Hand the byte-exact files to the installer / virtual filesystem. No PKG reconstruction is needed for a direct reader.

If a reader wants to rebuild a legacy PKG, it can use `pfsSeed`, `ekpfs`, `pfsFlags`, the inode metadata, the body entries (re-encrypting flagged ones), and the `sources` list as provenance — but that path is **out of scope** for FpkgZ itself.

## 4. Why the blobs are shaped this way

The analyzer (`PkgMerge/Pkgz/PkgzAnalyzer.cs`) decides purely from sampled bytes, never from file names or extensions:

- blobs under 4 KiB are stored;
- four 128 KiB windows (head, ⅓, ⅔, tail) are sampled for Shannon entropy and zero density;
- high entropy + few zeros → already compressed/encrypted → `store`;
- otherwise cheap xz-1 and zstd-3 probes decide the codec, with a reject threshold if neither gains at least 7%;
- the full blob is compressed once and falls back to `store` if the gain is under 2%.

Measured on the test title (merged v1.00 + v1.01):

```
466 blobs:  xz 324, zstd 116, stored 26
bytes in:   330,999,661   bytes out: 86,900,119   (26.3%)
final file: 87,102,558 bytes  vs. legacy merged PKG 149,618,688 bytes (41.8% smaller)
```

Encountered during validation:

- `sce_discmap.plt` — 99.7% zeros — xz; `eboot.bin` and PRX blobs — structured, despite the PRX magic — xz;
- FSB5 `.resource`, PNG and other already-compressed assets — `store`;
- all 466 blobs round-trip, and file bytes match the source PKGs exactly (238 files vs v1.00 and 215 files vs v1.01, with only intentional patch overrides differing).

## 5. Robustness notes

- A blob with `size != compressed_size` in the source PFS (per-file PFSC compression) is rejected rather than silently misread.
- During creation, the temporary merged `.pkg` and `.pkgz.partial` are deleted on failure; a successful run deletes the temporary `.pkg` before reporting completion.
- `--verify-pkgz <file>` in the CLI tool re-checks every blob's packed and raw SHA-256 and exact decoded size.
- Version 1 has no checksum over the manifest itself; blob hashes and the header's total size catch truncation. Future versions can add a manifest signature without breaking v1 readers, which should ignore unknown trailing bytes after the manifest if the header version is greater.

## Chunked blobs (format version 2, optional)

Blobs of 1 GiB or more (always), or of 128 MiB or more when the writer is run with `--pkgz-chunked` / `PKGZ_CHUNKED=1`, may be written
in a chunked layout so they can be compressed, verified and extracted on all cores and without holding the whole blob in memory.
A file that contains at least one chunked blob has `version = 2` in both the 128-byte header (offset 0x04) and the manifest. A file with
no chunked blob is written exactly as version 1, so existing readers keep working for those files. A reader must reject a version it does not know.

A chunked blob has two extra manifest fields:

* `chunkSize` - raw bytes per chunk (64 MiB by default; the last chunk may be shorter).
* `chunks` - array with the *packed* byte length of every chunk, in order. Chunk *i* starts at `offset + sum(chunks[0..i-1])`.

Each chunk is an independent stream of the blob's `codec` (`zstd` or `xz`). A chunk whose packed length equals its raw length
(`min(chunkSize, rawSize - i*chunkSize)`) is stored raw and must be copied, not decompressed (the writer never emits a compressed chunk
that is exactly as long as its raw data). `packedSize` is the sum of `chunks`; `sha256` covers the concatenated packed bytes; `rawSha256`
covers the reassembled raw data. Stored (`store`) blobs never use chunks, whatever their size.

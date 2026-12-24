# Step 2 research: `.pkgz` compression format

**Status:** research complete, implementation done and validated on the sample corpus. Nothing here is committed or pushed. See `PKGZ_FORMAT.md` for the reader-facing spec.

## 1. Test corpus

| File | Size |
|---|---:|
| `[SuperPSX]-Stick.Fight.The.Game_CUSA11826_v1.00_[5.05]-PS4.pkg` | 151,453,696 B (144.4 MiB) |
| `[SuperPSX]-Stick.Fight.The.Game_CUSA11826_v1.01_[5.05]-PS4.pkg` | 57,999,360 B (55.3 MiB) |
| `output/EP3316-CUSA11826_00-STICKFIGHTGAME00.pkg` | 149,618,688 B (142.7 MiB) — current merged output |

All three are the same title (`EP3316-CUSA11826_00-STICKFIGHTGAME00`). The merged PKG is the correct baseline: it already contains the base payload overlaid by the patch, with the patch's `param.sfo` rewritten to app form.

## 2. What is actually inside

Measured with a throwaway lab tool (`tools/PkgzLab`, uncommitted) that opens the PKG exactly like the merge engine: passcode `000…0` → `ekpfs` → outer XTS PFS → `pfs_image.dat` → `PFSCReader` → inner `PfsReader`.

### Merged package inner PFS

- 451 files, 309.7 MiB logical
- PFSC stores 134.7 MiB (43.5% of logical)
- **0 zero sectors**
- 1,668 sectors raw (104.2 MiB) + 3,618 sectors deflated (30.5 MiB)

The 30 files with raw sectors are *not* one uniform class, but they split cleanly by statistics:

| Content | Logical | Shannon entropy | Zero bytes | xz -6 | Verdict |
|---|---:|---:|---:|---:|---|
| `Media/Modules/MonoAssembliesPS4.prx` | 30.6 MiB | 5.85 | 19.8% | 17.5% | structured → compress |
| `eboot.bin` | 20.8 MiB | 6.36 | 15.8% | 31.2% | structured → compress |
| `Media/sharedassets1.resource` (FSB5) | 28.0 MiB | 7.92 | 2.8% | 99.0% | already compressed → **store** |
| `sce_discmap.plt` | 3.1 MiB | 0.04 | 99.7% | 0.3% | sparse → compress hard |
| `PS4SessionImage.png` | 0.1 MiB | ~7.9 | low | 97.0% | already compressed → **store** |

The PRX/eboot blobs carry a real PS4 PRX header (`4F153D1D`) but are *not* high-entropy ciphertext in these samples. They are highly structured. Because the transform is **lossless**, compressing them cannot break the game: the reader restores the exact bytes the console would have read. Truly random encrypted blobs (entropy ≈ 8, no zero runs) get rejected by the same statistical test and are stored verbatim.

### Already-deflated Unity data

PFSC already deflates the `.assets`/`.resS` files per 64 KiB block. Cross-block redundancy is left on the table:

| File | Logical | PFSC stored | xz -6 | zstd -19 |
|---|---:|---:|---:|---:|
| `Media/sharedassets1.assets.resS` | 109.8 MiB | ~18 MiB | **5.2 MiB** | 5.8 MiB |
| `Media/sharedassets1.assets` | 7.6 MiB | ~2.6 MiB | 0.56 MiB | 0.63 MiB |

### Whole-image potential (per-file one-shot, not per-block)

| Group | PFSC stored | xz | zstd |
|---|---:|---:|---:|
| 30 raw-sector files | 107.8 MiB | 57.1 MiB (53.0%) | 60.9 MiB (56.5%) |
| 421 deflated files | 30.0 MiB | 20.6 MiB (68.7%) | 25.2 MiB (84.1%) |
| **All 451 inner files** | **137.8 MiB** | **77.7 MiB (56.4%)** | **86.1 MiB (62.5%)** |

So a smart per-file transform takes the 142.7 MiB merged PKG to roughly **80–90 MiB**, i.e. 40–45% smaller, with the bulk of the win coming from data that PFSC stored raw. Recompressing already-compressed FSB5/PNG/DDS data is pointless and is explicitly rejected by the analyzer.

## 3. Decisions

1. **Output is `.pkgz`, not `.pkg`.** The FpkgZ app only produces the compressed container. No restore-to-PKG and no virtual mount in this app; a separate dedicated reader will consume `.pkgz` directly on the PS4.
2. **Codec is stored per file.** Three codec ids: `store`, `xz` (LZMA2 via pure-managed `Lzma.Net`, xz container), `zstd` (`ZstdSharp.Port`). No native DLLs, so the single-file Windows/Linux releases keep working.
3. **Decision by data, never by extension.** A fast sample-based probe (entropy, zero density, cheap level-1 compressibility trials) decides whether a blob is worth a full compression pass and which codec wins. Already-compressed blobs are never fully recompressed.
4. **Manifest-based container.** Self-describing: header + JSON manifest + concatenated blobs. The manifest carries every ingredient an external reader needs (paths, sizes, modes/uid/gid/times/inodes, body entries, PKG metadata, per-blob codec/offset/size/hash).
5. **Transform after merge.** The existing merge engine stays authoritative for base+update overlay, `param.sfo` rewriting, PlayGo and body entries. With `--pkgz`, it writes a temporary merged `.pkg`, then `PkgzWriter` turns that into `.pkgz` and deletes the temporary file. One UI, two output modes.

## 4. Container layout (v1)

All integers little-endian.

```
0x00  4  magic "PKGZ"
0x04  2  format version = 1
0x06  2  header size = 128
0x08  8  manifest offset
0x10  8  manifest length
0x18  8  data offset = 128
0x20  8  total file size
0x28  40 content id, ASCII, NUL padded (36-char PS4 IDs need 40, not 32)
0x50  2  flags (reserved, 0)
0x52  46 reserved (zero)
```

Blobs are concatenated from `dataOffset` onward with no per-blob framing. The manifest's `blobs[]` gives each blob's `offset`, `packedSize`, `rawSize`, `codec` and SHA-256 (of packed bytes). Manifest is UTF-8 JSON appended after the last blob.

Manifest shape:

```json
{
  "format": "pkgz", "version": 1,
  "contentId": "EP3316-CUSA11826_00-STICKFIGHTGAME00",
  "category": "gd", "appVer": "01.00",
  "passcode": "000...", "pfsFlags": 0,
  "pfsSeed": "<base64>", "ekpfs": "<base64>",
  "pfsBlockSize": 65536, "pfscSectorSize": 65536,
  "created": "2019-...Z",
  "sources": [ { "path": "...", "size": 0, "contentId": "..." } ],
  "entries": [ { "name": "param.sfo", "metaId": 0, "size": 0, "encrypted": false, "blob": 0 } ],
  "directories": [ { "path": "...", "ino": 0, "mode": 0, "uid": 0, "gid": 0, "times": [0,0,0,0] } ],
  "files": [ { "path": "...", "size": 0, "ino": 0, "mode": 0, "uid": 0, "gid": 0, "times": [0,0,0,0], "blob": 7 } ],
  "blobs": [ { "codec": "xz|zstd|store", "rawSize": 0, "packedSize": 0, "offset": 0, "sha256": "<hex>" } ],
  "stats": { "files": 0, "stored": 0, "xz": 0, "zstd": 0, "bytesIn": 0, "bytesOut": 0 }
}
```

Codec payloads:
- `store` — exact raw bytes.
- `xz` — standard `.xz` stream (`XzCompressStream` / `XzDecompressStream`).
- `zstd` — standard zstd frame (`ZstdSharp` compressor / decompressor).

## 5. Analyzer (fast path)

For each blob:

1. If `size < 4096`, use `store` (frame overhead would dominate).
2. Read at most 512 KiB as four 128 KiB windows (head, ⅓, ⅔, tail).
3. Compute Shannon entropy and zero-byte fraction.
4. If `entropy > 7.55` **and** `zeroFraction < 0.02`, reject → `store`. This catches FSB5, PNG, DDS, AT9, TRP and genuinely random ciphertext without looking at names or magic.
5. Otherwise compress the sample with xz preset 1 and zstd level 3 (cheap). If the better ratio is `> 0.93`, reject → `store`.
6. Choose `xz` only when its probe is at least 8% better than zstd's (and size ≤ 128 MiB); otherwise `zstd`.
7. Compress the full blob once. If the result is not at least 2% smaller than raw, fall back to `store`.

Thresholds are constants in one place (`PkgzAnalyzer`) so they can be tuned after more corpus data.

## 6. Edge cases / safeguards

- Files where `size != compressed_size` (per-file PFSC compression) are already rejected by the merge engine; the writer carries the same guard.
- `sce_discmap_patch.plt` is omitted exactly as the current merge engine does.
- `sce_sys/*` body entries are stored **decrypted** (encrypted ones use `Entry.Decrypt` with the fake passcode), with an `encrypted` flag so a reader that rebuilds a PKG can re-encrypt them.
- Every blob carries a packed SHA-256; `--verify` additionally inflates every blob and checks the raw hash.
- On any failure, partial `.pkgz` and temporary `.pkg` are deleted.
- Free-space preflight estimates `.pkgz` at 56% of the legacy estimate (measured), and the temporary merged PKG is deleted before the job reports completion.
- Cancellation still kills the process; temp/output cleanup runs in a `finally`.

## 7. Integration points

- `PkgMerge-GUI-src/PkgMerge/Program.cs` — `--pkgz` flag, temp build, writer call, terminal `finished` event.
- `PkgMerge-GUI-src/PkgMerge/Pkgz/` — new `PkgzWriter`, `PkgzAnalyzer`, `PkgzFormat`, `PackageSource`.
- `PkgMerge-GUI-src/LibOrbisPkg/PFS/PfsReader.cs` — small public inode-info accessor used by the manifest.
- `PkgMergeGui/Services/MergeJob.cs` and `Program.cs` — pass `format`, handle `finished`.
- `PkgMergeGui/wwwroot/app.js` — output-format toggle, updated result screen and preflight labels.
- `PKGZ_FORMAT.md` — external reader implementation spec.

## 8. Validation (done)

1. `dotnet build` — both `PkgMerge` and `PkgMergeGui` succeed; release scripts unchanged.
2. `--pkgz --progress --verify full` on base+update → `EP3316-CUSA11826_00-STICKFIGHTGAME00.pkgz`, **87,102,558 B (83.1 MiB)** vs. legacy merged PKG **149,618,688 B (142.7 MiB)** — **41.8% smaller**. Analyzer: `xz 324, zstd 116, stored 26` over 466 blobs; 330,999,661 B in → 86,900,119 B out.
3. All 466 blobs round-trip; standalone `--verify-pkgz <file>` reports `PKGZ VERIFY PASSED`.
4. Legacy `--dry-run` still reports `142.7 MiB (.pkg)`; the GUI `/api/preflight` with `format: "pkgz"` reports `83.8 MB` and passes its free-space check.
5. Blob bytes compared against logical files extracted from both source PKGs: **238 exact vs v1.00**, **215 exact / 0 mismatches vs v1.01** — the only v1.01 file absent is `sce_discmap_patch.plt`, intentionally omitted by the merge engine. `eboot.bin`, FSB5 `.resource`, PNG, `sce_discmap.plt` and `.assets.resS` all match byte-for-byte.
6. GUI served the updated `app.js`/`styles.css` and accepted the new `format` field end-to-end in `--selftest` mode.

One bug found and fixed during validation: ZstdSharp's `Unwrap(span, maxDecompressedSize)` compares the limit against the frame's block-rounded *declared* size, so passing the exact `rawSize` rejects any non-block-aligned blob. Decompression now calls `Unwrap(span)` and checks the real length separately.

## 9. Explicitly out of scope

- Restoring `.pkgz` back to `.pkg` in this app.
- Virtual mounting or direct PS4 installation in this app.
- Changing the released v1.0.9 behavior or pushing any of this work.

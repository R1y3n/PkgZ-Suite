<p align="center">
  <img src="assets/logo.png" width="200" height="200" alt="FPKGZ - PS4 dev by R1y3n" width="100%">
</p>

<p align="center">
  <img alt="version" src="https://img.shields.io/badge/version-1.0.0-7C3AED?style=flat-square&labelColor=0B1020">
  <img alt=".NET 8" src="https://img.shields.io/badge/.NET-8-512BD4?style=flat-square&labelColor=0B1020">
  <img alt="platforms" src="https://img.shields.io/badge/platform-Windows%20%7C%20Linux-0EA5E9?style=flat-square&labelColor=0B1020">
  <img alt="license" src="https://img.shields.io/badge/license-AGPL--3.0-22C55E?style=flat-square&labelColor=0B1020">
<!--  <img alt="visibility" src="https://img.shields.io/badge/repository-private-EF4444?style=flat-square&labelColor=0B1020">-->
  <img alt="visibility" src="https://img.shields.io/badge/repository-private-EF4444?style=flat-square&labelColor=0B1020">
</p>

<p align="center">
  <b>Merge a PS4 base game <code>.pkg</code> and its update <code>.pkg</code> into one installable package.</b><br>
  <sub>Base and update are streamed straight into the output. No full extraction, no duplicate copies, no staging folder.</sub>
</p>

---

## Roadmap

| Step | Milestone | What it means | Status |
|:----:|:----------|:--------------|:------:|
| **01** | **Fast FPKG merger** | Stream-merge a base + update into a single valid package with near-zero extra disk use. | ![DONE](https://img.shields.io/badge/DONE-22C55E?style=flat-square&labelColor=0B1020) |
| **02** | **Cold-archive compression** | A stronger compression stage for long-term storage without changing the installed result. | ![NEXT](https://img.shields.io/badge/NEXT-F59E0B?style=flat-square&labelColor=0B1020) |
| **03** | **Fast sender & installer** | Send and install directly to the device and the PS4, cutting the copy-to-USB round trip. | ![PLANNED](https://img.shields.io/badge/PLANNED-38BDF8?style=flat-square&labelColor=0B1020) |
| **04** | **CONFIDENTIAL** | ██████████████████████████ | ![LOCKED](https://img.shields.io/badge/LOCKED-EF4444?style=flat-square&labelColor=0B1020) |

> [!NOTE]
> Step 01 is complete and is what this repository ships today. Later milestones are being built on top of the same merge engine.

## Use it

1. Download `PkgMergeGui-win-x64.zip` or `PkgMergeGui-linux-x64.zip` from **Releases**.
2. Unpack it and run `PkgMergeGui` / `PkgMergeGui.exe`.
3. Pick the base `.pkg`, the update `.pkg`, and an output folder. Press **Start**.

The merged package is written directly to the output folder. Close the window at any time; an active merge is allowed to finish first.

## How it works

| | |
|:--|:--|
| **Read** | Both packages are opened read-only and memory-mapped. |
| **Merge** | The update overlays the base files; unchanged files are transplanted rather than re-encoded. |
| **Write** | A new package is built and signed in one pass. |
| **Space** | Only the final package is written; no extracted tree and no intermediate copy. |

## Build from source

```sh
cd PkgMerge-GUI-src
dotnet build PkgMergeGui/PkgMergeGui.csproj -c Release -o dist
```

<details>
<summary>Self-contained release scripts</summary>

```sh
./devbuild.sh        # Linux x64   → PkgMergeGui-linux-x64.zip
./devbuild-win.sh    # Windows x64 → PkgMergeGui-win-x64.zip
```

Builds are ordinary .NET publishes: no trimming, symbol stripping, obfuscation, or anti-debug steps.
See [`PkgMerge-GUI-src/BUILD.md`](PkgMerge-GUI-src/BUILD.md) for details.

</details>

## Layout

```text
PkgMerge-GUI-src/
├── PkgMergeGui/    GUI, local HTTP server, updater, settings
├── PkgMerge/       merge engine
└── LibOrbisPkg/    PKG / PFS / SFO library
```

## License

[GNU AGPL-3.0](LICENSE) · © R1y3n

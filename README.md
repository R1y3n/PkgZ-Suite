<p align="center">
  <img src="assets/logo.png" width="200" height="200" alt="FPKGZ - PS4 dev by R1y3n" width="100%">
</p>

<p align="center">
  <img alt="version" src="https://img.shields.io/badge/version-1.0.10-7C3AED?style=flat-square&labelColor=0B1020">
  <img alt=".NET 8" src="https://img.shields.io/badge/.NET-8-512BD4?style=flat-square&labelColor=0B1020">
  <img alt="platforms" src="https://img.shields.io/badge/platform-Windows%20%7C%20Linux-0EA5E9?style=flat-square&labelColor=0B1020">
  <img alt="license" src="https://img.shields.io/badge/license-AGPL--3.0-22C55E?style=flat-square&labelColor=0B1020">
  <img alt="visibility" src="https://img.shields.io/badge/repository-public-22C55E?style=flat-square&labelColor=0B1020">
</p>

<p align="center">
  <b>Combine a PS4 game and its update into one smaller file.</b><br>
  <sub>Pick the base package and the update, press Start, and get a single .pkgz file that is much smaller than the original package.</sub>
</p>

---

## What it does

This tool takes a PS4 base game package and its update package and merges them into one compressed file called a `.pkgz`. The result contains everything from both packages, with the update applied on top of the base game, but takes up less space on your drive.

You can choose between two output types:

- **Standard `.pkg`** — a regular installable package, same size as a normal merged package.
- **Compressed `.pkgz`** — a smaller file that keeps all the same content but compresses it so it stores more efficiently. You will need a `.pkgz` reader to use it on the console.

## How to use it

1. Download `PkgMergeGui-win-x64.zip` or `PkgMergeGui-linux-x64.zip` from **Releases**.
2. Unpack the zip and run `PkgMergeGui` (or `PkgMergeGui.exe` on Windows).
3. Choose the base `.pkg` (the original game) and the update `.pkg`.
4. Choose where to save the result.
5. Pick `.pkgz` if you want the smaller compressed file, or standard `.pkg` for a regular installable package.
6. Press **Start**.

The merged file is written straight to your chosen folder. You can close the window at any time; if a merge is running, it will finish first before closing.

## What .pkgz means

A `.pkgz` file is a compressed container. It holds the same game files and update data as a regular `.pkg`, but stored more efficiently so the file takes up less room. It is not something the console installs directly — you open it with a `.pkgz` reader, which gives you the files inside.

Think of it like a zipped folder: smaller to store, same content inside, but you need the right program to open it.

## Roadmap

| Step | Milestone | What it means | Status |
|:----:|:----------|:--------------|:------:|
| **01** | **Fast package merger** | Combine a base game and its update into one package with almost no extra disk use. | ![DONE](https://img.shields.io/badge/DONE-22C55E?style=flat-square&labelColor=0B1020) |
| **02** | **Smaller storage (.pkgz)** | Compress the merged result into a smaller file for long-term storage. | ![DONE](https://img.shields.io/badge/FpkgZ-22C55E?style=flat-square&labelColor=0B1020) |
| **03** | **Fast sender & installer** | Send and install directly to the PS4, skipping the copy-to-USB step. | ![PLANNED](https://img.shields.io/badge/PLANNED-38BDF8?style=flat-square&labelColor=0B1020) |
| **04** | **CONFIDENTIAL** | ██████████████████████████ | ![LOCKED](https://img.shields.io/badge/LOCKED-EF4444?style=flat-square&labelColor=0B1020) |

> Merged standard packages and compressed `.pkgz` files are both ready to use. The remaining work is a faster installer.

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

These are ordinary .NET publishes with no trimming, symbol stripping, obfuscation, or anti-debug steps. See [`PkgMerge-GUI-src/BUILD.md`](PkgMerge-GUI-src/BUILD.md) for details.

</details>

## Layout

```text
PkgMerge-GUI-src/
├── PkgMergeGui/    graphical interface
├── PkgMerge/       merge engine
└── LibOrbisPkg/    PKG / PFS / SFO library
```

## License

[GNU AGPL-3.0](LICENSE) · © R1y3n

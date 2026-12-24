// On-disk format definitions for the custom .pkgz container. See /PKGZ_FORMAT.md.
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace FpkgZ.Pkgz;

public static class PkgzFormat
{
    public const string Magic = "PKGZ";
    public const int Version = 1;
    /// <summary>Written instead of Version when at least one blob uses the chunked layout (see PKGZ_FORMAT.md, "Chunked blobs").</summary>
    public const int ChunkedVersion = 2;
    public const int HeaderSize = 128;
    // PS4 content IDs are up to 36 chars (e.g. EP3316-CUSA11826_00-STICKFIGHTGAME00), so 32 is not enough.
    public const int ContentIdOffset = 0x28;
    public const int ContentIdLength = 40;

    public const string CodecStore = "store";
    public const string CodecXz = "xz";
    public const string CodecZstd = "zstd";
}

public sealed class PkgzManifest
{
    [JsonPropertyName("format")] public string Format { get; set; } = PkgzFormat.Magic.ToLowerInvariant();
    [JsonPropertyName("version")] public int Version { get; set; } = PkgzFormat.Version;
    [JsonPropertyName("contentId")] public string ContentId { get; set; } = "";
    [JsonPropertyName("category")] public string Category { get; set; } = "";
    [JsonPropertyName("appVer")] public string AppVer { get; set; } = "";
    [JsonPropertyName("passcode")] public string Passcode { get; set; } = "";
    [JsonPropertyName("pfsFlags")] public ulong PfsFlags { get; set; }
    [JsonPropertyName("pfsSeed")] public string PfsSeed { get; set; } = "";
    [JsonPropertyName("ekpfs")] public string Ekpfs { get; set; } = "";
    [JsonPropertyName("pfsBlockSize")] public uint PfsBlockSize { get; set; }
    [JsonPropertyName("pfscSectorSize")] public uint PfscSectorSize { get; set; }
    [JsonPropertyName("created")] public string Created { get; set; } = "";
    [JsonPropertyName("sources")] public List<PkgzSource> Sources { get; set; } = new();
    [JsonPropertyName("entries")] public List<PkgzEntry> Entries { get; set; } = new();
    [JsonPropertyName("directories")] public List<PkgzNode> Directories { get; set; } = new();
    [JsonPropertyName("files")] public List<PkgzNode> Files { get; set; } = new();
    [JsonPropertyName("blobs")] public List<PkgzBlob> Blobs { get; set; } = new();
    [JsonPropertyName("stats")] public PkgzStats Stats { get; set; } = new();
}

public sealed class PkgzSource
{
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("contentId")] public string ContentId { get; set; } = "";
}

public sealed class PkgzEntry
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("metaId")] public uint MetaId { get; set; }
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("encrypted")] public bool Encrypted { get; set; }
    [JsonPropertyName("blob")] public int Blob { get; set; }
}

public sealed class PkgzNode
{
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("ino")] public uint Ino { get; set; }
    [JsonPropertyName("mode")] public ushort Mode { get; set; }
    [JsonPropertyName("nlink")] public ushort Nlink { get; set; }
    [JsonPropertyName("flags")] public uint Flags { get; set; }
    [JsonPropertyName("uid")] public uint Uid { get; set; }
    [JsonPropertyName("gid")] public uint Gid { get; set; }
    [JsonPropertyName("blocks")] public uint Blocks { get; set; }
    [JsonPropertyName("times")] public long[] Times { get; set; } = new long[4];
    [JsonPropertyName("timesNsec")] public uint[] TimesNsec { get; set; } = new uint[4];
    [JsonPropertyName("blob")] public int Blob { get; set; } = -1;
}

public sealed class PkgzBlob
{
    [JsonPropertyName("codec")] public string Codec { get; set; } = PkgzFormat.CodecStore;
    [JsonPropertyName("rawSize")] public long RawSize { get; set; }
    [JsonPropertyName("packedSize")] public long PackedSize { get; set; }
    [JsonPropertyName("offset")] public long Offset { get; set; }
    [JsonPropertyName("sha256")] public string Sha256 { get; set; } = "";
    [JsonPropertyName("rawSha256")] public string RawSha256 { get; set; } = "";
    /// <summary>Chunked blobs only: raw bytes per chunk (every chunk but the last has exactly this many). 0 = not chunked.</summary>
    [JsonPropertyName("chunkSize"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public long ChunkSize { get; set; }
    /// <summary>Chunked blobs only: packed byte length of each chunk, in order. A chunk whose packed length equals its raw length is stored raw.</summary>
    [JsonPropertyName("chunks"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<long> Chunks { get; set; }
}

public sealed class PkgzStats
{
    [JsonPropertyName("blobs")] public int Blobs { get; set; }
    [JsonPropertyName("stored")] public int Stored { get; set; }
    [JsonPropertyName("xz")] public int Xz { get; set; }
    [JsonPropertyName("zstd")] public int Zstd { get; set; }
    [JsonPropertyName("bytesIn")] public long BytesIn { get; set; }
    [JsonPropertyName("bytesOut")] public long BytesOut { get; set; }
    [JsonPropertyName("skippedBytes")] public long SkippedBytes { get; set; }
}

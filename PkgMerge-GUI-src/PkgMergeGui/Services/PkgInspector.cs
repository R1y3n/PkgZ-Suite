using LibOrbisPkg.PKG;
using LibOrbisPkg.SFO;

namespace PkgMergeGui.Services;

public sealed record PkgInfo(string ContentId, string Title, string Category, string AppVer, string Version, long FileSize, bool Ok, string? Error);

/// <summary>
/// Reads just the header and param.sfo of a candidate .pkg (a few KB, no PFS/encryption involved) so the GUI can
/// show the title/content id right after the user picks a file and warn about an obvious mismatch before merging.
/// </summary>
public static class PkgInspector
{
    /// <summary>Locates param.sfo inside a folder dump (Sc0/ or Image0/sce_sys/ or sce_sys/), or null.</summary>
    static string? FolderSfo(string dir)
    {
        foreach (var rel in new[] { "Sc0/param.sfo", "Image0/sce_sys/param.sfo", "sce_sys/param.sfo" })
        {
            var f = Path.Combine(dir, rel);
            if (File.Exists(f)) return f;
        }
        return null;
    }

    static PkgInfo InspectFolder(string dir)
    {
        var f = FolderSfo(dir);
        if (f == null) return new PkgInfo("", "", "", "", "", 0, false, "This folder has no param.sfo (looked in Sc0, Image0/sce_sys and sce_sys), so it does not look like an extracted PS4 package.");
        try
        {
            var sfo = ParamSfo.FromStream(new MemoryStream(File.ReadAllBytes(f)));
            string S(string key) => (sfo[key] as Utf8Value)?.Value ?? "";
            return new PkgInfo(S("CONTENT_ID"), S("TITLE"), S("CATEGORY"), S("APP_VER"), S("VERSION"), 0, true, null);
        }
        catch (Exception ex) { return new PkgInfo("", "", "", "", "", 0, false, "Could not read this folder's param.sfo: " + ex.Message); }
    }

    public static PkgInfo Inspect(string path)
    {
        if (Directory.Exists(path)) return InspectFolder(path);
        if (path.EndsWith(".pkgz", StringComparison.OrdinalIgnoreCase))
            return new PkgInfo("", "", "", "", "", 0, false, "A .pkgz is a merge result and cannot be used as input. Pick the original .pkg files (or the extracted folders).");
        try
        {
            using var fs = File.OpenRead(path);
            if (fs.Length < 0x2000) return new PkgInfo("", "", "", "", "", fs.Length, false, "This file is too small to be a PS4 package.");
            var magic = new byte[4]; fs.ReadExactly(magic);
            if (!(magic[0] == 0x7F && magic[1] == 0x43 && magic[2] == 0x4E && magic[3] == 0x54))
                return new PkgInfo("", "", "", "", "", fs.Length, false, "This does not look like a .pkg file (wrong signature).");
            fs.Position = 0;
            var pkg = new PkgReader(fs).ReadPkg();
            var sfo = pkg.ParamSfo?.ParamSfo;
            string S(string key) => (sfo?[key] as Utf8Value)?.Value ?? "";
            return new PkgInfo(pkg.Header.content_id ?? "", S("TITLE"), S("CATEGORY"), S("APP_VER"), S("VERSION"), fs.Length, true, null);
        }
        catch (Exception ex)
        {
            return new PkgInfo("", "", "", "", "", 0, false, "Could not read this file: " + ex.Message);
        }
    }

    /// <summary>Title id ("CUSA11826") parsed out of a content id ("EP3316-CUSA11826_00-...").</summary>
    public static string TitleId(string contentId)
    {
        int a = contentId.IndexOf('-'), b = contentId.IndexOf('_');
        return a >= 0 && b > a ? contentId[(a + 1)..b] : contentId;
    }
}

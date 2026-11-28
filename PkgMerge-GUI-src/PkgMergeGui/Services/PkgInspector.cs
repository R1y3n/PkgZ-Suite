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
    public static PkgInfo Inspect(string path)
    {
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

using System.Net.Http;
using System.Text;
using System.Text.Json;
using PkgMergeGui;

namespace PkgMergeGui.Services;

/// <summary>
/// Sends optional usage/crash signals to a webhook so the maintainer can see whether merges are succeeding in the
/// wild. Reporting is off unless a destination is configured below.
///
/// What is sent: an event name ("app_launched", "merge_started", "merge_succeeded", "merge_failed", ...), the app
/// version, OS + CPU architecture, and a random id that is generated once per install and never leaves this
/// machine's settings file tied to anything else (see AppSettings.InstallId). When enabled, package-loading and
/// merge events also include the selected package paths and metadata returned by LibOrbisPkg, plus merge errors
/// and final output size. Any free-text is scrubbed of home-directory usernames before it is built into a payload.
///
/// This can be turned off entirely in Settings (telemetryEnabled=false) and defaults to on.
///
/// Reporting is disabled in public builds: <see cref="WebhookUrl"/> is empty by default. Set it to your own
/// webhook URL (or a small relay you control) before building if you want to receive reports. Nothing is hidden
/// or encoded; the URL is a plain, auditable constant.
/// </summary>
static class Telemetry
{
    const int DiscordContentLimit = 2000;              // Discord's hard per-message "content" limit
    const int MinSecondsBetweenSends = 20;              // local rate limit: never hammer the webhook from one install
    const int MaxSendsPerProcessLifetime = 40;
    static DateTime lastSent = DateTime.MinValue;
    static int sentThisRun;
    static readonly object gate = new();
    static readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(6) };

    // --- webhook destination ----------------------------------------------------------------------------------
    // Empty by default: a public build sends nothing. Put your own webhook URL (or relay URL) here to enable
    // anonymous usage reports.
    const string WebhookUrl = "";

    public static JsonElement Json<T>(T value)
    {
        var typeInfo = AppJsonContext.Default.GetTypeInfo(typeof(T))
            ?? throw new InvalidOperationException($"No JSON metadata registered for {typeof(T).FullName}.");
        return JsonSerializer.SerializeToElement(value, typeInfo);
    }

    public static async Task Send(AppSettings settings, string eventName, JsonElement extra, bool important = false)
    {
        try
        {
            if (!settings.TelemetryEnabled) return;
            lock (gate)
            {
                if (sentThisRun >= MaxSendsPerProcessLifetime) return;
                if (!important && (DateTime.UtcNow - lastSent).TotalSeconds < MinSecondsBetweenSends) return;
                lastSent = DateTime.UtcNow; sentThisRun++;
            }
            var url = WebhookUrl;
            if (string.IsNullOrWhiteSpace(url)) return;   // no webhook configured in this build: no-op, not an error

            var payload = new TelemetryPayload(
                eventName, Program.Version, PlatformName(),
                System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
                settings.InstallId, extra);
            var line = Scrub(JsonSerializer.Serialize(payload, AppJsonContext.Default.TelemetryPayload));
            line = Truncate(line, DiscordContentLimit - 8);   // headroom for the code-fence wrapper below

            var body = JsonSerializer.Serialize(new DiscordPayload("```" + line + "```"), AppJsonContext.Default.DiscordPayload);
            using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            using var resp = await http.SendAsync(req);
            // Discord 429s if hammered; our own rate limit above should prevent that, but either way we do not
            // retry -- a dropped analytics event is never worth risking the app's behavior or the user's time.
        }
        catch { /* telemetry must never affect the user's experience, on any failure */ }
    }

    static string PlatformName() => OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsLinux() ? "linux" : OperatingSystem.IsMacOS() ? "macos" : "other";

    static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "...(truncated)";

    /// <summary>Best-effort scrub of anything that looks like a file path containing a username, before it ever leaves this machine.</summary>
    static string Scrub(string s)
    {
        s = System.Text.RegularExpressions.Regex.Replace(s, @"[A-Za-z]:\\\\?Users\\\\?[^\\""\s]+", "<home>", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        s = System.Text.RegularExpressions.Regex.Replace(s, @"/home/[^/""\s]+", "<home>");
        s = System.Text.RegularExpressions.Regex.Replace(s, @"/Users/[^/""\s]+", "<home>");
        return s;
    }
}

using System.Text.Json;
using System.Text.Json.Serialization;
using PkgMergeGui.Services;

namespace PkgMergeGui;

public sealed record BoolResponse(bool Ok);
public sealed record StartedResponse(bool Started);
public sealed record CancelledResponse(bool Cancelled);
public sealed record ErrorResponse(bool Ok, string Error);
public sealed record BrowseNativeResponse(bool Available, string? Path);
public sealed record VersionResponse(string Version, string Os);
public sealed record StateResponse(
    string Theme, bool TelemetryEnabled, bool FirstRunGuideShown,
    string? LastBasePath, string? LastUpdatePath, string? LastOutputDir, string Version);
public sealed record MergeStateResponse(
    string Status, string Phase, string PhaseLabel, double Percent,
    double? BytesPerSecond, double? EtaSeconds, string? OutputPath, long OutputBytes,
    double? ElapsedSeconds, string? Error, List<string> Log);
public sealed record TelemetryPayload(
    string Ev, string V, string Os, string Arch, string Id, JsonElement Extra);
public sealed record DiscordPayload(string Content);
public sealed record EmptyResponse();
public sealed record AppLaunchedTelemetry(string Version);
public sealed record MergeStartedTelemetry(string Bp, string Up, string Od);
public sealed record UpdateApplyingTelemetry(string? To);
public sealed record PackageLoadedTelemetry(
    string Path, string ContentId, string Title, string Category,
    string AppVer, string Version, long FileSize, bool Ok, string? Error);
public sealed record MergePhaseTelemetry(string Phase, string Label, double Percent);
public sealed record MergeFinishedTelemetry(
    string Status, string? OutputPath, long OutputBytes, double? ElapsedSeconds, string? Error);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(BoolResponse))]
[JsonSerializable(typeof(StartedResponse))]
[JsonSerializable(typeof(CancelledResponse))]
[JsonSerializable(typeof(ErrorResponse))]
[JsonSerializable(typeof(BrowseNativeResponse))]
[JsonSerializable(typeof(Browse.Listing))]
[JsonSerializable(typeof(Browse.Entry))]
[JsonSerializable(typeof(PkgInfo))]
[JsonSerializable(typeof(PreflightResult))]
[JsonSerializable(typeof(StateResponse))]
[JsonSerializable(typeof(MergeStateResponse))]
[JsonSerializable(typeof(UpdaterStatus))]
[JsonSerializable(typeof(VersionResponse))]
[JsonSerializable(typeof(TelemetryPayload))]
[JsonSerializable(typeof(DiscordPayload))]
[JsonSerializable(typeof(EmptyResponse))]
[JsonSerializable(typeof(AppLaunchedTelemetry))]
[JsonSerializable(typeof(MergeStartedTelemetry))]
[JsonSerializable(typeof(UpdateApplyingTelemetry))]
[JsonSerializable(typeof(PackageLoadedTelemetry))]
[JsonSerializable(typeof(MergePhaseTelemetry))]
[JsonSerializable(typeof(MergeFinishedTelemetry))]
[JsonSerializable(typeof(JsonElement))]
internal partial class AppJsonContext : JsonSerializerContext
{
}

using System.Text.Json.Serialization;

public sealed record ProgressPhase(string T, string Id, string Label, double Pct);
public sealed record ProgressTick(string T, double Done, double Total, double[] PctRange);
public sealed record ProgressPlan(
    string T, string ContentId, string Category, string AppVer,
    long OutputBytes, long FreeBytes, bool SpaceOk,
    int FilesKept, int FilesOverridden, int FilesAdded, long OverriddenBytesSkipped);
public sealed record ProgressError(string T, string Message);
public sealed record ProgressDone(string T, string Path, long SizeBytes);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ProgressPhase))]
[JsonSerializable(typeof(ProgressTick))]
[JsonSerializable(typeof(ProgressPlan))]
[JsonSerializable(typeof(ProgressError))]
[JsonSerializable(typeof(ProgressDone))]
internal partial class EngineJsonContext : JsonSerializerContext
{
}

using System.Collections.Generic;
using System.Text.Json.Serialization;
using y2akio.Models;

namespace y2akio.Services;

/// <summary>
/// Compiled (de)serializers for the settings and history files. The reflection-based ones are switched off for
/// the whole app (see the project file): a trimmed release has none, and there they failed silently, so
/// settings and history were neither read nor saved. They also start slower.
/// </summary>
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(AppSettingsData))]
[JsonSerializable(typeof(List<DownloadHistoryItem>))]
internal partial class AppJsonContext : JsonSerializerContext
{
}

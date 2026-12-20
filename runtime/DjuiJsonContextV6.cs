// DJUI Runtime - source-generated JSON serialization contexts (zero reflection on hot paths)
#if CLIENT
using System.Text.Json.Serialization;

namespace DjuiRuntime;

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = false,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(DjuiProjectV6))]
[JsonSerializable(typeof(DjuiPageV6))]
public sealed partial class DjuiJsonContextV6 : JsonSerializerContext { }

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = false,
    GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(DjuiSoundConfigJson))]
public sealed partial class DjuiAudioJsonContext : JsonSerializerContext { }
#endif

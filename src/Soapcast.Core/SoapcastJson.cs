using System.Text.Json.Serialization;

namespace Soapcast;

/// <summary>Source-generated JSON contracts (trim-safe for the Android release build). The primitive and array entries
/// are the value types inside the Kodi JSON-RPC argument dictionaries.</summary>
[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(Dictionary<string, object>))]
[JsonSerializable(typeof(Dictionary<string, object>[]))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(bool))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(List<KodiHost>))]
[JsonSerializable(typeof(SourceConfig))]
public partial class SoapcastJson : JsonSerializerContext;

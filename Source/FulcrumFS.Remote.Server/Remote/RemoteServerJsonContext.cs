using System.Text.Json;
using System.Text.Json.Serialization;

namespace FulcrumFS.Remote;

/// <summary>
/// The JSON of the service. It is not that of the application, whose settings would change what the clients read.
/// </summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(RemoteServerInfo))]
internal sealed partial class RemoteServerJsonContext : JsonSerializerContext;

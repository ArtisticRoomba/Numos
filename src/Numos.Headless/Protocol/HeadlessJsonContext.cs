using System.Text.Json.Serialization;
using Numos.Headless.Diagnostics;

namespace Numos.Headless.Protocol;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(HeadlessRequest))]
[JsonSerializable(typeof(HeadlessResponse))]
[JsonSerializable(typeof(SimulationStateReport))]
[JsonSerializable(typeof(GasDefinition))]
[JsonSerializable(typeof(RegionGasRequest[]))]
[JsonSerializable(typeof(ReactionPayload))]
internal sealed partial class HeadlessJsonContext : JsonSerializerContext;
using System.Text.Json.Serialization;
using Corfedo.Client.Models;

namespace Corfedo.Cli.Ai;

// Writes the SDK's AI models in the public API's wire spelling.
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AiRunEvent))]
[JsonSerializable(typeof(AiUsage))]
[JsonSerializable(typeof(AiConversationPage))]
[JsonSerializable(typeof(AiConversation))]
internal partial class AiJson : JsonSerializerContext;

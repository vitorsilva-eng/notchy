using System.Text.Json.Serialization;

namespace Notchy.Hub.Core;

/// <summary>Source-generated JSON metadata (no reflection at run time, PLAN.md §5.2).</summary>
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(List<string>))]
internal sealed partial class HubJson : JsonSerializerContext;

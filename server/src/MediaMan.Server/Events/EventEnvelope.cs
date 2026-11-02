using System.Text.Json.Serialization;

namespace MediaMan.Server.Events;

/// <summary>
/// One real-time update sent over SSE; the contract's <c>EventEnvelope</c>. With a <see cref="Permission"/>, only
/// subscribers holding it receive the event; it isn't serialized.
/// </summary>
public sealed record EventEnvelope(string Id, string Type, DateTimeOffset At, object Data, [property: JsonIgnore] string? Permission = null);

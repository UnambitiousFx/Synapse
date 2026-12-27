namespace UnambitiousFx.Synapse.Abstractions;

/// <summary>
///     The stored form of an event.
/// </summary>
/// <param name="Name">Identifies the event type when the entry is read back.</param>
/// <param name="Payload">The event as JSON.</param>
public readonly record struct SerializedEvent(string Name, string Payload);

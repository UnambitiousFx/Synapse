using UnambitiousFx.Synapse.Abstractions;

namespace UnambitiousFx.Synapse.Testing;

/// <summary>
///     An event received by a <see cref="RecordingEmitter" />.
/// </summary>
/// <param name="Event">The event.</param>
/// <param name="Mode">
///     The mode passed by the caller, or <see cref="EmitMode.Default" /> when it called an overload without one.
/// </param>
public sealed record EmittedEvent(IEvent Event, EmitMode Mode);

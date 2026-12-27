using System.Collections.Immutable;

namespace UnambitiousFx.Synapse.Generator;

/// <summary>
///     Information about events and their handlers in the compilation. Both type arrays hold names rendered with
///     <see cref="Microsoft.CodeAnalysis.SymbolDisplayFormat.FullyQualifiedFormat" />, so they are ready to
///     emit as-is — no further globalization.
/// </summary>
internal readonly struct EventInfo
{
    public EventInfo(ImmutableArray<string> eventTypes,
        ImmutableArray<string> handlerTypes,
        ImmutableArray<EventNameDetail> names)
    {
        EventTypes = eventTypes;
        HandlerTypes = handlerTypes;
        Names = names;
    }

    public ImmutableArray<string> EventTypes { get; }
    public ImmutableArray<string> HandlerTypes { get; }

    /// <summary>The outbox names and aliases the events declare.</summary>
    public ImmutableArray<EventNameDetail> Names { get; }
}
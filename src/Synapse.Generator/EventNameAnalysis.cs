using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace UnambitiousFx.Synapse.Generator;

/// <summary>
///     Reports the outbox names and aliases that several of the visible events share (MDG020). Events of assemblies
///     that no single compilation sees together are checked by <c>AddSynapse</c>.
/// </summary>
internal static class EventNameAnalysis
{
    private static readonly DiagnosticDescriptor DuplicateRule = new(
        "MDG020",
        "Duplicate outbox event name",
        "The outbox event name '{0}' is used by several events ({1}). Names and aliases must be unique: change one of the [EventName] or [EventAlias] attributes.",
        "Synapse.Generator",
        DiagnosticSeverity.Error,
        true);

    public static void Report(SourceProductionContext context, ImmutableArray<EventNameDetail> names)
    {
        foreach (var group in names.GroupBy(name => name.Name, StringComparer.Ordinal))
        {
            var events = group.Select(name => name.EventType).Distinct(StringComparer.Ordinal).ToArray();
            if (events.Length < 2)
            {
                continue;
            }

            var members = string.Join(", ", events.Select(type => $"'{type.Replace("global::", string.Empty)}'"));
            var locations = group.Where(name => name.Location is not null)
                .Select(name => name.Location!.Value.ToLocation())
                .DefaultIfEmpty(Location.None);
            foreach (var location in locations)
            {
                context.ReportDiagnostic(Diagnostic.Create(DuplicateRule, location, group.Key, members));
            }
        }
    }
}

/// <summary>A name or alias declared by an event; the location is null for an event of a referenced package.</summary>
internal readonly record struct EventNameDetail
{
    public EventNameDetail(string name, string eventType, LocationInfo? location)
    {
        Name = name;
        EventType = eventType;
        Location = location;
    }

    public string Name { get; }
    public string EventType { get; }
    public LocationInfo? Location { get; }
}

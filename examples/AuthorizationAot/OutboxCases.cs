using System.Text.Json.Serialization;
using UnambitiousFx.Synapse.Abstractions;

namespace UnambitiousFx.Examples.AuthorizationAot;

[EventName("smoke.book-added")]
[EventAlias("smoke.book-created")]
public sealed record BookAdded(string Title) : IEvent;

[JsonSerializable(typeof(BookAdded))]
internal sealed partial class OutboxJsonContext : JsonSerializerContext;

// Without reflection-based JSON, both the metadata and the type behind each stored name must come from generated code.
internal static class OutboxCases
{
    public static bool Run(IOutboxEventSerializer serializer)
    {
        var expected = new BookAdded("Dune");
        var (name, payload) = serializer.Serialize(expected);
        var typeName = typeof(BookAdded).AssemblyQualifiedName!;
        var withoutMetadata = new OutboxEventSerializer([typeof(BookAdded)]);

        var ok = Check("outbox event stored under its name", name == "smoke.book-added");
        ok &= Check("outbox event read by name", Reads(name));
        ok &= Check("outbox event read by alias", Reads("smoke.book-created"));
        ok &= Check("outbox event read by type name", Reads(typeName));
        ok &= Check("outbox event read by type name of another version",
            Reads(typeName.Replace("Version=", "Version=9", StringComparison.Ordinal)));
        ok &= Check("unknown outbox event is a failure", !serializer.Deserialize("Gone.Event, Gone", payload).IsSuccess);
        ok &= Check("missing metadata throws", Throws(() => withoutMetadata.Deserialize(name, payload)));
        ok &= Check("outbox headers round trip", OutboxHeaders.Deserialize(
            OutboxHeaders.Serialize(new Dictionary<string, string> { ["traceparent"] = "00" }))["TraceParent"] == "00");
        return ok;

        bool Reads(string stored) =>
            serializer.Deserialize(stored, payload).TryGet(out var @event, out _) && expected.Equals(@event);
    }

    private static bool Throws(Action action)
    {
        try
        {
            action();
            return false;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private static bool Check(string name, bool ok)
    {
        Console.WriteLine($"{(ok ? "OK  " : "FAIL")} {name}");
        return ok;
    }
}

using System.Text.Json;
using JetBrains.Annotations;
using UnambitiousFx.Synapse.Abstractions;

namespace UnambitiousFx.Synapse.Tests.Publish.Outbox;

[TestSubject(typeof(OutboxEventSerializer))]
public sealed partial class OutboxEventSerializerTests
{
    private static readonly OutboxEventSerializer Serializer =
        new([typeof(NamedEvent), typeof(UnnamedEvent), typeof(RenamedClassEvent), typeof(DerivedEvent)]);

    [Fact]
    public void Serialize_WithAnEventName_WritesTheStableNameAndTheSamePayloadAsBefore()
    {
        // Arrange (Given)
        var @event = new NamedEvent("Dune");

        // Act (When)
        var serialized = Serializer.Serialize(@event);

        // Assert (Then)
        Assert.Equal(new SerializedEvent("catalog.book-added", JsonSerializer.Serialize(@event)), serialized);
    }

    [Fact]
    public void Serialize_WithoutAnEventName_WritesTheAssemblyQualifiedName()
    {
        // Arrange (Given)
        var @event = new UnnamedEvent("Dune");

        // Act (When)
        var serialized = Serializer.Serialize(@event);

        // Assert (Then)
        Assert.Equal(typeof(UnnamedEvent).AssemblyQualifiedName, serialized.Name);
    }

    [Fact]
    public void Serialize_WithAnEventNameInheritedFromItsBase_WritesItsOwnTypeName()
    {
        // Arrange (Given)
        var @event = new DerivedEvent("Dune");

        // Act (When)
        var serialized = Serializer.Serialize(@event);

        // Assert (Then)
        Assert.Equal(typeof(DerivedEvent).AssemblyQualifiedName, serialized.Name);
    }

    [Fact]
    public void Serialize_WithANamedEventThatIsNotRegistered_WritesANameItCanReadBack()
    {
        // Arrange (Given)
        var serializer = new OutboxEventSerializer([]);

        // Act (When)
        var serialized = serializer.Serialize(new NamedEvent("Dune"));

        // Assert (Then)
        Assert.Equal(typeof(NamedEvent).AssemblyQualifiedName, serialized.Name);
        Assert.True(serializer.Deserialize(serialized.Name, serialized.Payload).IsSuccess);
    }

    [Theory]
    [InlineData("catalog.book-added")]
    [InlineData("catalog.book-created")]
    [InlineData("catalog.book-registered")]
    public void Deserialize_WithTheNameOrAnAlias_ReturnsTheEvent(string name)
    {
        // Arrange (Given)
        const string payload = """{"Title":"Dune"}""";

        // Act (When)
        var result = Serializer.Deserialize(name, payload);

        // Assert (Then)
        Assert.True(result.TryGet(out var @event, out _));
        Assert.Equal(new NamedEvent("Dune"), @event);
    }

    [Fact]
    public void Deserialize_WithTheAssemblyQualifiedNameOfANamedEvent_ReturnsTheEvent()
    {
        // Arrange (Given) — a row stored before the event was given a name
        var name = typeof(NamedEvent).AssemblyQualifiedName!;

        // Act (When)
        var result = Serializer.Deserialize(name, """{"Title":"Dune"}""");

        // Assert (Then)
        Assert.True(result.TryGet(out var @event, out _));
        Assert.Equal(new NamedEvent("Dune"), @event);
    }

    [Fact]
    public void Deserialize_WithTheNameFromANewerAssemblyVersion_ReturnsTheEvent()
    {
        // Arrange (Given) — Type.GetType refuses a version higher than the one loaded
        var type = typeof(UnnamedEvent);
        var name = $"{type.FullName}, {type.Assembly.GetName().Name}, Version=99.0.0.0, Culture=neutral, " +
                   "PublicKeyToken=null";

        // Act (When)
        var result = Serializer.Deserialize(name, """{"Title":"Dune"}""");

        // Assert (Then)
        Assert.True(result.IsSuccess);
    }

    [Fact]
    public void Deserialize_WithTheOldTypeNameDeclaredAsAnAlias_ReturnsTheEvent()
    {
        // Arrange (Given) — the class was renamed before it had a stable name
        const string name = "Old.Shop.BookAdded, Old.Shop, Version=1.2.3.0, Culture=neutral, PublicKeyToken=null";

        // Act (When)
        var result = Serializer.Deserialize(name, """{"Title":"Dune"}""");

        // Assert (Then)
        Assert.True(result.TryGet(out var @event, out _));
        Assert.IsType<RenamedClassEvent>(@event);
    }

    [Theory]
    [InlineData("catalog.unknown", "{}", "no registered event has this name or alias")]
    [InlineData("Gone.OrderShipped, Gone.Assembly", "{}", "Gone.OrderShipped")]
    [InlineData("System.String, System.Private.CoreLib", "{}", "does not implement IEvent")]
    [InlineData("catalog.book-added", "{not json", "The payload could not be deserialized")]
    [InlineData("catalog.book-added", "null", "it is a JSON null")]
    public void Deserialize_WithAnUnreadableRow_ReturnsAFailureThatNamesTheCause(string name,
        string payload,
        string expected)
    {
        // Act (When)
        var result = Serializer.Deserialize(name, payload);

        // Assert (Then)
        Assert.True(result.TryGetFailure(out var failure));
        Assert.Contains(expected, failure.Message);
    }

    [Theory]
    [InlineData(typeof(SameNameEvent), "catalog.book-added")]
    [InlineData(typeof(AliasOfAnotherNameEvent), "catalog.book-added")]
    [InlineData(typeof(SameAliasEvent), "catalog.book-created")]
    public void Constructor_WithANameSharedByTwoEvents_ThrowsAndNamesBoth(Type other, string name)
    {
        // Act (When)
        var exception = Assert.Throws<InvalidOperationException>(() =>
            new OutboxEventSerializer([typeof(NamedEvent), other]));

        // Assert (Then)
        Assert.Contains($"'{name}'", exception.Message);
        Assert.Contains(typeof(NamedEvent).FullName!, exception.Message);
        Assert.Contains(other.FullName!, exception.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void EventNameAndAlias_WithABlankName_Throw(string? name)
    {
        // Act & Assert (When/Then)
        Assert.ThrowsAny<ArgumentException>(() => new EventNameAttribute(name!));
        Assert.ThrowsAny<ArgumentException>(() => new EventAliasAttribute(name!));
    }

    [Fact]
    public void Serialize_WithAResolverThatDoesNotKnowTheEvent_Throws()
    {
        // Arrange (Given) — a configured resolver is used alone, so an omission shows before Native AOT
        var serializer = new OutboxEventSerializer([typeof(NamedEvent), typeof(UnnamedEvent)], KnownEvents.Default);

        // Act & Assert (When/Then)
        Assert.Equal("""{"Title":"Dune"}""", serializer.Serialize(new NamedEvent("Dune")).Payload);
        Assert.Throws<NotSupportedException>(() => serializer.Serialize(new UnnamedEvent("Dune")));
    }

    [Fact]
    public void Deserialize_WithASourceGeneratedResolver_ReturnsTheEvent()
    {
        // Arrange (Given)
        var serializer = new OutboxEventSerializer([typeof(NamedEvent)], KnownEvents.Default);

        // Act (When)
        var result = serializer.Deserialize("catalog.book-added", """{"Title":"Dune"}""");

        // Assert (Then)
        Assert.True(result.TryGet(out var @event, out _));
        Assert.Equal(new NamedEvent("Dune"), @event);
    }

    [Fact]
    public void Deserialize_WithAnEventMissingFromTheResolver_ReturnsAFailureSoTheOthersAreStillRead()
    {
        // Arrange (Given)
        var serializer = new OutboxEventSerializer([typeof(NamedEvent), typeof(UnnamedEvent)], KnownEvents.Default);

        // Act (When)
        var missing = serializer.Deserialize(typeof(UnnamedEvent).AssemblyQualifiedName!, """{"Title":"Dune"}""");
        var known = serializer.Deserialize("catalog.book-added", """{"Title":"Dune"}""");

        // Assert (Then)
        Assert.True(missing.TryGetFailure(out var failure));
        Assert.Contains("JsonTypeInfo metadata", failure.Message);
        Assert.True(known.IsSuccess);
    }

    [Fact]
    public void Headers_AfterARoundTrip_AreReadCaseInsensitively()
    {
        // Arrange (Given)
        var headers = new Dictionary<string, string> { ["traceparent"] = "00-abc-def-01" };

        // Act (When)
        var json = OutboxHeaders.Serialize(headers);
        var read = OutboxHeaders.Deserialize(json);

        // Assert (Then)
        Assert.Equal(JsonSerializer.Serialize(headers), json);
        Assert.Equal("00-abc-def-01", read["TraceParent"]);
    }

    [Fact]
    public void Headers_WithKeysThatDifferOnlyByCase_KeepTheLastOne()
    {
        // Act (When)
        var read = OutboxHeaders.Deserialize("""{"traceparent":"a","TraceParent":"b"}""");

        // Assert (Then)
        Assert.Equal("b", Assert.Single(read).Value);
    }

    [Fact]
    public void Headers_WithAJsonNull_AreEmpty()
    {
        // Act & Assert (When/Then)
        Assert.Empty(OutboxHeaders.Deserialize("null"));
    }

    [EventName("catalog.book-added")]
    [EventAlias("catalog.book-created")]
    [EventAlias("catalog.book-registered")]
    internal record NamedEvent(string Title) : IEvent;

    internal sealed record DerivedEvent(string Title) : NamedEvent(Title);

    internal sealed record UnnamedEvent(string Title) : IEvent;

    [EventAlias("Old.Shop.BookAdded, Old.Shop")]
    internal sealed record RenamedClassEvent(string Title) : IEvent;

    [EventName("catalog.book-added")]
    internal sealed record SameNameEvent : IEvent;

    [EventAlias("catalog.book-added")]
    internal sealed record AliasOfAnotherNameEvent : IEvent;

    [EventAlias("catalog.book-created")]
    internal sealed record SameAliasEvent : IEvent;

    [System.Text.Json.Serialization.JsonSerializable(typeof(NamedEvent))]
    private sealed partial class KnownEvents : System.Text.Json.Serialization.JsonSerializerContext;
}

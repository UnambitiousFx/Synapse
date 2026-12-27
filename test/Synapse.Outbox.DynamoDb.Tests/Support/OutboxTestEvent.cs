using UnambitiousFx.Synapse.Abstractions;

namespace UnambitiousFx.Synapse.Outbox.DynamoDb.Tests.Support;

public sealed record OutboxTestEvent(string Name) : IEvent;

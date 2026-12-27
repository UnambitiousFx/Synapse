using UnambitiousFx.Synapse.Abstractions;

namespace UnambitiousFx.Synapse.Outbox.EntityFrameworkCore.Tests.Support;

[EventName("tests.named")]
[EventAlias("tests.previous-name")]
public sealed record NamedTestEvent(string Name) : IEvent;

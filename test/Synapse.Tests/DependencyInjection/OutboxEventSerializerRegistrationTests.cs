using System.Text.Json.Serialization;
using JetBrains.Annotations;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using UnambitiousFx.Functional;
using UnambitiousFx.Synapse.Abstractions;

namespace UnambitiousFx.Synapse.Tests.DependencyInjection;

[TestSubject(typeof(SynapseConfig))]
public sealed partial class OutboxEventSerializerRegistrationTests
{
    [Fact]
    public void AddSynapse_WithARegisteredNamedEvent_ResolvesASerializerThatUsesItsName()
    {
        // Arrange (Given)
        var services = new ServiceCollection();
        services.AddSynapse(cfg => cfg.RegisterEventHandler<Handler<FirstEvent>, FirstEvent>());
        using var provider = services.BuildServiceProvider();

        // Act (When)
        var serialized = provider.GetRequiredService<IOutboxEventSerializer>().Serialize(new FirstEvent());

        // Assert (Then)
        Assert.Equal("shared.name", serialized.Name);
    }

    [Fact]
    public void AddSynapse_CalledPerModule_ResolvesASerializerThatKnowsTheEventsOfEachModule()
    {
        // Arrange (Given)
        var services = new ServiceCollection();
        services.AddSynapse(cfg => cfg.RegisterEventHandler<Handler<FirstEvent>, FirstEvent>());
        services.AddSynapse(cfg => cfg.RegisterEventHandler<Handler<OtherEvent>, OtherEvent>());
        using var provider = services.BuildServiceProvider();

        // Act (When)
        var serializer = provider.GetRequiredService<IOutboxEventSerializer>();

        // Assert (Then)
        Assert.Equal("shared.name", serializer.Serialize(new FirstEvent()).Name);
        Assert.Equal("other.name", serializer.Serialize(new OtherEvent()).Name);
    }

    [Fact]
    public void AddSynapse_WithAnotherModuleUsingTheSameEventName_Throws()
    {
        // Arrange (Given) — no compilation sees both events
        var services = new ServiceCollection();
        services.AddSynapse(cfg => cfg.RegisterEventHandler<Handler<FirstEvent>, FirstEvent>());

        // Act (When)
        var exception = Assert.Throws<InvalidOperationException>(() =>
            services.AddSynapse(cfg => cfg.RegisterEventHandler<Handler<SecondEvent>, SecondEvent>()));

        // Assert (Then)
        Assert.Contains("'shared.name'", exception.Message);
    }

    [Fact]
    public void AddSynapse_WithASerializerAlreadyRegistered_KeepsIt()
    {
        // Arrange (Given)
        var custom = Substitute.For<IOutboxEventSerializer>();
        var services = new ServiceCollection();
        services.AddSingleton(custom);

        // Act (When)
        services.AddSynapse(_ => { });
        using var provider = services.BuildServiceProvider();

        // Assert (Then)
        Assert.Same(custom, provider.GetRequiredService<IOutboxEventSerializer>());
    }

    [Fact]
    public void ConfigureOutboxSerialization_CalledPerModule_CombinesTheirContexts()
    {
        // Arrange (Given)
        var services = new ServiceCollection();
        services.AddSynapse(cfg =>
        {
            cfg.RegisterEventHandler<Handler<FirstEvent>, FirstEvent>();
            cfg.ConfigureOutboxSerialization(o => o.TypeInfoResolverChain.Add(FirstContext.Default));
        });
        services.AddSynapse(cfg =>
        {
            cfg.RegisterEventHandler<Handler<OtherEvent>, OtherEvent>();
            cfg.ConfigureOutboxSerialization(o => o.TypeInfoResolverChain.Add(OtherContext.Default));
        });
        using var provider = services.BuildServiceProvider();

        // Act (When)
        var serializer = provider.GetRequiredService<IOutboxEventSerializer>();

        // Assert (Then)
        Assert.True(serializer.Deserialize("shared.name", serializer.Serialize(new FirstEvent()).Payload).IsSuccess);
        Assert.True(serializer.Deserialize("other.name", serializer.Serialize(new OtherEvent()).Payload).IsSuccess);
    }

    [Fact]
    public void ConfigureOutboxSerialization_WithAContextThatMissesAnEvent_ThrowsWhenItIsStored()
    {
        // Arrange (Given)
        var services = new ServiceCollection();
        services.AddSynapse(cfg =>
        {
            cfg.RegisterEventHandler<Handler<OtherEvent>, OtherEvent>();
            cfg.ConfigureOutboxSerialization(o => o.TypeInfoResolverChain.Add(FirstContext.Default));
        });
        using var provider = services.BuildServiceProvider();
        var serializer = provider.GetRequiredService<IOutboxEventSerializer>();

        // Act & Assert (When/Then)
        Assert.Throws<NotSupportedException>(() => serializer.Serialize(new OtherEvent()));
    }

    [JsonSerializable(typeof(FirstEvent))]
    private sealed partial class FirstContext : JsonSerializerContext;

    [JsonSerializable(typeof(OtherEvent))]
    private sealed partial class OtherContext : JsonSerializerContext;

    [EventName("shared.name")]
    public sealed record FirstEvent : IEvent;

    [EventName("shared.name")]
    public sealed record SecondEvent : IEvent;

    [EventName("other.name")]
    public sealed record OtherEvent : IEvent;

    public sealed class Handler<TEvent> : IEventHandler<TEvent>
        where TEvent : class, IEvent
    {
        public ValueTask<Result> HandleAsync(TEvent @event, CancellationToken cancellationToken = default)
        {
            return new ValueTask<Result>(Result.Success());
        }
    }
}

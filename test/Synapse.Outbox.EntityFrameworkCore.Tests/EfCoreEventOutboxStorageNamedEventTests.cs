using System.Text.Json;
using JetBrains.Annotations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using UnambitiousFx.Functional;
using UnambitiousFx.Synapse.Abstractions;
using UnambitiousFx.Synapse.Outbox.EntityFrameworkCore.Tests.Support;

namespace UnambitiousFx.Synapse.Outbox.EntityFrameworkCore.Tests;

[TestSubject(typeof(EfCoreEventOutboxStorage<OutboxDbContext>))]
public sealed class EfCoreEventOutboxStorageNamedEventTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AddAsync_WithTheDocumentedRegistration_StoresTheEventNameAndReadsItBack(bool withLogging)
    {
        // Arrange (Given) — without logging, the container must not fall back to a constructor without the serializer
        await using var database = await SqliteInMemoryDatabase.CreateAsync(Token);
        await using var provider = BuildProvider(database, withLogging);
        await using var scope = provider.CreateAsyncScope();
        var storage = scope.ServiceProvider.GetRequiredService<IEventOutboxStorage>();

        // Act (When)
        await storage.AddAsync(new NamedTestEvent("stored"), new Dictionary<string, string>(), Token);
        var pending = await storage.GetPendingEventsAsync(Token);

        // Assert (Then)
        Assert.Equal(new NamedTestEvent("stored"), Assert.Single(pending).Event);
        await using var context = database.CreateContext();
        Assert.Equal("tests.named", (await context.OutboxEvents.SingleAsync(Token)).EventType);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("tests.previous-name")]
    public async Task GetPendingEventsAsync_WithARowStoredUnderAnEarlierName_ReturnsTheEvent(string? storedName)
    {
        // Arrange (Given) — null stands for the assembly-qualified name written before the event had a name
        await using var database = await SqliteInMemoryDatabase.CreateAsync(Token);
        await using (var context = database.CreateContext())
        {
            context.OutboxEvents.Add(new OutboxEntity
            {
                Id = Guid.NewGuid(),
                EventType = storedName ?? typeof(NamedTestEvent).AssemblyQualifiedName!,
                Payload = JsonSerializer.Serialize(new NamedTestEvent("earlier")),
                Headers = "{}",
                CreatedAt = DateTimeOffset.UtcNow
            });
            await context.SaveChangesAsync(Token);
        }

        await using var provider = BuildProvider(database);
        await using var scope = provider.CreateAsyncScope();

        // Act (When)
        var pending = await scope.ServiceProvider.GetRequiredService<IEventOutboxStorage>()
            .GetPendingEventsAsync(Token);

        // Assert (Then)
        Assert.Equal(new NamedTestEvent("earlier"), Assert.Single(pending).Event);
    }

    [Fact]
    public async Task ClaimPendingEventsAsync_WithASerializerThatThrows_PropagatesAndDeadLettersNothing()
    {
        // Arrange (Given) — a configuration error concerns every row, so none of them is to blame
        await using var database = await SqliteInMemoryDatabase.CreateAsync(Token);
        await using var context = database.CreateContext();
        await new EfCoreEventOutboxStorage<OutboxDbContext>(context)
            .AddAsync(new OutboxTestEvent("stored"), new Dictionary<string, string>(), Token);
        var storage = new EfCoreEventOutboxStorage<OutboxDbContext>(context,
            new MisconfiguredSerializer());

        // Act (When)
        var act = async () => await storage.ClaimPendingEventsAsync(null, TimeSpan.FromMinutes(5), Token);

        // Assert (Then)
        await Assert.ThrowsAsync<InvalidOperationException>(act);
        Assert.Equal(0, await storage.GetDeadLetterCountAsync(Token));
    }

    private static ServiceProvider BuildProvider(SqliteInMemoryDatabase database, bool withLogging = true)
    {
        var services = new ServiceCollection();
        if (withLogging)
        {
            services.AddLogging();
        }

        services.AddScoped(_ => database.CreateContext());
        services.AddEfCoreEventOutbox<OutboxDbContext>();
        services.AddSynapse(cfg =>
        {
            cfg.SetEventOutboxStorage<EfCoreEventOutboxStorage<OutboxDbContext>>();
            cfg.RegisterEventHandler<NamedTestEventHandler, NamedTestEvent>();
        });
        return services.BuildServiceProvider();
    }

    private sealed class NamedTestEventHandler : IEventHandler<NamedTestEvent>
    {
        public ValueTask<Result> HandleAsync(NamedTestEvent @event, CancellationToken cancellationToken = default)
        {
            return new ValueTask<Result>(Result.Success());
        }
    }

    private sealed class MisconfiguredSerializer : IOutboxEventSerializer
    {
        public SerializedEvent Serialize<TEvent>(TEvent @event)
            where TEvent : class, IEvent
        {
            throw new InvalidOperationException("no JSON metadata");
        }

        public Result<IEvent> Deserialize(string name, string payload)
        {
            throw new InvalidOperationException("no JSON metadata");
        }
    }
}

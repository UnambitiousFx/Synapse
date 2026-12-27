using Amazon.DynamoDBv2.Model;
using JetBrains.Annotations;
using Microsoft.Extensions.DependencyInjection;
using UnambitiousFx.Functional;
using UnambitiousFx.Synapse.Abstractions;
using UnambitiousFx.Synapse.Outbox.DynamoDb.Tests.Support;

namespace UnambitiousFx.Synapse.Outbox.DynamoDb.Tests;

[TestSubject(typeof(DynamoDbOutboxTransaction))]
public sealed class DynamoDbOutboxTransactionTests
{
    private static readonly IReadOnlyDictionary<string, string> NoHeaders = new Dictionary<string, string>();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task EmitAsync_WhileEnlisted_StoresTheEventOnlyWithTheBusinessWrite(bool succeeds, int expected)
    {
        // Arrange (Given)
        await using var table = await TestTable.CreateAsync(Token);
        await using var provider = BuildProvider(table);
        await using var scope = provider.CreateAsyncScope();
        var transaction = scope.ServiceProvider.GetRequiredService<DynamoDbOutboxTransaction>();
        var items = new List<TransactWriteItem> { PutBook(table, succeeds) };

        // Act (When)
        Result emitted;
        using (transaction.Enlist(items))
        {
            emitted = await scope.ServiceProvider.GetRequiredService<IEmitter>()
                .EmitAsync(new OutboxTestEvent("transactional"), EmitMode.Outbox, Token);
        }

        var beforeTheTransaction = await table.ReadItemsAsync(Token);
        var exception = await Record.ExceptionAsync(() => table.Client.TransactWriteItemsAsync(
            new TransactWriteItemsRequest { TransactItems = items }, Token));

        // Assert (Then)
        Assert.True(emitted.IsSuccess);
        Assert.Equal(2, items.Count);
        Assert.Empty(beforeTheTransaction);
        Assert.Equal(succeeds, exception is null);
        Assert.Equal(expected, await table.CreateStorage().GetPendingCountAsync(Token));
    }

    [Fact]
    public async Task CommitAsync_RightAfterTheTransaction_DispatchesTheEvent()
    {
        // Arrange (Given)
        await using var table = await TestTable.CreateAsync(Token);
        await using var provider = BuildProvider(table);
        await using var scope = provider.CreateAsyncScope();
        var items = new List<TransactWriteItem> { PutBook(table, true) };
        using (scope.ServiceProvider.GetRequiredService<DynamoDbOutboxTransaction>().Enlist(items))
        {
            await scope.ServiceProvider.GetRequiredService<IEmitter>()
                .EmitAsync(new OutboxTestEvent("transactional"), EmitMode.Outbox, Token);
        }

        await table.Client.TransactWriteItemsAsync(new TransactWriteItemsRequest { TransactItems = items }, Token);

        // Act (When)
        var result = await scope.ServiceProvider.GetRequiredService<IOutboxCommit>().CommitAsync(Token);

        // Assert (Then)
        Assert.True(result.IsSuccess);
        Assert.Equal(["transactional"], provider.GetRequiredService<List<string>>());
        Assert.Equal(0, await table.CreateStorage().GetPendingCountAsync(Token));
    }

    [Fact]
    public async Task AddAsync_AfterTheEnlistmentIsDisposed_WritesTheEntryItself()
    {
        // Arrange (Given) — added to a list that has already been sent, the event would be lost
        await using var table = await TestTable.CreateAsync(Token);
        var transaction = new DynamoDbOutboxTransaction();
        var storage = table.CreateStorage(transaction: transaction);
        var items = new List<TransactWriteItem>();
        transaction.Enlist(items).Dispose();

        // Act (When)
        var result = await storage.AddAsync(new OutboxTestEvent("standalone"), NoHeaders, Token);

        // Assert (Then)
        Assert.True(result.IsSuccess);
        Assert.Empty(items);
        Assert.Equal(1, await storage.GetPendingCountAsync(Token));
    }

    [Fact]
    public async Task AddAsync_WhileEnlistedWithAnEventTooLargeForAnItem_ReturnsFailureAndAddsNothing()
    {
        // Arrange (Given)
        await using var table = await TestTable.CreateAsync(Token);
        var transaction = new DynamoDbOutboxTransaction();
        var items = new List<TransactWriteItem>();
        using var enlistment = transaction.Enlist(items);

        // Act (When)
        var result = await table.CreateStorage(transaction: transaction)
            .AddAsync(new OutboxTestEvent(new string('x', 390 * 1024)), NoHeaders, Token);

        // Assert (Then)
        Assert.True(result.IsFailure);
        Assert.Empty(items);
    }

    [Fact]
    public async Task DiscardAsync_WithAnEnlistedEventWhoseTransactionCommitted_LeavesIt()
    {
        // Arrange (Given) — the business change is durable, so its event must be dispatched
        await using var table = await TestTable.CreateAsync(Token);
        var transaction = new DynamoDbOutboxTransaction();
        var storage = table.CreateStorage(transaction: transaction);
        var @event = new OutboxTestEvent("committed");
        var items = new List<TransactWriteItem>();
        using (transaction.Enlist(items))
        {
            await storage.AddAsync(@event, NoHeaders, Token);
        }

        await table.Client.TransactWriteItemsAsync(new TransactWriteItemsRequest { TransactItems = items }, Token);

        // Act (When)
        var result = await storage.DiscardAsync([@event], Token);

        // Assert (Then)
        Assert.True(result.IsSuccess);
        Assert.Equal(1, await storage.GetPendingCountAsync(Token));
    }

    [Fact]
    public void Enlist_WhileAnotherListIsEnlisted_Throws()
    {
        // Arrange (Given)
        var transaction = new DynamoDbOutboxTransaction();
        using var first = transaction.Enlist(new List<TransactWriteItem>());

        // Act (When)
        var act = () => transaction.Enlist(new List<TransactWriteItem>());

        // Assert (Then)
        Assert.Throws<InvalidOperationException>(act);
    }

    [Fact]
    public void Dispose_CalledAgainAfterANewEnlistment_LeavesTheNewOneInPlace()
    {
        // Arrange (Given)
        var transaction = new DynamoDbOutboxTransaction();
        var first = transaction.Enlist(new List<TransactWriteItem>());
        first.Dispose();
        var items = new List<TransactWriteItem>();
        using var second = transaction.Enlist(items);

        // Act (When)
        first.Dispose();

        // Assert (Then)
        Assert.Same(items, transaction.Current);
    }

    private static TransactWriteItem PutBook(TestTable table, bool succeeds)
    {
        return new TransactWriteItem
        {
            Put = new Put
            {
                TableName = table.Options.TableName,
                Item = new Dictionary<string, AttributeValue>
                {
                    ["PK"] = new() { S = "BOOK#1" },
                    ["SK"] = new() { S = "BOOK#1" }
                },
                ConditionExpression = succeeds ? "attribute_not_exists(PK)" : "attribute_exists(PK)"
            }
        };
    }

    private static ServiceProvider BuildProvider(TestTable table)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton(new List<string>());
        services.AddSingleton(table.Client);
        services.AddDynamoDbEventOutbox(o => o.TableName = table.Options.TableName);
        services.AddSynapse(cfg =>
        {
            cfg.SetEventOutboxStorage<DynamoDbEventOutboxStorage>();
            cfg.RegisterEventHandler<RecordingHandler, OutboxTestEvent>();
        });
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private sealed class RecordingHandler(List<string> received) : IEventHandler<OutboxTestEvent>
    {
        public ValueTask<Result> HandleAsync(OutboxTestEvent @event, CancellationToken cancellationToken = default)
        {
            received.Add(@event.Name);
            return new ValueTask<Result>(Result.Success());
        }
    }
}

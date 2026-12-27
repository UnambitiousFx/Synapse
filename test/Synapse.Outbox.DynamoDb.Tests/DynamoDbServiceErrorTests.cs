using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using JetBrains.Annotations;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using UnambitiousFx.Synapse.Abstractions;
using UnambitiousFx.Synapse.Outbox.DynamoDb.Tests.Support;

namespace UnambitiousFx.Synapse.Outbox.DynamoDb.Tests;

/// <summary>
///     The errors DynamoDB Local never returns: throttling, transaction conflicts and lost responses.
/// </summary>
[TestSubject(typeof(DynamoDbEventOutboxStorage))]
public sealed class DynamoDbServiceErrorTests
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);
    private static readonly DynamoDbOutboxOptions Options = new() { TableName = "bookshop" };

    private readonly IAmazonDynamoDB _client = Substitute.For<IAmazonDynamoDB>();
    private readonly RecordingLogger _logger = new();
    private readonly DynamoDbEventOutboxStorage _storage;

    public DynamoDbServiceErrorTests()
    {
        _storage = new DynamoDbEventOutboxStorage(_client, new DynamoDbOutboxTransaction(), Options,
            OutboxEventSerializer.Default, _logger);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task ClaimPendingEventsAsync_ThrottledOnOneEntry_ReturnsTheOnesAlreadyClaimed()
    {
        // Arrange (Given) — dropping them would delay them by a whole lease
        var items = new[] { Item("first"), Item("throttled"), Item("last") };
        GivenPending(items);
        _client.UpdateItemAsync(Arg.Any<UpdateItemRequest>(), Arg.Any<CancellationToken>())
            .Returns(new UpdateItemResponse());
        _client.UpdateItemAsync(Arg.Is<UpdateItemRequest>(r => r.Key["SK"].S == items[1]["SK"].S),
                Arg.Any<CancellationToken>())
            .ThrowsAsync(new ProvisionedThroughputExceededException("throttled"));

        // Act (When)
        var claimed = await _storage.ClaimPendingEventsAsync(null, Lease, Token);

        // Assert (Then)
        Assert.Equal(["first", "last"], claimed.Select(e => ((OutboxTestEvent)e.Event).Name));
        Assert.Contains(_logger.Entries, e => e.Level == LogLevel.Warning);
    }

    [Fact]
    public async Task ClaimPendingEventsAsync_ThrottledOnEveryEntry_PropagatesTheError()
    {
        // Arrange (Given) — an empty batch would look like an empty outbox
        GivenPending(Item("throttled"));
        _client.UpdateItemAsync(Arg.Any<UpdateItemRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new ProvisionedThroughputExceededException("throttled"));

        // Act (When)
        var act = async () => await _storage.ClaimPendingEventsAsync(null, Lease, Token);

        // Assert (Then)
        await Assert.ThrowsAsync<ProvisionedThroughputExceededException>(act);
    }

    [Fact]
    public async Task ClaimPendingEventsAsync_WhenTheClientRetriedAClaimThatHadSucceeded_ReturnsTheEntry()
    {
        // Arrange (Given) — the first response was lost, so the retry finds the entry claimed with its own token
        GivenPending(Item("claimed"));
        _client.UpdateItemAsync(Arg.Any<UpdateItemRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(call =>
            {
                var request = call.Arg<UpdateItemRequest>();
                Assert.Equal(ReturnValuesOnConditionCheckFailure.ALL_OLD, request.ReturnValuesOnConditionCheckFailure);
                return new ConditionalCheckFailedException("failed")
                {
                    Item = new Dictionary<string, AttributeValue>
                    {
                        [OutboxAttributes.ClaimToken] = request.ExpressionAttributeValues[":token"]
                    }
                };
            });

        // Act (When)
        var claimed = await _storage.ClaimPendingEventsAsync(null, Lease, Token);

        // Assert (Then)
        Assert.Single(claimed);
    }

    [Fact]
    public async Task ClaimPendingEventsAsync_WhenATransactionHoldsTheEntry_SkipsIt()
    {
        // Arrange (Given) — another instance is moving it to the dead-letter queue
        GivenPending(Item("conflicting"));
        _client.UpdateItemAsync(Arg.Any<UpdateItemRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new TransactionConflictException("conflict"));

        // Act (When)
        var claimed = await _storage.ClaimPendingEventsAsync(null, Lease, Token);

        // Assert (Then)
        Assert.Empty(claimed);
    }

    [Theory]
    [InlineData("ConditionalCheckFailed", false)]
    [InlineData("TransactionConflict", false)]
    [InlineData("ThrottlingError", true)]
    public async Task ClaimPendingEventsAsync_WhenDeadLetteringIsCanceled_PropagatesOnlyRealErrors(string code,
        bool propagates)
    {
        // Arrange (Given)
        var item = Item("unreadable");
        item[OutboxAttributes.Payload] = new AttributeValue { S = "{not json" };
        GivenPending(item);
        _client.TransactWriteItemsAsync(Arg.Any<TransactWriteItemsRequest>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new TransactionCanceledException("canceled")
            {
                CancellationReasons = [new CancellationReason { Code = code }, new CancellationReason { Code = "None" }]
            });

        // Act (When)
        var exception = await Record.ExceptionAsync(async () =>
            await _storage.ClaimPendingEventsAsync(null, Lease, Token));

        // Assert (Then)
        Assert.Equal(propagates, exception is TransactionCanceledException);
        Assert.DoesNotContain(_logger.Entries, e => e.Level == LogLevel.Error);
    }

    [Fact]
    public async Task ClearAsync_WithUnprocessedItems_SendsThemAgain()
    {
        // Arrange (Given)
        GivenPending(Item("cleared"));
        _client.BatchWriteItemAsync(Arg.Any<BatchWriteItemRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => new BatchWriteItemResponse { UnprocessedItems = call.Arg<BatchWriteItemRequest>().RequestItems },
                _ => new BatchWriteItemResponse());

        // Act (When)
        var result = await _storage.ClearAsync(Token);

        // Assert (Then)
        Assert.True(result.IsSuccess);
        await _client.Received(2).BatchWriteItemAsync(
            Arg.Is<BatchWriteItemRequest>(r => r.RequestItems["bookshop"].Count == 1), Arg.Any<CancellationToken>());
    }

    private void GivenPending(params Dictionary<string, AttributeValue>[] items)
    {
        _client.QueryAsync(Arg.Any<QueryRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => new QueryResponse
            {
                Items = call.Arg<QueryRequest>().ExpressionAttributeValues.Values.Any(v => v.S == "OUTBOX#PENDING#0")
                    ? [.. items]
                    : null
            });
    }

    private static Dictionary<string, AttributeValue> Item(string name)
    {
        var (eventName, payload) = OutboxEventSerializer.Default.Serialize(new OutboxTestEvent(name));
        return new Dictionary<string, AttributeValue>
        {
            ["PK"] = new() { S = "OUTBOX#PENDING#0" },
            ["SK"] = new() { S = OutboxId.Create(DateTimeOffset.UtcNow, 0).ToString() },
            [OutboxAttributes.Name] = new() { S = eventName },
            [OutboxAttributes.Payload] = new() { S = payload },
            [OutboxAttributes.Headers] = new() { M = [], IsMSet = true },
            [OutboxAttributes.Attempts] = new() { N = "0" },
            [OutboxAttributes.VisibleAt] = new() { N = "0" }
        };
    }
}

using System.Collections.Concurrent;
using Amazon.DynamoDBv2.Model;
using JetBrains.Annotations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using UnambitiousFx.Functional;
using UnambitiousFx.Synapse.Abstractions;
using UnambitiousFx.Synapse.Outbox.DynamoDb.Tests.Support;

namespace UnambitiousFx.Synapse.Outbox.DynamoDb.Tests;

[TestSubject(typeof(DynamoDbEventOutboxStorage))]
public sealed class DynamoDbEventOutboxStorageTests
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    private static readonly IReadOnlyDictionary<string, string> NoHeaders =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AddAsync_ThenClaim_ReturnsTheEventWithItsHeadersCaseInsensitively()
    {
        // Arrange (Given)
        await using var table = await TestTable.CreateAsync(Token);
        var storage = table.CreateStorage();
        var headers = new Dictionary<string, string> { ["traceparent"] = "00-abc-def-01", ["empty"] = "" };

        // Act (When)
        var added = await storage.AddAsync(new OutboxTestEvent("stored"), headers, Token);
        var claimed = await storage.ClaimPendingEventsAsync(null, Lease, Token);

        // Assert (Then)
        Assert.True(added.IsSuccess);
        var entry = Assert.Single(claimed);
        Assert.Equal("stored", Assert.IsType<OutboxTestEvent>(entry.Event).Name);
        Assert.Equal("00-abc-def-01", entry.Headers["TraceParent"]);
        Assert.Equal("", entry.Headers["empty"]);
    }

    [Fact]
    public async Task AddAsync_WithAnEventTooLargeForAnItem_ReturnsFailureAndStoresNothing()
    {
        // Arrange (Given) — under the 400 KB limit, but without room for what a claim or a failure adds
        await using var table = await TestTable.CreateAsync(Token);
        var storage = table.CreateStorage();

        // Act (When)
        var result = await storage.AddAsync(new OutboxTestEvent(new string('x', 390 * 1024)), NoHeaders, Token);

        // Assert (Then)
        Assert.True(result.IsFailure);
        Assert.Empty(await table.ReadItemsAsync(Token));
    }

    [Fact]
    public async Task AddAsync_WhenTheTableDoesNotExist_ReturnsFailure()
    {
        // Arrange (Given)
        await using var table = await TestTable.CreateAsync(Token);
        await table.Client.DeleteTableAsync(table.Options.TableName, Token);

        // Act (When)
        var result = await table.CreateStorage().AddAsync(new OutboxTestEvent("lost"), NoHeaders, Token);

        // Assert (Then)
        Assert.True(result.IsFailure);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task ClaimPendingEventsAsync_ReturnsDueEntriesOldestFirst(int shards)
    {
        // Arrange (Given) — the second entry is backing off after a failure
        await using var table = await TestTable.CreateAsync(Token, o => o.Shards = shards);
        var storage = table.CreateStorage();
        var names = Enumerable.Range(0, 20).Select(i => $"event-{i}").ToArray();
        foreach (var name in names)
        {
            await storage.AddAsync(new OutboxTestEvent(name), NoHeaders, Token);
        }

        var backingOff = (await storage.GetPendingEventsAsync(Token))[1];
        await storage.MarkAsFailedAsync(backingOff.Id, "transient", deadLetter: false,
            nextAttemptAt: DateTimeOffset.UtcNow.AddMinutes(10), cancellationToken: Token);

        // Act (When)
        var claimed = await storage.ClaimPendingEventsAsync(null, Lease, Token);

        // Assert (Then)
        Assert.Equal(names.Where(n => n != "event-1"), claimed.Select(NameOf));
    }

    [Fact]
    public async Task ClaimPendingEventsAsync_AfterRaisingTheShardCount_StillReturnsEarlierEntries()
    {
        // Arrange (Given)
        await using var table = await TestTable.CreateAsync(Token);
        await table.CreateStorage().AddAsync(new OutboxTestEvent("before"), NoHeaders, Token);
        table.Options.Shards = 8;
        var storage = table.CreateStorage();
        await storage.AddAsync(new OutboxTestEvent("after"), NoHeaders, Token);

        // Act (When)
        var claimed = await storage.ClaimPendingEventsAsync(null, Lease, Token);
        var marked = await storage.MarkAsProcessedAsync(claimed[0].Id, Token);

        // Assert (Then)
        Assert.Equal(["before", "after"], claimed.Select(NameOf));
        Assert.True(marked.IsSuccess);
    }

    [Fact]
    public async Task ClaimPendingEventsAsync_WhileAnotherInstanceHoldsTheClaim_ReturnsNothing()
    {
        // Arrange (Given) — two storages on one table stand in for two application instances
        await using var table = await TestTable.CreateAsync(Token);
        var instanceA = table.CreateStorage();
        var instanceB = table.CreateStorage();
        await instanceA.AddAsync(new OutboxTestEvent("contended"), NoHeaders, Token);

        // Act (When)
        var claimedByA = await instanceA.ClaimPendingEventsAsync(null, Lease, Token);
        var claimedByB = await instanceB.ClaimPendingEventsAsync(null, Lease, Token);
        var pendingForB = await instanceB.GetPendingEventsAsync(Token);

        // Assert (Then) — still pending work, just not handed out twice
        Assert.Single(claimedByA);
        Assert.Empty(claimedByB);
        Assert.Empty(pendingForB);
        Assert.Equal(1, await instanceB.GetPendingCountAsync(Token));
    }

    [Fact]
    public async Task ClaimPendingEventsAsync_WithMaxCount_ClaimsAtMostThatMany()
    {
        // Arrange (Given)
        await using var table = await TestTable.CreateAsync(Token, o => o.Shards = 2);
        var storage = table.CreateStorage();
        await AddManyAsync(storage, 3);

        // Act (When)
        var none = await storage.ClaimPendingEventsAsync(0, Lease, Token);
        var first = await storage.ClaimPendingEventsAsync(2, Lease, Token);
        var rest = await storage.ClaimPendingEventsAsync(2, Lease, Token);

        // Assert (Then)
        Assert.Empty(none);
        Assert.Equal(["event-0", "event-1"], first.Select(NameOf));
        Assert.Equal(["event-2"], rest.Select(NameOf));
    }

    [Fact]
    public async Task ClaimPendingEventsAsync_WithMoreClaimedEntriesThanAPageHolds_ReachesTheDueOnesBehind()
    {
        // Arrange (Given) — a page counts the entries read before the filter, so the first ones come back empty
        await using var table = await TestTable.CreateAsync(Token);
        var storage = table.CreateStorage();
        await AddManyAsync(storage, 230);
        await storage.ClaimPendingEventsAsync(225, Lease, Token);

        // Act (When)
        var claimed = await storage.ClaimPendingEventsAsync(3, Lease, Token);

        // Assert (Then)
        Assert.Equal(["event-225", "event-226", "event-227"], claimed.Select(NameOf));
    }

    [Fact]
    public async Task ClaimPendingEventsAsync_AfterTheLeaseExpires_ClaimsTheEntryAgain()
    {
        // Arrange (Given) — a processor that claimed and then crashed never marks the entry
        await using var table = await TestTable.CreateAsync(Token);
        var storage = table.CreateStorage();
        await storage.AddAsync(new OutboxTestEvent("orphaned"), NoHeaders, Token);
        var crashed = await storage.ClaimPendingEventsAsync(null, TimeSpan.Zero, Token);
        await Task.Delay(5, Token);

        // Act (When)
        var reclaimed = await storage.ClaimPendingEventsAsync(null, Lease, Token);

        // Assert (Then)
        Assert.Equal(Assert.Single(crashed).Id, Assert.Single(reclaimed).Id);
    }

    [Fact]
    public async Task ClaimPendingEventsAsync_FromConcurrentInstances_HandsEachEntryOutOnce()
    {
        // Arrange (Given)
        await using var table = await TestTable.CreateAsync(Token, o => o.Shards = 2);
        await AddManyAsync(table.CreateStorage(), 100);

        // Act (When) — each instance drains in small batches, all at once
        var instances = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            var storage = table.CreateStorage();
            var ids = new List<Guid>();
            while (true)
            {
                var batch = await storage.ClaimPendingEventsAsync(7, Lease);
                if (batch.Count == 0)
                {
                    return ids;
                }

                ids.AddRange(batch.Select(e => e.Id));
            }
        }, Token));
        var claimedIds = (await Task.WhenAll(instances)).SelectMany(ids => ids).ToList();

        // Assert (Then)
        Assert.Equal(100, claimedIds.Count);
        Assert.Equal(100, claimedIds.Distinct().Count());
    }

    [Fact]
    public async Task MarkAsFailedAsync_NotDeadLettered_ReleasesTheClaimAndCountsTheAttempt()
    {
        // Arrange (Given)
        await using var table = await TestTable.CreateAsync(Token);
        var storage = table.CreateStorage();
        await storage.AddAsync(new OutboxTestEvent("retry-me"), NoHeaders, Token);
        await storage.AddAsync(new OutboxTestEvent("untouched"), NoHeaders, Token);
        var claimed = Assert.Single(await storage.ClaimPendingEventsAsync(1, Lease, Token));

        // Act (When)
        var result = await storage.MarkAsFailedAsync(claimed.Id, "transient", deadLetter: false,
            cancellationToken: Token);
        var retried = await storage.ClaimPendingEventsAsync(1, Lease, Token);

        // Assert (Then)
        Assert.True(result.IsSuccess);
        Assert.Equal(claimed.Id, Assert.Single(retried).Id);
        Assert.Equal(1, await storage.GetAttemptCountAsync(claimed.Id, Token));
        Assert.Equal(1, await storage.GetRetryingCountAsync(Token));
        Assert.Equal(2, await storage.GetPendingCountAsync(Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MarkAsFailedAsync_AfterAnotherInstanceTookTheEntryOver_LeavesItsClaimAlone(bool deadLetter)
    {
        // Arrange (Given) — A's lease ran out while it was dispatching
        await using var table = await TestTable.CreateAsync(Token);
        var instanceA = table.CreateStorage();
        var instanceB = table.CreateStorage();
        await instanceA.AddAsync(new OutboxTestEvent("taken-over"), NoHeaders, Token);
        var id = Assert.Single(await instanceA.ClaimPendingEventsAsync(null, TimeSpan.Zero, Token)).Id;
        await Task.Delay(5, Token);
        await instanceB.ClaimPendingEventsAsync(null, Lease, Token);

        // Act (When)
        var lateFailure = await instanceA.MarkAsFailedAsync(id, "late", deadLetter, cancellationToken: Token);
        var fromAnotherInstance = await table.CreateStorage()
            .MarkAsFailedAsync(id, "never claimed", deadLetter, cancellationToken: Token);

        // Assert (Then)
        Assert.True(lateFailure.IsFailure);
        Assert.True(fromAnotherInstance.IsFailure);
        Assert.Empty(await instanceA.GetPendingEventsAsync(Token));
        Assert.Equal(0, await instanceA.GetAttemptCountAsync(id, Token));
        Assert.True((await instanceB.MarkAsFailedAsync(id, "mine", deadLetter, cancellationToken: Token)).IsSuccess);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MarkAsFailedAsync_AfterAnotherInstanceCompletedTheEntry_DoesNotBringItBack(bool deadLetter)
    {
        // Arrange (Given)
        await using var table = await TestTable.CreateAsync(Token);
        var instanceA = table.CreateStorage();
        var instanceB = table.CreateStorage();
        await instanceA.AddAsync(new OutboxTestEvent("completed"), NoHeaders, Token);
        var id = Assert.Single(await instanceA.ClaimPendingEventsAsync(null, TimeSpan.Zero, Token)).Id;
        await Task.Delay(5, Token);
        await instanceB.ClaimPendingEventsAsync(null, Lease, Token);
        await instanceB.MarkAsProcessedAsync(id, Token);

        // Act (When)
        var result = await instanceA.MarkAsFailedAsync(id, "late", deadLetter, cancellationToken: Token);

        // Assert (Then)
        Assert.True(result.IsFailure);
        Assert.Empty(await table.ReadItemsAsync(Token));
    }

    [Fact]
    public async Task MarkAsFailedAsync_DeadLettered_MovesTheEntryToTheDeadLetterQueue()
    {
        // Arrange (Given)
        await using var table = await TestTable.CreateAsync(Token, o => o.Shards = 3);
        var storage = table.CreateStorage();
        await storage.AddAsync(new OutboxTestEvent("doomed"), NoHeaders, Token);
        var claimed = Assert.Single(await storage.ClaimPendingEventsAsync(null, Lease, Token));

        // Act (When)
        var result = await storage.MarkAsFailedAsync(claimed.Id, new string('x', 5000), deadLetter: true,
            cancellationToken: Token);

        // Assert (Then)
        Assert.True(result.IsSuccess);
        Assert.Empty(await storage.ClaimPendingEventsAsync(null, TimeSpan.Zero, Token));
        Assert.Equal(claimed.Id, Assert.Single(await storage.GetDeadLetterEventsAsync(Token)).Id);
        Assert.Equal(1, await storage.GetDeadLetterCountAsync(Token));
        Assert.Equal(0, await storage.GetPendingCountAsync(Token));
        Assert.Equal(1, await storage.GetAttemptCountAsync(claimed.Id, Token));
        var item = await table.ReadItemAsync(claimed.Id, Token);
        Assert.InRange(item[OutboxAttributes.LastError].S.Length, 1, 1024);
        Assert.False(item.ContainsKey(OutboxAttributes.ClaimToken));
        Assert.False(item.ContainsKey(table.Options.TimeToLiveAttributeName));
    }

    [Fact]
    public async Task MarkAsFailedAsync_WithAnEmojiWhereTheReasonIsCut_DoesNotStoreHalfOfIt()
    {
        // Arrange (Given)
        await using var table = await TestTable.CreateAsync(Token);
        var storage = table.CreateStorage();
        await storage.AddAsync(new OutboxTestEvent("failing"), NoHeaders, Token);
        var id = Assert.Single(await storage.ClaimPendingEventsAsync(null, Lease, Token)).Id;
        var start = new string('x', 1023);

        // Act (When)
        var result = await storage.MarkAsFailedAsync(id, $"{start}\U0001F600", deadLetter: false,
            cancellationToken: Token);

        // Assert (Then)
        Assert.True(result.IsSuccess);
        Assert.Equal(start, (await table.ReadItemAsync(id, Token))[OutboxAttributes.LastError].S);
    }

    [Fact]
    public async Task MarkAsFailedAsync_DeadLetteredWithARetention_ExpiresTheEntryAfterIt()
    {
        // Arrange (Given)
        await using var table = await TestTable.CreateAsync(Token, o =>
        {
            o.DeadLetterRetention = TimeSpan.FromDays(7);
            o.TimeToLiveAttributeName = "expires";
        });
        var storage = table.CreateStorage();
        await storage.AddAsync(new OutboxTestEvent("doomed"), NoHeaders, Token);
        var id = Assert.Single(await storage.ClaimPendingEventsAsync(null, Lease, Token)).Id;

        // Act (When)
        await storage.MarkAsFailedAsync(id, "exhausted", deadLetter: true, cancellationToken: Token);

        // Assert (Then)
        var item = await table.ReadItemAsync(id, Token);
        var expiresAt = DateTimeOffset.FromUnixTimeSeconds(long.Parse(item["expires"].N));
        Assert.InRange(expiresAt - DateTimeOffset.UtcNow, TimeSpan.FromDays(6.99), TimeSpan.FromDays(7.01));
        Assert.Equal(1, await storage.GetDeadLetterCountAsync(Token));

        // DynamoDB can take days to delete an expired item, which must not show in the meantime.
        await table.SetAsync(item, "expires", new AttributeValue { N = "1000" });
        Assert.Equal(0, await storage.GetDeadLetterCountAsync(Token));
        Assert.Empty(await storage.GetDeadLetterEventsAsync(Token));
    }

    [Fact]
    public async Task MarkAsProcessedAsync_DeletesTheEntry()
    {
        // Arrange (Given)
        await using var table = await TestTable.CreateAsync(Token);
        var storage = table.CreateStorage();
        await storage.AddAsync(new OutboxTestEvent("done"), NoHeaders, Token);
        var claimed = Assert.Single(await storage.ClaimPendingEventsAsync(null, Lease, Token));

        // Act (When)
        var result = await storage.MarkAsProcessedAsync(claimed.Id, Token);

        // Assert (Then)
        Assert.True(result.IsSuccess);
        Assert.Empty(await table.ReadItemsAsync(Token));
        Assert.Null(await storage.GetOldestPendingAgeAsync(Token));
        Assert.Null(await storage.GetAttemptCountAsync(claimed.Id, Token));
    }

    [Fact]
    public async Task MarkAsProcessedAsync_AfterAnotherInstanceTookTheEntryOver_StillDeletesIt()
    {
        // Arrange (Given) — the event was handled, so nobody needs to dispatch it again
        await using var table = await TestTable.CreateAsync(Token);
        var instanceA = table.CreateStorage();
        await instanceA.AddAsync(new OutboxTestEvent("slow"), NoHeaders, Token);
        var id = Assert.Single(await instanceA.ClaimPendingEventsAsync(null, TimeSpan.Zero, Token)).Id;
        await Task.Delay(5, Token);
        await table.CreateStorage().ClaimPendingEventsAsync(null, Lease, Token);

        // Act (When)
        var result = await instanceA.MarkAsProcessedAsync(id, Token);

        // Assert (Then)
        Assert.True(result.IsSuccess);
        Assert.Empty(await table.ReadItemsAsync(Token));
    }

    [Fact]
    public async Task MarkingAnEntry_WithAnUnknownId_ReturnsFailure()
    {
        // Arrange (Given)
        await using var table = await TestTable.CreateAsync(Token);
        var storage = table.CreateStorage();

        // Act (When)
        var processed = await storage.MarkAsProcessedAsync(Guid.NewGuid(), Token);
        var failed = await storage.MarkAsFailedAsync(Guid.NewGuid(), "x", deadLetter: false, cancellationToken: Token);
        var dead = await storage.MarkAsFailedAsync(Guid.NewGuid(), "x", deadLetter: true, cancellationToken: Token);

        // Assert (Then)
        Assert.True(processed.IsFailure);
        Assert.True(failed.IsFailure);
        Assert.True(dead.IsFailure);
        Assert.Empty(await table.ReadItemsAsync(Token));
    }

    [Fact]
    public async Task GetOldestPendingAgeAsync_WithPendingEntries_ReturnsTheAgeOfTheOldest()
    {
        // Arrange (Given)
        await using var table = await TestTable.CreateAsync(Token, o => o.Shards = 4);
        var storage = table.CreateStorage();
        await storage.AddAsync(new OutboxTestEvent("oldest"), NoHeaders, Token);
        await Task.Delay(300, Token);
        await AddManyAsync(storage, 10);

        // Act (When)
        var age = await storage.GetOldestPendingAgeAsync(Token);

        // Assert (Then)
        Assert.NotNull(age);
        Assert.InRange(age.Value, TimeSpan.FromMilliseconds(290), TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task DiscardAsync_WithAnEventThisInstanceStoredTwice_RemovesBothEntries()
    {
        // Arrange (Given)
        await using var table = await TestTable.CreateAsync(Token);
        var storage = table.CreateStorage();
        var discarded = new OutboxTestEvent("taken-back");
        await storage.AddAsync(discarded, NoHeaders, Token);
        await storage.AddAsync(discarded, NoHeaders, Token);
        await storage.AddAsync(new OutboxTestEvent("taken-back"), NoHeaders, Token);

        // Act (When)
        var result = await storage.DiscardAsync([discarded, new OutboxTestEvent("never-stored")], Token);

        // Assert (Then) — the value-equal event was not discarded
        Assert.True(result.IsSuccess);
        Assert.Equal(1, await storage.GetPendingCountAsync(Token));
    }

    [Fact]
    public async Task DiscardAsync_WithAnEntryBeingDispatched_LeavesIt()
    {
        // Arrange (Given)
        await using var table = await TestTable.CreateAsync(Token);
        var storage = table.CreateStorage();
        var @event = new OutboxTestEvent("in-flight");
        await storage.AddAsync(@event, NoHeaders, Token);
        await table.CreateStorage().ClaimPendingEventsAsync(null, Lease, Token);

        // Act (When)
        var result = await storage.DiscardAsync([@event], Token);

        // Assert (Then)
        Assert.True(result.IsSuccess);
        Assert.Equal(1, await storage.GetPendingCountAsync(Token));
    }

    [Fact]
    public async Task ClearAsync_InASharedTable_RemovesOnlyTheEntriesOfTheOutbox()
    {
        // Arrange (Given) — more entries than one batch deletes, dead letters included
        await using var table = await TestTable.CreateAsync(Token, o =>
        {
            o.PartitionKeyName = "pk1";
            o.SortKeyName = "sk1";
            o.PartitionPrefix = "EVENTS";
            o.Shards = 2;
        });
        await table.Client.PutItemAsync(table.Options.TableName, new Dictionary<string, AttributeValue>
        {
            ["pk1"] = new() { S = "BOOK#1" },
            ["sk1"] = new() { S = "BOOK#1" }
        }, Token);
        var storage = table.CreateStorage();
        await AddManyAsync(storage, 60);
        var id = Assert.Single(await storage.ClaimPendingEventsAsync(1, Lease, Token)).Id;
        await storage.MarkAsFailedAsync(id, "exhausted", deadLetter: true, cancellationToken: Token);

        // Act (When)
        var result = await storage.ClearAsync(Token);

        // Assert (Then)
        Assert.True(result.IsSuccess);
        Assert.Equal("BOOK#1", Assert.Single(await table.ReadItemsAsync(Token))["pk1"].S);
    }

    /// <summary>Whether to claim, the attribute to corrupt and its value, and what the reason must name.</summary>
    public static TheoryData<bool, string, string?, string> UnreadableItems()
    {
        var data = new TheoryData<bool, string, string?, string>();
        foreach (var claim in new[] { true, false })
        {
            data.Add(claim, OutboxAttributes.Name, "Gone.OrderShipped, Gone.Assembly", "Gone.OrderShipped");
            data.Add(claim, OutboxAttributes.Payload, "{not json", "payload");
            data.Add(claim, OutboxAttributes.Payload, null, OutboxAttributes.Payload);
            data.Add(claim, OutboxAttributes.Name, null, OutboxAttributes.Name);
            data.Add(claim, OutboxAttributes.Headers, "[]", OutboxAttributes.Headers);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(UnreadableItems))]
    public async Task ReadingABatch_WithAnUnreadableItem_ReturnsTheOthersAndDeadLettersItWithItsReason(bool claim,
        string attribute,
        string? value,
        string expectedReason)
    {
        // Arrange (Given)
        await using var table = await TestTable.CreateAsync(Token);
        var storage = table.CreateStorage();
        foreach (var name in new[] { "first", "unreadable", "last" })
        {
            await storage.AddAsync(new OutboxTestEvent(name), NoHeaders, Token);
        }

        var id = (await storage.GetPendingEventsAsync(Token))[1].Id;
        await table.SetAsync(await table.ReadItemAsync(id, Token), attribute,
            value is null ? null : new AttributeValue { S = value });

        // Act (When)
        var entries = claim
            ? await storage.ClaimPendingEventsAsync(null, Lease, Token)
            : await storage.GetPendingEventsAsync(Token);

        // Assert (Then)
        Assert.Equal(["first", "last"], entries.Select(NameOf));
        Assert.Equal(1, await storage.GetDeadLetterCountAsync(Token));
        Assert.Equal(2, await storage.GetPendingCountAsync(Token));
        Assert.Equal(1, await storage.GetAttemptCountAsync(id, Token));
        Assert.Contains(expectedReason, (await table.ReadItemAsync(id, Token))[OutboxAttributes.LastError].S);
    }

    [Fact]
    public async Task ClaimPendingEventsAsync_WithAnUnreadableItemWhoseClaimExpired_DeadLettersIt()
    {
        // Arrange (Given) — claimed by an instance that could read it and stopped before completing it
        await using var table = await TestTable.CreateAsync(Token);
        var storage = table.CreateStorage();
        await storage.AddAsync(new OutboxTestEvent("event"), NoHeaders, Token);
        var id = Assert.Single(await table.CreateStorage().ClaimPendingEventsAsync(null, TimeSpan.Zero, Token)).Id;
        await table.SetAsync(await table.ReadItemAsync(id, Token), OutboxAttributes.Payload, null);

        // Act (When)
        var claimed = await storage.ClaimPendingEventsAsync(null, Lease, Token);

        // Assert (Then)
        Assert.Empty(claimed);
        Assert.Equal(0, await storage.GetPendingCountAsync(Token));
        Assert.Equal(1, await storage.GetDeadLetterCountAsync(Token));
    }

    [Fact]
    public async Task ClaimPendingEventsAsync_WithASortKeyThatIsNotAnId_DeadLettersTheItem()
    {
        // Arrange (Given) — the copy sorts first, so it would block the entry behind it
        await using var table = await TestTable.CreateAsync(Token);
        var storage = table.CreateStorage();
        await storage.AddAsync(new OutboxTestEvent("event"), NoHeaders, Token);
        var copy = Assert.Single(await table.ReadItemsAsync(Token));
        await table.SetAsync(copy, table.Options.SortKeyName, new AttributeValue { S = "!not-an-id" });

        // Act (When)
        var claimed = await storage.ClaimPendingEventsAsync(null, Lease, Token);

        // Assert (Then)
        Assert.Equal("event", NameOf(Assert.Single(claimed)));
        var dead = Assert.Single(await table.ReadItemsAsync(Token),
            item => item[table.Options.SortKeyName].S == "!not-an-id");
        Assert.Contains("'!not-an-id' is not the id of an entry", dead[OutboxAttributes.LastError].S);
        Assert.Equal(1, await storage.GetDeadLetterCountAsync(Token));
    }

    [Fact]
    public async Task ClaimPendingEventsAsync_WithMaxCountAndUnreadableItemsFirst_FillsTheBatchWithReadableOnes()
    {
        // Arrange (Given) — a batch cut short would make the dispatcher wait a full polling interval
        await using var table = await TestTable.CreateAsync(Token);
        var storage = table.CreateStorage();
        for (var i = 0; i < 3; i++)
        {
            await storage.AddAsync(new UnreadableTestEvent(), NoHeaders, Token);
        }

        await AddManyAsync(storage, 3);

        // Act (When)
        var claimed = await storage.ClaimPendingEventsAsync(2, Lease, Token);

        // Assert (Then) — and no more than asked for, so the third stays claimable
        Assert.Equal(["event-0", "event-1"], claimed.Select(NameOf));
        Assert.Equal(3, await storage.GetDeadLetterCountAsync(Token));
        Assert.Single(await storage.GetPendingEventsAsync(Token));
    }

    [Fact]
    public async Task ClaimPendingEventsAsync_WithAZeroLeaseAndAnUnreadableItem_ReturnsEachEntryOnce()
    {
        // Arrange (Given) — a lease that is already over leaves the readable entry claimable by the same call
        await using var table = await TestTable.CreateAsync(Token);
        var storage = table.CreateStorage();
        await AddManyAsync(storage, 1);
        await storage.AddAsync(new UnreadableTestEvent(), NoHeaders, Token);

        // Act (When)
        var claimed = await storage.ClaimPendingEventsAsync(5, TimeSpan.Zero, Token);

        // Assert (Then)
        Assert.Equal("event-0", NameOf(Assert.Single(claimed)));
        Assert.Equal(1, await storage.GetDeadLetterCountAsync(Token));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadingABatch_WhenAnotherProcessClaimsTheUnreadableItemMeanwhile_LeavesItAlone(bool claim)
    {
        // Arrange (Given)
        await using var table = await TestTable.CreateAsync(Token);
        var storage = table.CreateStorage();
        await storage.AddAsync(new UnreadableTestEvent(), NoHeaders, Token);
        var item = Assert.Single(await table.ReadItemsAsync(Token));
        item[OutboxAttributes.ClaimToken] = new AttributeValue { S = "other" };
        var until = DateTimeOffset.UtcNow.Add(Lease).ToUnixTimeMilliseconds().ToString();
        UnreadableTestEvent.OnDeserializing = () =>
            Run(() => table.SetAsync(item, OutboxAttributes.VisibleAt, new AttributeValue { N = until }));

        // Act (When)
        var entries = claim
            ? await storage.ClaimPendingEventsAsync(null, Lease, Token)
            : await storage.GetPendingEventsAsync(Token);

        // Assert (Then)
        Assert.Empty(entries);
        Assert.Equal(0, await storage.GetDeadLetterCountAsync(Token));
        Assert.Equal("other", Assert.Single(await table.ReadItemsAsync(Token))[OutboxAttributes.ClaimToken].S);
    }

    [Fact]
    public async Task ClaimPendingEventsAsync_CanceledWhileReading_PropagatesAndDeadLettersNothing()
    {
        // Arrange (Given)
        await using var table = await TestTable.CreateAsync(Token);
        var storage = table.CreateStorage();
        await storage.AddAsync(new UnreadableTestEvent(), NoHeaders, Token);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        UnreadableTestEvent.OnDeserializing = cancellation.Cancel;

        // Act (When)
        var act = async () => await storage.ClaimPendingEventsAsync(null, Lease, cancellation.Token);

        // Assert (Then)
        await Assert.ThrowsAnyAsync<OperationCanceledException>(act);
        Assert.Equal(0, await storage.GetDeadLetterCountAsync(Token));
    }

    [Fact]
    public async Task ClaimPendingEventsAsync_WhenNoEventCanBeRead_PropagatesAndClaimsNothing()
    {
        // Arrange (Given) — an exception from the serializer means a configuration error
        await using var table = await TestTable.CreateAsync(Token);
        await table.CreateStorage().AddAsync(new OutboxTestEvent("kept"), NoHeaders, Token);
        var broken = new DynamoDbEventOutboxStorage(table.Client, new DynamoDbOutboxTransaction(),
            table.Options, new BrokenSerializer());

        // Act (When)
        var act = async () => await broken.ClaimPendingEventsAsync(null, Lease, Token);

        // Assert (Then)
        await Assert.ThrowsAsync<InvalidOperationException>(act);
        Assert.Single(await table.CreateStorage().GetPendingEventsAsync(Token));
    }

    [Fact]
    public async Task GetDeadLetterEventsAsync_WithAnUnreadableItem_LogsItAndCountsIt()
    {
        // Arrange (Given)
        await using var table = await TestTable.CreateAsync(Token);
        var logger = new RecordingLogger();
        var storage = table.CreateStorage(logger);
        await storage.AddAsync(new UnreadableTestEvent(), NoHeaders, Token);
        await storage.ClaimPendingEventsAsync(null, Lease, Token);

        // Act (When)
        var deadLetters = await storage.GetDeadLetterEventsAsync(Token);

        // Assert (Then) — the count still reveals the item left out of the list
        Assert.Empty(deadLetters);
        Assert.Equal(1, await storage.GetDeadLetterCountAsync(Token));
        Assert.Equal([LogLevel.Error, LogLevel.Warning], logger.Entries.Select(e => e.Level));
        Assert.Contains("cannot be read back", logger.Entries[0].Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AddAsync_WithTheDocumentedRegistration_StoresTheEventNameAndReadsItBack(bool withLogging)
    {
        // Arrange (Given)
        await using var table = await TestTable.CreateAsync(Token);
        var services = new ServiceCollection();
        if (withLogging)
        {
            services.AddLogging();
        }

        Register(services, table);
        services.AddSynapse(cfg =>
        {
            cfg.SetEventOutboxStorage<DynamoDbEventOutboxStorage>();
            cfg.RegisterEventHandler<NamedTestEventHandler, NamedTestEvent>();
        });
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var storage = scope.ServiceProvider.GetRequiredService<IEventOutboxStorage>();

        // Act (When)
        await storage.AddAsync(new NamedTestEvent("stored"), NoHeaders, Token);
        var pending = await storage.GetPendingEventsAsync(Token);

        // Assert (Then)
        Assert.Equal(new NamedTestEvent("stored"), Assert.Single(pending).Event);
        Assert.Equal("tests.named", Assert.Single(await table.ReadItemsAsync(Token))[OutboxAttributes.Name].S);
    }

    [Fact]
    public async Task AddSynapse_WithTheOutboxDispatcher_DispatchesStoredEvents()
    {
        // Arrange (Given)
        await using var table = await TestTable.CreateAsync(Token);
        var received = new ConcurrentQueue<string>();
        var services = new ServiceCollection().AddLogging();
        services.AddSingleton(received);
        Register(services, table);
        services.AddSynapse(cfg =>
        {
            cfg.SetEventOutboxStorage<DynamoDbEventOutboxStorage>();
            cfg.RegisterEventHandler<RecordingHandler, OutboxTestEvent>();
            cfg.AddOutboxDispatcher(o => o.PollingInterval = TimeSpan.FromMilliseconds(20));
        });
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await using (var scope = provider.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<IEmitter>()
                .EmitAsync(new OutboxTestEvent("from-dynamodb"), EmitMode.Outbox, Token);
        }

        // Act (When)
        var hostedServices = provider.GetServices<IHostedService>().ToList();
        foreach (var service in hostedServices)
        {
            await service.StartAsync(Token);
        }

        // Waits for the entry to be marked processed, not just handled: stopping in between cancels the mark.
        var storage = table.CreateStorage();
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while ((received.IsEmpty || await storage.GetPendingCountAsync(Token) > 0) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20, Token);
        }

        foreach (var service in hostedServices)
        {
            await service.StopAsync(Token);
        }

        // Assert (Then)
        Assert.Equal(["from-dynamodb"], received);
        Assert.Equal(0, await storage.GetPendingCountAsync(Token));
    }

    private static void Register(IServiceCollection services, TestTable table)
    {
        // Registered as an instance, so that the container does not dispose the client of the table.
        services.AddSingleton(table.Client);
        services.AddDynamoDbEventOutbox(o => o.TableName = table.Options.TableName);
    }

    private static async Task AddManyAsync(DynamoDbEventOutboxStorage storage, int count)
    {
        for (var i = 0; i < count; i++)
        {
            await storage.AddAsync(new OutboxTestEvent($"event-{i}"), NoHeaders, Token);
        }
    }

    private static string NameOf(OutboxEntry entry)
    {
        return Assert.IsType<OutboxTestEvent>(entry.Event).Name;
    }

    private static void Run(Func<Task> action)
    {
        // Deserialization is synchronous, so its hook has to block; Task.Run keeps it off the test's own context.
        Task.Run(action).GetAwaiter().GetResult();
    }

    private sealed class BrokenSerializer : IOutboxEventSerializer
    {
        public SerializedEvent Serialize<TEvent>(TEvent @event) where TEvent : class, IEvent
        {
            throw new InvalidOperationException("misconfigured");
        }

        public Result<IEvent> Deserialize(string name, string payload)
        {
            throw new InvalidOperationException("misconfigured");
        }
    }

    private sealed class NamedTestEventHandler : IEventHandler<NamedTestEvent>
    {
        public ValueTask<Result> HandleAsync(NamedTestEvent @event, CancellationToken cancellationToken = default)
        {
            return new ValueTask<Result>(Result.Success());
        }
    }

    private sealed class RecordingHandler(ConcurrentQueue<string> received) : IEventHandler<OutboxTestEvent>
    {
        public ValueTask<Result> HandleAsync(OutboxTestEvent @event, CancellationToken cancellationToken = default)
        {
            received.Enqueue(@event.Name);
            return new ValueTask<Result>(Result.Success());
        }
    }
}

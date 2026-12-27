using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using UnambitiousFx.Functional;
using UnambitiousFx.Synapse.Abstractions;

namespace UnambitiousFx.Synapse.Outbox.DynamoDb;

/// <summary>
///     Persists outbox entries in a DynamoDB table, which can be the application's own.
/// </summary>
/// <remarks>
///     <para>
///         Register it with <see cref="ServiceCollectionExtensions.AddDynamoDbEventOutbox" /> and make it the active
///         storage with <c>ISynapseConfig.SetEventOutboxStorage&lt;DynamoDbEventOutboxStorage&gt;()</c>.
///     </para>
///     <para>
///         Pending entries live in partitions of their own, one per shard, sorted by age. They are read with strongly
///         consistent queries, never a scan or an index, so an entry can be dispatched as soon as it is stored. A
///         completed entry is deleted, and a dead-lettered one moves to another partition, out of the way of the polls.
///     </para>
///     <para>
///         An entry waiting for a retry, or claimed by another instance, stays in its partition: every poll reads it
///         and DynamoDB bills that read.
///     </para>
///     <para>
///         An instance remembers the claims it takes, so mark an entry with the instance that claimed it. Synapse does.
///     </para>
/// </remarks>
public sealed class DynamoDbEventOutboxStorage : IEventOutboxStorage, IDiscardableOutboxStorage, IClaimableOutboxStorage
{
    // An item cannot exceed 400 KB. The margin is for its keys and for what claims and failures add: an entry that
    // could no longer be updated could be neither completed nor dead-lettered.
    private const int MaxContentBytes = 380 * 1024;
    private const int MaxReasonLength = 1024;
    private const int MaxParallelClaims = 25;
    private const int MinPageSize = 100;
    private const int MaxDeletesPerBatch = 25;
    private const int MaxClearAttempts = 8;

    // The token of each claim this instance holds. MarkAsFailedAsync requires it, so that an instance whose lease ran
    // out cannot release the claim of the one that took the entry over.
    private readonly ConcurrentDictionary<Guid, string> _claims = new();
    private readonly IAmazonDynamoDB _client;
    private readonly ILogger _logger;
    private readonly DynamoDbOutboxOptions _options;
    private readonly IOutboxEventSerializer _serializer;

    // Maps an event instance (by reference) to every entry this storage instance wrote for it, for DiscardAsync.
    private readonly Dictionary<IEvent, List<Guid>> _storedByReference = new(ReferenceEqualityComparer.Instance);
    private readonly DynamoDbOutboxTransaction _transaction;

    /// <summary>
    ///     Initializes the storage.
    /// </summary>
    /// <param name="client">Sends the requests.</param>
    /// <param name="transaction">The scope's transaction, which <see cref="AddAsync{TEvent}" /> joins when enlisted.</param>
    /// <param name="options">The table and the location of the entries in it.</param>
    /// <param name="serializer">Converts events to and from their stored form.</param>
    /// <param name="logger">Logs the entries that cannot be read. Optional.</param>
    public DynamoDbEventOutboxStorage(IAmazonDynamoDB client,
        DynamoDbOutboxTransaction transaction,
        DynamoDbOutboxOptions options,
        IOutboxEventSerializer serializer,
        ILogger<DynamoDbEventOutboxStorage>? logger = null)
    {
        _client = client;
        _transaction = transaction;
        _options = options;
        _serializer = serializer;
        _logger = logger ?? NullLogger<DynamoDbEventOutboxStorage>.Instance;
    }

    /// <inheritdoc />
    /// <remarks>
    ///     While a list is enlisted in the scope's <see cref="DynamoDbOutboxTransaction" />, the write is added to it and
    ///     success only means that; otherwise the entry is written at once. Fails when the event and its headers exceed
    ///     380 KB, because DynamoDB limits an item to 400 KB.
    /// </remarks>
    public async ValueTask<Result> AddAsync<TEvent>(TEvent @event,
        IReadOnlyDictionary<string, string> headers,
        CancellationToken cancellationToken = default)
        where TEvent : class, IEvent
    {
        var (name, payload) = _serializer.Serialize(@event);
        var size = Encoding.UTF8.GetByteCount(payload) +
                   headers.Sum(h => Encoding.UTF8.GetByteCount(h.Key) + Encoding.UTF8.GetByteCount(h.Value));
        if (size > MaxContentBytes)
        {
            return Result.Failure(
                $"The event '{name}' takes {size} bytes with its headers, more than the {MaxContentBytes} that fit in " +
                "a DynamoDB item. Store its content elsewhere and emit a reference to it.");
        }

        var id = OutboxId.Create(DateTimeOffset.UtcNow, Random.Shared.Next(_options.Shards));
        var item = PendingKey(id);
        item[OutboxAttributes.Name] = Text(name);
        item[OutboxAttributes.Payload] = Text(payload);
        item[OutboxAttributes.Headers] = new AttributeValue
        {
            M = headers.ToDictionary(h => h.Key, h => Text(h.Value)),
            IsMSet = true
        };
        item[OutboxAttributes.Attempts] = Number(0);
        item[OutboxAttributes.VisibleAt] = Number(0);

        // Not remembered for DiscardAsync: whether the entry exists is up to the application's transaction alone.
        if (_transaction.Current is { } items)
        {
            items.Add(new TransactWriteItem { Put = new Put { TableName = _options.TableName, Item = item } });
            return Result.Success();
        }

        try
        {
            await _client.PutItemAsync(new PutItemRequest { TableName = _options.TableName, Item = item },
                cancellationToken);
        }
        catch (Exception ex) when (IsRequestFailure(ex))
        {
            return Result.Failure(ex.Message);
        }

        lock (_storedByReference)
        {
            if (!_storedByReference.TryGetValue(@event, out var ids))
            {
                ids = [];
                _storedByReference[@event] = ids;
            }

            ids.Add(id);
        }

        return Result.Success();
    }

    /// <inheritdoc />
    /// <remarks>
    ///     An entry that cannot be read (its name is unknown, or its payload or headers do not deserialize) is moved to
    ///     the dead-letter queue with the reason and logged as an error; the other entries are returned.
    /// </remarks>
    public async ValueTask<IReadOnlyList<OutboxEntry>> GetPendingEventsAsync(
        CancellationToken cancellationToken = default)
    {
        var entries = new List<OutboxEntry>();
        await foreach (var entry in ReadDueEntriesAsync(null, cancellationToken))
        {
            entries.Add(entry);
        }

        return entries;
    }

    /// <inheritdoc />
    /// <remarks>
    ///     <para>
    ///         Each entry is claimed by a conditional update of its own, and one that another instance claims first is
    ///         skipped. The queries go on until the batch is full or there is nothing left to read, so a batch cut short
    ///         does mean the end of the backlog. An entry that cannot be read is dead-lettered as in
    ///         <see cref="GetPendingEventsAsync" />.
    ///     </para>
    ///     <para>
    ///         When a request fails after some entries were claimed, those are returned and the error is logged: dropping
    ///         them would delay them until their lease expires.
    ///     </para>
    /// </remarks>
    public async ValueTask<IReadOnlyList<OutboxEntry>> ClaimPendingEventsAsync(int? maxCount,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default)
    {
        var claimed = new List<OutboxEntry>();
        if (maxCount <= 0)
        {
            return claimed;
        }

        var candidates = new List<OutboxEntry>();
        try
        {
            await foreach (var entry in ReadDueEntriesAsync(maxCount, cancellationToken))
            {
                candidates.Add(entry);
                if (candidates.Count < MaxParallelClaims &&
                    claimed.Count + candidates.Count < (maxCount ?? int.MaxValue))
                {
                    continue;
                }

                await ClaimAsync(candidates, claimed, leaseDuration, cancellationToken);
                candidates.Clear();
                if (claimed.Count >= maxCount)
                {
                    return claimed;
                }
            }

            await ClaimAsync(candidates, claimed, leaseDuration, cancellationToken);
        }
        catch (Exception ex) when (IsRequestFailure(ex) && claimed.Count > 0)
        {
            _logger.LogWarning(ex, "Claiming outbox items stopped after {EntryCount} of them", claimed.Count);
        }

        return claimed;
    }

    /// <inheritdoc />
    /// <remarks>
    ///     Deletes the entry, even if its lease has run out and another instance has claimed it since: the event has been
    ///     handled, so it does not need to be dispatched again.
    /// </remarks>
    public async ValueTask<Result> MarkAsProcessedAsync(Guid id, CancellationToken cancellationToken = default)
    {
        try
        {
            await _client.DeleteItemAsync(new DeleteItemRequest
            {
                TableName = _options.TableName,
                Key = PendingKey(id),
                ConditionExpression = "attribute_exists(#pk)",
                ExpressionAttributeNames = new Dictionary<string, string> { ["#pk"] = _options.PartitionKeyName }
            }, cancellationToken);
        }
        catch (ConditionalCheckFailedException)
        {
            _claims.TryRemove(id, out _);
            return Result.Failure($"Outbox item '{id}' was not found in the outbox storage");
        }
        catch (Exception ex) when (IsRequestFailure(ex))
        {
            return Result.Failure(ex.Message);
        }

        _claims.TryRemove(id, out _);
        return Result.Success();
    }

    /// <inheritdoc />
    /// <remarks>
    ///     Fails without changing anything when another instance has completed the entry or holds a claim on it. The
    ///     stored reason is cut to 1,024 characters.
    /// </remarks>
    public async ValueTask<Result> MarkAsFailedAsync(Guid id,
        string reason,
        bool deadLetter,
        DateTimeOffset? nextAttemptAt = null,
        CancellationToken cancellationToken = default)
    {
        bool marked;
        try
        {
            marked = deadLetter
                ? await DeadLetterAsync(id, reason, cancellationToken)
                : await RescheduleAsync(id, reason, nextAttemptAt, cancellationToken);
        }
        catch (Exception ex) when (IsRequestFailure(ex))
        {
            return Result.Failure(ex.Message);
        }

        _claims.TryRemove(id, out _);
        return marked
            ? Result.Success()
            : Result.Failure(
                $"Outbox item '{id}' was not found in the outbox storage, or another instance has claimed it");
    }

    /// <inheritdoc />
    /// <remarks>
    ///     Deletes the pending and dead-lettered entries of the configured shards, and no other item of the table. It
    ///     reads them all first. Entries stored in the meantime may remain.
    /// </remarks>
    public async ValueTask<Result> ClearAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            foreach (var partition in Partitions(PendingPartition).Concat(Partitions(DeadLetterPartition)))
            {
                var query = Query(partition);
                query.ProjectionExpression = "#pk, #sk";
                query.ExpressionAttributeNames["#sk"] = _options.SortKeyName;
                await foreach (var page in ReadPagesAsync(query, cancellationToken))
                {
                    foreach (var keys in (page.Items ?? []).Chunk(MaxDeletesPerBatch))
                    {
                        if (!await DeleteAsync(keys, cancellationToken))
                        {
                            return Result.Failure("DynamoDB kept refusing to delete some of the outbox items");
                        }
                    }
                }
            }

            return Result.Success();
        }
        catch (Exception ex) when (IsRequestFailure(ex))
        {
            return Result.Failure(ex.Message);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    ///     Returns the entries that can be read. The others are left out and logged as a warning. They still count in
    ///     <see cref="GetDeadLetterCountAsync" />, and their reason stays in their <c>outbox_error</c> attribute.
    /// </remarks>
    public async ValueTask<IReadOnlyList<OutboxEntry>> GetDeadLetterEventsAsync(
        CancellationToken cancellationToken = default)
    {
        var entries = new List<OutboxEntry>();
        foreach (var partition in Partitions(DeadLetterPartition))
        {
            await foreach (var page in ReadPagesAsync(UnexpiredDeadLetters(partition), cancellationToken))
            {
                foreach (var item in page.Items ?? [])
                {
                    if (TryReadEntry(item, out var reason) is { } entry)
                    {
                        entries.Add(entry);
                        continue;
                    }

                    _logger.LogWarning(
                        "Outbox item {OutboxItemId} is dead-lettered but left out of the list because it cannot be " +
                        "read: {Reason}", SortKeyOf(item), reason);
                }
            }
        }

        entries.Sort(static (left, right) => string.CompareOrdinal(left.Id.ToString(), right.Id.ToString()));
        return entries;
    }

    /// <inheritdoc />
    public async ValueTask<int?> GetAttemptCountAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var item = await GetAsync(PendingKey(id), cancellationToken) ??
                   await GetAsync(DeadLetterKey(id), cancellationToken);
        return item is null ? null : AttemptsOf(item);
    }

    /// <inheritdoc />
    /// <remarks>
    ///     DynamoDB has no cheaper count than reading the entries, which costs one read unit per 8 KB.
    /// </remarks>
    public ValueTask<int> GetPendingCountAsync(CancellationToken cancellationToken = default)
    {
        return CountAsync(Partitions(PendingPartition).Select(Query), cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    ///     Costs as much as <see cref="GetPendingCountAsync" />: DynamoDB reads every pending entry to find these.
    /// </remarks>
    public ValueTask<int> GetRetryingCountAsync(CancellationToken cancellationToken = default)
    {
        return CountAsync(Partitions(PendingPartition).Select(partition =>
        {
            var query = Query(partition);
            query.FilterExpression = "#attempts > :zero";
            query.ExpressionAttributeNames["#attempts"] = OutboxAttributes.Attempts;
            query.ExpressionAttributeValues[":zero"] = Number(0);
            return query;
        }), cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    ///     Leaves out the entries whose retention is over, which DynamoDB can take days to delete.
    /// </remarks>
    public ValueTask<int> GetDeadLetterCountAsync(CancellationToken cancellationToken = default)
    {
        return CountAsync(Partitions(DeadLetterPartition).Select(UnexpiredDeadLetters), cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<TimeSpan?> GetOldestPendingAgeAsync(CancellationToken cancellationToken = default)
    {
        var responses = await Task.WhenAll(Partitions(PendingPartition).Select(partition =>
        {
            var query = Query(partition);
            query.Limit = 1;
            return _client.QueryAsync(query, cancellationToken);
        }));

        DateTimeOffset? oldest = null;
        foreach (var item in responses.SelectMany(response => response.Items ?? []))
        {
            if (Guid.TryParse(SortKeyOf(item), out var id) &&
                OutboxId.GetCreatedAt(id) is var createdAt && !(createdAt >= oldest))
            {
                oldest = createdAt;
            }
        }

        return DateTimeOffset.UtcNow - oldest;
    }

    /// <inheritdoc />
    /// <remarks>
    ///     Only takes back entries written on their own, outside an enlisted transaction. An entry that is being
    ///     dispatched is left alone.
    /// </remarks>
    public async ValueTask<Result> DiscardAsync(IReadOnlyCollection<IEvent> events,
        CancellationToken cancellationToken = default)
    {
        var ids = new List<Guid>();
        lock (_storedByReference)
        {
            foreach (var @event in events)
            {
                if (_storedByReference.TryGetValue(@event, out var storedIds))
                {
                    ids.AddRange(storedIds);
                }
            }
        }

        try
        {
            foreach (var id in ids)
            {
                await DiscardAsync(id, cancellationToken);
            }

            return Result.Success();
        }
        catch (Exception ex) when (IsRequestFailure(ex))
        {
            return Result.Failure(ex.Message);
        }
    }

    private async Task DiscardAsync(Guid id, CancellationToken cancellationToken)
    {
        try
        {
            await _client.DeleteItemAsync(new DeleteItemRequest
            {
                TableName = _options.TableName,
                Key = PendingKey(id),
                ConditionExpression = "attribute_not_exists(#claim)",
                ExpressionAttributeNames = new Dictionary<string, string> { ["#claim"] = OutboxAttributes.ClaimToken }
            }, cancellationToken);
        }
        catch (ConditionalCheckFailedException)
        {
            // Claimed since it was stored, so it is being dispatched.
        }
    }

    /// <summary>
    ///     Claims the candidates in parallel and adds those obtained to <paramref name="claimed" />, in order, even when
    ///     the request of another one fails.
    /// </summary>
    private async Task ClaimAsync(List<OutboxEntry> candidates,
        List<OutboxEntry> claimed,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        var claims = candidates.Select(entry => TryClaimAsync(entry.Id, leaseDuration, cancellationToken)).ToArray();
        try
        {
            await Task.WhenAll(claims);
        }
        finally
        {
            for (var index = 0; index < claims.Length; index++)
            {
                if (claims[index] is { IsCompletedSuccessfully: true, Result: true })
                {
                    claimed.Add(candidates[index]);
                }
            }
        }
    }

    private async Task<bool> TryClaimAsync(Guid id, TimeSpan leaseDuration, CancellationToken cancellationToken)
    {
        var token = Guid.NewGuid().ToString();
        var now = DateTimeOffset.UtcNow;
        try
        {
            await _client.UpdateItemAsync(new UpdateItemRequest
            {
                TableName = _options.TableName,
                Key = PendingKey(id),
                UpdateExpression = "SET #visible = :until, #claim = :token",
                ConditionExpression = "#visible <= :now",
                ExpressionAttributeNames = new Dictionary<string, string>
                {
                    ["#visible"] = OutboxAttributes.VisibleAt,
                    ["#claim"] = OutboxAttributes.ClaimToken
                },
                ExpressionAttributeValues = new Dictionary<string, AttributeValue>
                {
                    [":now"] = Milliseconds(now),
                    [":until"] = Milliseconds(now + leaseDuration),
                    [":token"] = Text(token)
                },
                ReturnValuesOnConditionCheckFailure = ReturnValuesOnConditionCheckFailure.ALL_OLD
            }, cancellationToken);
        }
        catch (ConditionalCheckFailedException ex)
        {
            // The client sends a request again when its response is lost. The entry then already carries this token.
            if (ex.Item is null || !ex.Item.TryGetValue(OutboxAttributes.ClaimToken, out var current) ||
                current.S != token)
            {
                return false;
            }
        }
        catch (TransactionConflictException)
        {
            // Another instance is moving the entry to the dead-letter queue.
            return false;
        }

        _claims[id] = token;
        return true;
    }

    private async Task<bool> RescheduleAsync(Guid id,
        string reason,
        DateTimeOffset? nextAttemptAt,
        CancellationToken cancellationToken)
    {
        var condition = HeldByThisInstance(id);
        condition.Names["#visible"] = OutboxAttributes.VisibleAt;
        condition.Names["#attempts"] = OutboxAttributes.Attempts;
        condition.Names["#error"] = OutboxAttributes.LastError;
        condition.Values[":next"] = nextAttemptAt is { } next ? Milliseconds(next) : Number(0);
        condition.Values[":one"] = Number(1);
        condition.Values[":error"] = Text(Shorten(reason));
        try
        {
            await _client.UpdateItemAsync(new UpdateItemRequest
            {
                TableName = _options.TableName,
                Key = PendingKey(id),
                UpdateExpression = "SET #visible = :next, #error = :error ADD #attempts :one REMOVE #claim",
                ConditionExpression = condition.Expression,
                ExpressionAttributeNames = condition.Names,
                ExpressionAttributeValues = condition.Values
            }, cancellationToken);
            return true;
        }
        catch (ConditionalCheckFailedException)
        {
            return false;
        }
    }

    private async Task<bool> DeadLetterAsync(Guid id, string reason, CancellationToken cancellationToken)
    {
        return await GetAsync(PendingKey(id), cancellationToken) is { } item &&
               await MoveToDeadLettersAsync(item, reason, HeldByThisInstance(id), cancellationToken);
    }

    /// <summary>
    ///     Moves an entry to the dead-letter partition of its shard, provided the condition holds.
    /// </summary>
    /// <returns><see langword="false" /> when another instance has completed or claimed the entry.</returns>
    private async Task<bool> MoveToDeadLettersAsync(Dictionary<string, AttributeValue> item,
        string reason,
        Condition condition,
        CancellationToken cancellationToken)
    {
        var partition = item[_options.PartitionKeyName].S;
        var dead = new Dictionary<string, AttributeValue>(item)
        {
            [_options.PartitionKeyName] =
                Text(DeadLetterPartition(int.Parse(partition.AsSpan(partition.LastIndexOf('#') + 1),
                    CultureInfo.InvariantCulture))),
            [OutboxAttributes.Attempts] = Number(AttemptsOf(item) + 1),
            [OutboxAttributes.LastError] = Text(Shorten(reason))
        };
        dead.Remove(OutboxAttributes.ClaimToken);
        dead.Remove(OutboxAttributes.VisibleAt);
        if (_options.DeadLetterRetention is { } retention)
        {
            dead[_options.TimeToLiveAttributeName] = Number((DateTimeOffset.UtcNow + retention).ToUnixTimeSeconds());
        }

        try
        {
            await _client.TransactWriteItemsAsync(new TransactWriteItemsRequest
            {
                TransactItems =
                [
                    new TransactWriteItem
                    {
                        Delete = new Delete
                        {
                            TableName = _options.TableName,
                            Key = new Dictionary<string, AttributeValue>
                            {
                                [_options.PartitionKeyName] = item[_options.PartitionKeyName],
                                [_options.SortKeyName] = item[_options.SortKeyName]
                            },
                            ConditionExpression = condition.Expression,
                            ExpressionAttributeNames = condition.Names,
                            ExpressionAttributeValues = condition.Values
                        }
                    },
                    new TransactWriteItem { Put = new Put { TableName = _options.TableName, Item = dead } }
                ]
            }, cancellationToken);
            return true;
        }
        catch (TransactionCanceledException ex) when (ex.CancellationReasons is { } reasons &&
                                                      reasons.Any(r =>
                                                          r.Code is "ConditionalCheckFailed" or "TransactionConflict"))
        {
            return false;
        }
    }

    /// <summary>
    ///     The condition under which this instance may release an entry: it still has the claim taken by this instance or,
    ///     if there was none, nobody holds it.
    /// </summary>
    private Condition HeldByThisInstance(Guid id)
    {
        var names = new Dictionary<string, string> { ["#claim"] = OutboxAttributes.ClaimToken };
        if (_claims.TryGetValue(id, out var token))
        {
            return new Condition("#claim = :token", names,
                new Dictionary<string, AttributeValue> { [":token"] = Text(token) });
        }

        names["#visible"] = OutboxAttributes.VisibleAt;
        return new Condition("attribute_exists(#visible) AND (attribute_not_exists(#claim) OR #visible <= :now)", names,
            new Dictionary<string, AttributeValue> { [":now"] = Milliseconds(DateTimeOffset.UtcNow) });
    }

    /// <summary>
    ///     Reads the entries that are due and claimed by nobody, oldest first across the shards, and dead-letters the
    ///     ones that cannot be read. It never comes back to an entry.
    /// </summary>
    private async IAsyncEnumerable<OutboxEntry> ReadDueEntriesAsync(int? maxCount,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var now = Milliseconds(DateTimeOffset.UtcNow);
        var shards = Partitions(PendingPartition).Select(partition =>
        {
            var query = Query(partition);
            query.ConsistentRead = true;
            query.FilterExpression = "#visible <= :now";
            query.ExpressionAttributeNames["#visible"] = OutboxAttributes.VisibleAt;
            query.ExpressionAttributeValues[":now"] = now;
            // Counts the entries read, not the ones that pass the filter: a small batch does not read a whole
            // megabyte, nor needs a request per handful of entries to get past those waiting for a retry.
            query.Limit = maxCount is { } count ? Math.Max(count, MinPageSize) : null;
            return new Shard(query);
        }).ToArray();

        while (true)
        {
            await Task.WhenAll(shards.Select(shard => shard.FillAsync(_client, cancellationToken)));
            var next = shards.Where(shard => shard.Items.Count > 0)
                .MinBy(shard => SortKeyOf(shard.Items.Peek()), StringComparer.Ordinal);
            if (next is null)
            {
                yield break;
            }

            var item = next.Items.Dequeue();
            if (TryReadEntry(item, out var reason) is { } entry)
            {
                yield return entry;
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (await MoveToDeadLettersAsync(item, reason, Unchanged(item), cancellationToken))
            {
                _logger.LogError(
                    "Outbox item {OutboxItemId} cannot be read and was moved to the dead-letter queue: {Reason}",
                    SortKeyOf(item), reason);
            }
        }
    }

    /// <summary>
    ///     The condition that nobody has claimed, released or completed an entry since it was read.
    /// </summary>
    private static Condition Unchanged(Dictionary<string, AttributeValue> item)
    {
        var condition = new Condition("#visible = :visible AND attribute_not_exists(#claim)",
            new Dictionary<string, string>
            {
                ["#visible"] = OutboxAttributes.VisibleAt,
                ["#claim"] = OutboxAttributes.ClaimToken
            },
            new Dictionary<string, AttributeValue> { [":visible"] = item[OutboxAttributes.VisibleAt] });
        if (!item.TryGetValue(OutboxAttributes.ClaimToken, out var token))
        {
            return condition;
        }

        condition.Values[":token"] = token;
        return condition with { Expression = "#visible = :visible AND #claim = :token" };
    }

    /// <summary>
    ///     Rehydrates a stored item, or returns <see langword="null" /> and why when its content cannot be read.
    /// </summary>
    private OutboxEntry? TryReadEntry(Dictionary<string, AttributeValue> item, out string reason)
    {
        reason = string.Empty;
        if (!Guid.TryParse(SortKeyOf(item), out var id))
        {
            reason = $"The sort key '{SortKeyOf(item)}' is not the id of an entry";
            return null;
        }

        if (item.GetValueOrDefault(OutboxAttributes.Name)?.S is not { } name)
        {
            reason = $"The attribute '{OutboxAttributes.Name}' is missing or is not a string";
            return null;
        }

        if (item.GetValueOrDefault(OutboxAttributes.Payload)?.S is not { } payload)
        {
            reason = $"The attribute '{OutboxAttributes.Payload}' is missing or is not a string";
            return null;
        }

        if (item.GetValueOrDefault(OutboxAttributes.Headers) is not { IsMSet: true, M: { } storedHeaders })
        {
            reason = $"The attribute '{OutboxAttributes.Headers}' is missing or is not a map";
            return null;
        }

        if (!_serializer.Deserialize(name, payload).TryGet(out var @event, out var failure))
        {
            reason = failure.Message;
            return null;
        }

        var headers = new Dictionary<string, string>(storedHeaders.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in storedHeaders)
        {
            headers[key] = value.S ?? string.Empty;
        }

        return new OutboxEntry(id, @event, headers);
    }

    private async Task<bool> DeleteAsync(IEnumerable<Dictionary<string, AttributeValue>> keys,
        CancellationToken cancellationToken)
    {
        var requests = new Dictionary<string, List<WriteRequest>>
        {
            [_options.TableName] = [.. keys.Select(key => new WriteRequest(new DeleteRequest(key)))]
        };
        for (var attempt = 0; attempt < MaxClearAttempts; attempt++)
        {
            if (attempt > 0)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(25 << attempt), cancellationToken);
            }

            // Throttled deletes come back in the response instead of failing the request.
            var response = await _client.BatchWriteItemAsync(new BatchWriteItemRequest(requests), cancellationToken);
            if (response.UnprocessedItems is not { Count: > 0 } unprocessed)
            {
                return true;
            }

            requests = unprocessed;
        }

        return false;
    }

    private async Task<Dictionary<string, AttributeValue>?> GetAsync(Dictionary<string, AttributeValue> key,
        CancellationToken cancellationToken)
    {
        var response = await _client.GetItemAsync(
            new GetItemRequest { TableName = _options.TableName, Key = key, ConsistentRead = true }, cancellationToken);
        return response.Item is { Count: > 0 } item ? item : null;
    }

    private async ValueTask<int> CountAsync(IEnumerable<QueryRequest> queries, CancellationToken cancellationToken)
    {
        var counts = await Task.WhenAll(queries.Select(async query =>
        {
            query.Select = Select.COUNT;
            var count = 0;
            await foreach (var page in ReadPagesAsync(query, cancellationToken))
            {
                count += page.Count ?? 0;
            }

            return count;
        }));
        return counts.Sum();
    }

    private async IAsyncEnumerable<QueryResponse> ReadPagesAsync(QueryRequest query,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        do
        {
            var page = await _client.QueryAsync(query, cancellationToken);
            query.ExclusiveStartKey = page.LastEvaluatedKey;
            yield return page;
        } while (query.ExclusiveStartKey is { Count: > 0 });
    }

    private QueryRequest Query(string partition)
    {
        return new QueryRequest
        {
            TableName = _options.TableName,
            KeyConditionExpression = "#pk = :pk",
            ExpressionAttributeNames = new Dictionary<string, string> { ["#pk"] = _options.PartitionKeyName },
            ExpressionAttributeValues = new Dictionary<string, AttributeValue> { [":pk"] = Text(partition) }
        };
    }

    private QueryRequest UnexpiredDeadLetters(string partition)
    {
        var query = Query(partition);
        query.FilterExpression = "attribute_not_exists(#ttl) OR #ttl > :now";
        query.ExpressionAttributeNames["#ttl"] = _options.TimeToLiveAttributeName;
        query.ExpressionAttributeValues[":now"] = Number(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        return query;
    }

    private IEnumerable<string> Partitions(Func<int, string> partition)
    {
        return Enumerable.Range(0, _options.Shards).Select(partition);
    }

    private string PendingPartition(int shard)
    {
        return $"{_options.PartitionPrefix}#PENDING#{shard}";
    }

    private string DeadLetterPartition(int shard)
    {
        return $"{_options.PartitionPrefix}#DEAD#{shard}";
    }

    private Dictionary<string, AttributeValue> PendingKey(Guid id)
    {
        return Key(PendingPartition(OutboxId.GetShard(id)), id);
    }

    private Dictionary<string, AttributeValue> DeadLetterKey(Guid id)
    {
        return Key(DeadLetterPartition(OutboxId.GetShard(id)), id);
    }

    private Dictionary<string, AttributeValue> Key(string partition, Guid id)
    {
        return new Dictionary<string, AttributeValue>
        {
            [_options.PartitionKeyName] = Text(partition),
            [_options.SortKeyName] = Text(id.ToString())
        };
    }

    private string SortKeyOf(Dictionary<string, AttributeValue> item)
    {
        return item[_options.SortKeyName].S;
    }

    private static int AttemptsOf(Dictionary<string, AttributeValue> item)
    {
        return int.TryParse(item.GetValueOrDefault(OutboxAttributes.Attempts)?.N, CultureInfo.InvariantCulture,
            out var attempts)
            ? attempts
            : 0;
    }

    private static string Shorten(string reason)
    {
        if (reason.Length <= MaxReasonLength)
        {
            return reason;
        }

        // Half of a surrogate pair is not valid text.
        return char.IsHighSurrogate(reason[MaxReasonLength - 1])
            ? reason[..(MaxReasonLength - 1)]
            : reason[..MaxReasonLength];
    }

    private static AttributeValue Text(string value)
    {
        return new AttributeValue { S = value };
    }

    private static AttributeValue Number(long value)
    {
        return new AttributeValue { N = value.ToString(CultureInfo.InvariantCulture) };
    }

    private static AttributeValue Milliseconds(DateTimeOffset time)
    {
        return Number(time.ToUnixTimeMilliseconds());
    }

    private static bool IsRequestFailure(Exception exception)
    {
        return exception is AmazonServiceException or AmazonClientException or HttpRequestException;
    }

    private sealed record Condition(string Expression,
        Dictionary<string, string> Names,
        Dictionary<string, AttributeValue> Values);

    /// <summary>One pending partition being read, page after page.</summary>
    private sealed class Shard(QueryRequest query)
    {
        private bool _finished;

        public Queue<Dictionary<string, AttributeValue>> Items { get; } = new();

        /// <summary>Reads pages until there is an item to take or nothing left.</summary>
        public async Task FillAsync(IAmazonDynamoDB client, CancellationToken cancellationToken)
        {
            // A page can come back empty before the end, when the filter rejects everything in it.
            while (Items.Count == 0 && !_finished)
            {
                var page = await client.QueryAsync(query, cancellationToken);
                foreach (var item in page.Items ?? [])
                {
                    Items.Enqueue(item);
                }

                query.ExclusiveStartKey = page.LastEvaluatedKey;
                _finished = page.LastEvaluatedKey is not { Count: > 0 };
            }
        }
    }
}

using System.Data.Common;
using System.Text.Json;
using System.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using UnambitiousFx.Functional;
using UnambitiousFx.Synapse.Abstractions;

namespace UnambitiousFx.Synapse.Outbox.EntityFrameworkCore;

/// <summary>
///     Persists outbox entries through an EF Core <see cref="DbContext" />, so a store lands in
///     whatever transaction that context is already enlisted in.
/// </summary>
/// <remarks>
///     <para>
///         Register this type Scoped — the default when wired via
///         <c>ISynapseConfig.SetEventOutboxStorage&lt;EfCoreEventOutboxStorage&lt;TContext&gt;&gt;()</c> —
///         and constructed with the same <typeparamref name="TContext" /> instance the rest of the
///         current scope uses. That is what lets a stored entry share the caller's transaction: this
///         storage never opens a transaction of its own, it only calls
///         <see cref="DbContext.SaveChangesAsync(CancellationToken)" /> on the context it was given.
///     </para>
///     <para>
///         Sharing atomicity across several <see cref="DbContext" />s (a modular monolith with one
///         business context per module plus this one) is done by sharing one <c>DbTransaction</c>
///         across them via <c>Database.UseTransactionAsync</c> before either context saves.
///     </para>
/// </remarks>
/// <typeparam name="TContext">The <see cref="DbContext" /> type that owns the outbox table.</typeparam>
public sealed class EfCoreEventOutboxStorage<TContext>
    : IEventOutboxStorage, IDiscardableOutboxStorage, IClaimableOutboxStorage
    where TContext : DbContext
{
    private readonly TContext _context;
    private readonly ILogger _logger;
    private readonly IOutboxEventSerializer _serializer;

    // Maps an event instance (by reference) to every outbox row this storage instance created for it outside a
    // transaction.
    // A list rather than a single id because the same event reference can legitimately be added more
    // than once, and DiscardAsync must then take all of its rows back — matching
    // InMemoryEventOutboxStorage.DiscardAsync, which discards every stored item whose event reference
    // matches.
    private readonly Dictionary<IEvent, List<Guid>> _storedByReference = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    ///     Initializes the storage with the <see cref="DbContext" /> whose transaction outbox writes
    ///     enlist in.
    /// </summary>
    /// <param name="context">The EF Core context that owns the outbox table.</param>
    public EfCoreEventOutboxStorage(TContext context)
        : this(context, NullLogger<EfCoreEventOutboxStorage<TContext>>.Instance)
    {
    }

    /// <summary>
    ///     Initializes the storage with the <see cref="DbContext" /> whose transaction outbox writes
    ///     enlist in, and a logger that reports the rows it cannot read.
    /// </summary>
    /// <param name="context">The EF Core context that owns the outbox table.</param>
    /// <param name="logger">Logs the rows that cannot be read.</param>
    public EfCoreEventOutboxStorage(TContext context, ILogger<EfCoreEventOutboxStorage<TContext>> logger)
        : this(context, OutboxEventSerializer.Default, logger)
    {
    }

    /// <summary>
    ///     Initializes the storage with the <see cref="DbContext" /> whose transaction outbox writes
    ///     enlist in, the serializer of the events, and a logger that reports the rows it cannot read.
    /// </summary>
    /// <param name="context">The EF Core context that owns the outbox table.</param>
    /// <param name="serializer">
    ///     Converts events to and from their stored form. The other constructors use
    ///     <see cref="OutboxEventSerializer.Default" />, which ignores <see cref="EventNameAttribute" />.
    /// </param>
    /// <param name="logger">
    ///     Logs the rows that cannot be read. Optional, so that a container without logging still picks this constructor
    ///     instead of one that ignores the registered serializer.
    /// </param>
    public EfCoreEventOutboxStorage(TContext context,
        IOutboxEventSerializer serializer,
        ILogger<EfCoreEventOutboxStorage<TContext>>? logger = null)
    {
        _context = context;
        _logger = logger ?? NullLogger<EfCoreEventOutboxStorage<TContext>>.Instance;
        _serializer = serializer;
    }

    /// <inheritdoc />
    public async ValueTask<Result> AddAsync<TEvent>(TEvent @event,
        IReadOnlyDictionary<string, string> headers,
        CancellationToken cancellationToken = default)
        where TEvent : class, IEvent
    {
        var (name, payload) = _serializer.Serialize(@event);
        var entity = new OutboxEntity
        {
            Id = Guid.NewGuid(),
            EventType = name,
            Payload = payload,
            Headers = OutboxHeaders.Serialize(headers),
            CreatedAt = DateTimeOffset.UtcNow
        };

        _context.Set<OutboxEntity>().Add(entity);
        var saveResult = await TrySaveChangesAsync(cancellationToken);
        if (saveResult.IsFailure)
        {
            // Detach the row that failed to save: the context is shared with the caller (that is the
            // whole point of this storage), so leaving it Added would make the caller's next
            // SaveChangesAsync silently re-attempt the very insert that just failed.
            _context.Entry(entity).State = EntityState.Detached;
            return saveResult;
        }

        // Not remembered for DiscardAsync: whether the row exists is up to that transaction alone.
        if (_context.Database.CurrentTransaction is not null
            || _context.Database.GetEnlistedTransaction() is not null)
        {
            return Result.Success();
        }

        if (Transaction.Current is { } ambient)
        {
            // The connection may not have enlisted, in which case the row outlives the rollback.
            ambient.TransactionCompleted += (_, e) =>
            {
                if (e.Transaction?.TransactionInformation.Status == TransactionStatus.Aborted)
                {
                    RememberStored(@event, entity.Id);
                }
            };
            return Result.Success();
        }

        RememberStored(@event, entity.Id);
        return Result.Success();
    }

    private void RememberStored(IEvent @event, Guid id)
    {
        lock (_storedByReference)
        {
            if (!_storedByReference.TryGetValue(@event, out var ids))
            {
                ids = [];
                _storedByReference[@event] = ids;
            }

            ids.Add(id);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    ///     <para>
    ///         Each entry's event is rehydrated by the <see cref="IOutboxEventSerializer" />. A row that cannot be
    ///         read (its name is unknown, its type is not an <see cref="IEvent" />, or its payload or headers do not
    ///         deserialize) is moved to the dead-letter queue with the reason and logged as an error;
    ///         the other entries are returned. Such a row is not retried, so an instance that does not know an event
    ///         name yet, during a rolling deployment, dead-letters it until an operator requeues it.
    ///     </para>
    /// </remarks>
    public async ValueTask<IReadOnlyList<OutboxEntry>> GetPendingEventsAsync(
        CancellationToken cancellationToken = default)
    {
        // The whole predicate and ordering translate to SQL because OutboxEntityTypeConfiguration
        // stores the DateTimeOffset columns as UTC ticks; `now` is converted the same way.
        var now = DateTimeOffset.UtcNow;
        var rows = await Claimable(now)
            .AsNoTracking()
            .OrderBy(e => e.CreatedAt)
            // Rows stored within the same tick would otherwise drain in an unspecified order.
            .ThenBy(e => e.Id)
            .ToListAsync(cancellationToken);

        var entries = new List<OutboxEntry>(rows.Count);
        await ReadOrDeadLetterAsync(entries, rows, Claimable(now), cancellationToken);
        return entries;
    }

    /// <inheritdoc />
    /// <remarks>
    ///     <para>
    ///         Claiming is two statements, neither of which needs a transaction or provider-specific SQL. The first
    ///         picks candidate ids; the second is a single conditional <c>UPDATE</c> that stamps this call's token
    ///         and lease only on candidates that are still unclaimed. The database applies each row's update
    ///         atomically and re-checks the condition against the committed row, so when two processes race for the
    ///         same candidate exactly one of them wins it; the loser simply gets fewer rows. The rows carrying this
    ///         call's token are then read back.
    ///     </para>
    ///     <para>
    ///         Unlike <c>FOR UPDATE SKIP LOCKED</c>, contending processes can pick overlapping candidates and so
    ///         claim smaller batches under heavy contention, but no entry is ever handed to two of them.
    ///     </para>
    ///     <para>
    ///         A row that cannot be read is dead-lettered as in <see cref="GetPendingEventsAsync" />, unless this
    ///         call's claim on it has been lost in the meantime.
    ///     </para>
    /// </remarks>
    public async ValueTask<IReadOnlyList<OutboxEntry>> ClaimPendingEventsAsync(int? maxCount,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default)
    {
        // Shared by every round, so that a lease taken by one still holds for the next.
        var now = DateTimeOffset.UtcNow;
        var entries = new List<OutboxEntry>();

        // Unreadable rows took places in the batch. Left short, it would look like the end of the backlog, and the
        // dispatcher would wait for its next poll with readable entries still pending. Without a positive lease the
        // next round would claim the same entries again, so there is only one.
        while (await ClaimIntoAsync(entries, maxCount - entries.Count, now, leaseDuration, cancellationToken) &&
               entries.Count < maxCount && leaseDuration > TimeSpan.Zero)
        {
        }

        return entries;
    }

    /// <summary>
    ///     Claims one round of entries and adds the readable ones to <paramref name="entries" />.
    /// </summary>
    /// <returns><see langword="true" /> when some of the claimed rows could not be read.</returns>
    private async ValueTask<bool> ClaimIntoAsync(List<OutboxEntry> entries,
        int? maxCount,
        DateTimeOffset now,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken)
    {
        DateTimeOffset? claimedUntil = now + leaseDuration;
        Guid? token = Guid.NewGuid();

        var candidates = Claimable(now)
            .OrderBy(e => e.CreatedAt)
            .ThenBy(e => e.Id)
            .Select(e => e.Id);
        var candidateIds = await (maxCount.HasValue ? candidates.Take(maxCount.Value) : candidates)
            .ToListAsync(cancellationToken);
        if (candidateIds.Count == 0)
        {
            return false;
        }

        var claimedCount = await Claimable(now)
            .Where(e => candidateIds.Contains(e.Id))
            .ExecuteUpdateAsync(setters => setters
                    .SetProperty(e => e.ClaimedUntil, claimedUntil)
                    .SetProperty(e => e.ClaimToken, token),
                cancellationToken);
        if (claimedCount == 0)
        {
            return false;
        }

        var rows = await _context.Set<OutboxEntity>()
            .AsNoTracking()
            // The id filter lets the read-back seek by primary key; the token keeps only the rows this call won.
            .Where(e => candidateIds.Contains(e.Id) && e.ClaimToken == token)
            .OrderBy(e => e.CreatedAt)
            .ThenBy(e => e.Id)
            .ToListAsync(cancellationToken);

        return await ReadOrDeadLetterAsync(entries, rows,
            _context.Set<OutboxEntity>()
                .Where(e => !e.Processed && !e.DeadLetter && !e.Discarded && e.ClaimToken == token),
            cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<Result> MarkAsProcessedAsync(Guid id,
        CancellationToken cancellationToken = default)
    {
        var entity = await _context.Set<OutboxEntity>().FirstOrDefaultAsync(e => e.Id == id, cancellationToken);
        if (entity is null)
        {
            return Result.Failure($"Outbox item '{id}' was not found in the outbox storage");
        }

        entity.Processed = true;
        entity.ProcessedAt = DateTimeOffset.UtcNow;
        entity.LastError = null;
        entity.NextAttemptAt = null;
        ReleaseClaim(entity);

        return await TrySaveChangesAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<Result> ClearAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await _context.Set<OutboxEntity>().ExecuteDeleteAsync(cancellationToken);

            // ExecuteDeleteAsync goes straight to the database and does not touch the change tracker,
            // so the context can still be holding tracked instances of rows that no longer exist.
            // Dropping them keeps a later SaveChangesAsync from issuing UPDATEs against deleted rows.
            _context.ChangeTracker.Clear();
            return Result.Success();
        }
        catch (DbException ex)
        {
            // ExecuteDeleteAsync bypasses SaveChanges, so a provider failure surfaces as the provider's
            // own DbException rather than as DbUpdateException. Both are caught: DbUpdateException can
            // still come from EF's own pre-execution checks.
            return Result.Failure(ex.Message);
        }
        catch (DbUpdateException ex)
        {
            return Result.Failure(ex.Message);
        }
    }

    /// <inheritdoc />
    public async ValueTask<Result> MarkAsFailedAsync(Guid id,
        string reason,
        bool deadLetter,
        DateTimeOffset? nextAttemptAt = null,
        CancellationToken cancellationToken = default)
    {
        var entity = await _context.Set<OutboxEntity>().FirstOrDefaultAsync(e => e.Id == id, cancellationToken);
        if (entity is null)
        {
            return Result.Failure($"Outbox item '{id}' was not found in the outbox storage");
        }

        entity.Attempts++;
        entity.LastError = reason;
        if (deadLetter)
        {
            entity.DeadLetter = true;
            entity.NextAttemptAt = null;
        }
        else
        {
            entity.NextAttemptAt = nextAttemptAt;
        }

        ReleaseClaim(entity);

        return await TrySaveChangesAsync(cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    ///     Returns the entries that can be read. A row dead-lettered because it cannot be rehydrated has no event to
    ///     return, so it is left out and logged as a warning. It still counts in
    ///     <see cref="GetDeadLetterCountAsync" />, and its reason stays in <see cref="OutboxEntity.LastError" />.
    /// </remarks>
    public async ValueTask<IReadOnlyList<OutboxEntry>> GetDeadLetterEventsAsync(
        CancellationToken cancellationToken = default)
    {
        var rows = await _context.Set<OutboxEntity>()
            .AsNoTracking()
            .Where(e => e.DeadLetter)
            .ToListAsync(cancellationToken);

        var entries = new List<OutboxEntry>(rows.Count);
        foreach (var row in rows)
        {
            if (TryReadEntry(row, out var reason) is { } entry)
            {
                entries.Add(entry);
                continue;
            }

            _logger.LogWarning(
                "Outbox item {OutboxItemId} is dead-lettered but left out of the list because it cannot be read: " +
                "{Reason}", row.Id, reason);
        }

        return entries;
    }

    /// <inheritdoc />
    public async ValueTask<int?> GetAttemptCountAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var entity = await _context.Set<OutboxEntity>().FirstOrDefaultAsync(e => e.Id == id, cancellationToken);
        return entity?.Attempts;
    }

    /// <inheritdoc />
    public async ValueTask<int> GetPendingCountAsync(CancellationToken cancellationToken = default)
    {
        return await _context.Set<OutboxEntity>()
            .CountAsync(e => !e.Processed && !e.DeadLetter && !e.Discarded, cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<int> GetRetryingCountAsync(CancellationToken cancellationToken = default)
    {
        return await _context.Set<OutboxEntity>()
            .CountAsync(e => !e.Processed && !e.DeadLetter && !e.Discarded && e.Attempts > 0, cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<int> GetDeadLetterCountAsync(CancellationToken cancellationToken = default)
    {
        return await _context.Set<OutboxEntity>().CountAsync(e => e.DeadLetter, cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<TimeSpan?> GetOldestPendingAgeAsync(CancellationToken cancellationToken = default)
    {
        var oldestCreatedAt = await _context.Set<OutboxEntity>()
            .Where(e => !e.Processed && !e.DeadLetter && !e.Discarded)
            .OrderBy(e => e.CreatedAt)
            .Select(e => (DateTimeOffset?)e.CreatedAt)
            .FirstOrDefaultAsync(cancellationToken);

        return oldestCreatedAt is null ? null : DateTimeOffset.UtcNow - oldestCreatedAt.Value;
    }

    /// <inheritdoc />
    /// <remarks>
    ///     Only takes back entries stored outside a transaction, or whose ambient transaction aborted without the
    ///     connection being enlisted in it. The others exist only if their transaction committed, and the
    ///     application's data with it.
    /// </remarks>
    public async ValueTask<Result> DiscardAsync(IReadOnlyCollection<IEvent> events,
        CancellationToken cancellationToken = default)
    {
        // Every row stored for a matched event reference is taken back, not just the most recent one,
        // matching InMemoryEventOutboxStorage.DiscardAsync.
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

        if (ids.Count == 0)
        {
            return Result.Success();
        }

        try
        {
            // Not SaveChangesAsync: the context belongs to the application, whose unsaved changes must stay unsaved.
            await _context.Set<OutboxEntity>()
                .Where(e => ids.Contains(e.Id) && !e.Processed && !e.DeadLetter)
                .ExecuteUpdateAsync(setters => setters.SetProperty(e => e.Discarded, true), cancellationToken);
        }
        catch (DbException ex)
        {
            return Result.Failure(ex.Message);
        }

        foreach (var id in ids)
        {
            DetachStale(id);
        }

        return Result.Success();
    }

    /// <summary>
    ///     Stops tracking a row updated behind the change tracker's back. The context tracks the row when it is also
    ///     the one that stored it, and would keep answering with the values from before the update.
    /// </summary>
    private void DetachStale(Guid id)
    {
        if (_context.Set<OutboxEntity>().Local.FindEntry(id) is { State: EntityState.Unchanged } stale)
        {
            stale.State = EntityState.Detached;
        }
    }

    /// <summary>
    ///     Clears the entry's claim and forces both columns into the next save.
    /// </summary>
    /// <remarks>
    ///     The claim is written with <c>ExecuteUpdateAsync</c>, which bypasses the change tracker. When this context
    ///     is still tracking the row from <see cref="AddAsync{TEvent}" /> (a commit in the scope that stored the
    ///     event), the tracked copy already reads null, so assigning null alone would not be detected as a change
    ///     and the claim would stay in the database until its lease expired.
    /// </remarks>
    private void ReleaseClaim(OutboxEntity entity)
    {
        entity.ClaimedUntil = null;
        entity.ClaimToken = null;
        var entry = _context.Entry(entity);
        entry.Property(e => e.ClaimedUntil).IsModified = true;
        entry.Property(e => e.ClaimToken).IsModified = true;
    }

    /// <summary>
    ///     Rows that are pending, due for dispatch and not held by an unexpired claim.
    /// </summary>
    private IQueryable<OutboxEntity> Claimable(DateTimeOffset now)
    {
        return _context.Set<OutboxEntity>()
            .Where(e => !e.Processed && !e.DeadLetter && !e.Discarded)
            .Where(e => e.NextAttemptAt == null || e.NextAttemptAt <= now)
            .Where(e => e.ClaimedUntil == null || e.ClaimedUntil <= now);
    }

    private async ValueTask<Result> TrySaveChangesAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _context.SaveChangesAsync(cancellationToken);
            return Result.Success();
        }
        catch (DbUpdateException ex)
        {
            return Result.Failure(ex.Message);
        }
    }

    /// <summary>
    ///     Rehydrates the rows, moving the ones that cannot be read to the dead-letter queue.
    /// </summary>
    /// <param name="entries">Receives the entries that can be read.</param>
    /// <param name="rows">The rows of the batch.</param>
    /// <param name="stillOurs">
    ///     The rows this call may still write to, so one that another process has claimed or completed since it was
    ///     read is left alone.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><see langword="true" /> when some rows could not be read.</returns>
    private async ValueTask<bool> ReadOrDeadLetterAsync(List<OutboxEntry> entries,
        List<OutboxEntity> rows,
        IQueryable<OutboxEntity> stillOurs,
        CancellationToken cancellationToken)
    {
        DateTimeOffset? noDate = null;
        Guid? noToken = null;
        var unreadable = false;
        foreach (var row in rows)
        {
            if (TryReadEntry(row, out var reason) is { } entry)
            {
                entries.Add(entry);
                continue;
            }

            unreadable = true;
            var id = row.Id;
            // Not SaveChangesAsync: the context belongs to the application, whose unsaved changes must stay unsaved.
            var updated = await stillOurs
                .Where(e => e.Id == id)
                .ExecuteUpdateAsync(setters => setters
                        .SetProperty(e => e.DeadLetter, true)
                        .SetProperty(e => e.LastError, reason)
                        .SetProperty(e => e.Attempts, e => e.Attempts + 1)
                        .SetProperty(e => e.NextAttemptAt, noDate)
                        .SetProperty(e => e.ClaimedUntil, noDate)
                        .SetProperty(e => e.ClaimToken, noToken),
                    cancellationToken);
            if (updated > 0)
            {
                DetachStale(id);
                _logger.LogError(
                    "Outbox item {OutboxItemId} cannot be read and was moved to the dead-letter queue: {Reason}",
                    id, reason);
            }
        }

        return unreadable;
    }

    /// <summary>
    ///     Rehydrates a stored row, or returns <see langword="null" /> and why when its content cannot be read.
    /// </summary>
    /// <remarks>
    ///     Works only on values already fetched, so nothing here can be a database error.
    /// </remarks>
    private OutboxEntry? TryReadEntry(OutboxEntity entity, out string reason)
    {
        reason = string.Empty;
        if (!_serializer.Deserialize(entity.EventType, entity.Payload).TryGet(out var @event, out var failure))
        {
            reason = failure.Message;
            return null;
        }

        try
        {
            return new OutboxEntry(entity.Id, @event, OutboxHeaders.Deserialize(entity.Headers));
        }
        catch (JsonException ex)
        {
            reason = $"The headers could not be deserialized: {ex.Message}";
            return null;
        }
    }
}

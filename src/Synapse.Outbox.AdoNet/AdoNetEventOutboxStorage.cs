using System.Data;
using System.Data.Common;
using System.Text.Json;
using System.Transactions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using UnambitiousFx.Functional;
using UnambitiousFx.Synapse.Abstractions;

namespace UnambitiousFx.Synapse.Outbox.AdoNet;

/// <summary>
///     Persists outbox entries with plain ADO.NET, so a store can join the caller's own database transaction
///     without Entity Framework Core.
/// </summary>
/// <remarks>
///     <para>
///         Register it with <see cref="ServiceCollectionExtensions.AddAdoNetEventOutbox" /> and make it the active
///         storage with <c>ISynapseConfig.SetEventOutboxStorage&lt;AdoNetEventOutboxStorage&gt;()</c>. Connections
///         come from the <see cref="DbDataSource" /> registered in DI, which is where the choice of driver (Npgsql,
///         Microsoft.Data.SqlClient) is made.
///     </para>
///     <para>
///         <see cref="AddAsync{TEvent}" /> enlists in the transaction set on the scope's
///         <see cref="AdoNetOutboxTransaction" />, so the entry commits or rolls back with the business change.
///         Every other operation runs on a connection of its own: reading, claiming and marking entries happens
///         after that transaction has committed, typically from a different scope altogether.
///     </para>
/// </remarks>
public sealed class AdoNetEventOutboxStorage : IEventOutboxStorage, IDiscardableOutboxStorage, IClaimableOutboxStorage
{
    private readonly DbDataSource _dataSource;
    private readonly ILogger _logger;
    private readonly IOutboxEventSerializer _serializer;
    private readonly OutboxStatements _sql;

    // Maps an event instance (by reference) to every row this storage instance created for it outside a transaction,
    // so DiscardAsync can take them all back — matching InMemoryEventOutboxStorage.DiscardAsync.
    private readonly Dictionary<IEvent, List<Guid>> _storedByReference = new(ReferenceEqualityComparer.Instance);
    private readonly AdoNetOutboxTransaction _transaction;

    /// <summary>
    ///     Initializes the storage.
    /// </summary>
    /// <param name="dataSource">Opens the connections the storage uses outside the caller's transaction.</param>
    /// <param name="transaction">The scope's transaction, which <see cref="AddAsync{TEvent}" /> enlists in when set.</param>
    /// <param name="options">The dialect and the location of the outbox table.</param>
    public AdoNetEventOutboxStorage(DbDataSource dataSource,
        AdoNetOutboxTransaction transaction,
        AdoNetOutboxOptions options)
        : this(dataSource, transaction, options, NullLogger<AdoNetEventOutboxStorage>.Instance)
    {
    }

    /// <summary>
    ///     Initializes the storage with a logger that reports the rows it cannot read.
    /// </summary>
    /// <param name="dataSource">Opens the connections the storage uses outside the caller's transaction.</param>
    /// <param name="transaction">The scope's transaction, which <see cref="AddAsync{TEvent}" /> enlists in when set.</param>
    /// <param name="options">The dialect and the location of the outbox table.</param>
    /// <param name="logger">Logs the rows that cannot be read.</param>
    public AdoNetEventOutboxStorage(DbDataSource dataSource,
        AdoNetOutboxTransaction transaction,
        AdoNetOutboxOptions options,
        ILogger<AdoNetEventOutboxStorage> logger)
        : this(dataSource, transaction, options, OutboxEventSerializer.Default, logger)
    {
    }

    /// <summary>
    ///     Initializes the storage with the serializer of the events and a logger that reports the rows it cannot read.
    /// </summary>
    /// <param name="dataSource">Opens the connections the storage uses outside the caller's transaction.</param>
    /// <param name="transaction">The scope's transaction, which <see cref="AddAsync{TEvent}" /> enlists in when set.</param>
    /// <param name="options">The dialect and the location of the outbox table.</param>
    /// <param name="serializer">
    ///     Converts events to and from their stored form. The other constructors use
    ///     <see cref="OutboxEventSerializer.Default" />, which ignores <see cref="EventNameAttribute" />.
    /// </param>
    /// <param name="logger">
    ///     Logs the rows that cannot be read. Optional, so that a container without logging still picks this constructor
    ///     instead of one that ignores the registered serializer.
    /// </param>
    public AdoNetEventOutboxStorage(DbDataSource dataSource,
        AdoNetOutboxTransaction transaction,
        AdoNetOutboxOptions options,
        IOutboxEventSerializer serializer,
        ILogger<AdoNetEventOutboxStorage>? logger = null)
    {
        _dataSource = dataSource;
        _transaction = transaction;
        _sql = new OutboxStatements(options);
        _logger = logger ?? NullLogger<AdoNetEventOutboxStorage>.Instance;
        _serializer = serializer;
    }

    /// <inheritdoc />
    public async ValueTask<Result> AddAsync<TEvent>(TEvent @event,
        IReadOnlyDictionary<string, string> headers,
        CancellationToken cancellationToken = default)
        where TEvent : class, IEvent
    {
        var id = Guid.NewGuid();
        try
        {
            var transaction = _transaction.Current;
            if (transaction is not null)
            {
                // Falling back to a connection of its own would silently store the entry outside the transaction
                // the caller asked for. Drivers report a completed transaction differently: SqlClient clears its
                // Connection, while Npgsql keeps it and throws InvalidOperationException once it is used.
                if (transaction.Connection is not { } connection)
                {
                    return CompletedTransactionFailure(
                        "The outbox transaction enlisted in this scope has already been committed or rolled back.");
                }

                try
                {
                    await using var command = CreateInsert(connection, @event, headers, id);
                    command.Transaction = transaction;
                    await command.ExecuteNonQueryAsync(cancellationToken);
                }
                catch (InvalidOperationException ex)
                {
                    // Most likely a completed transaction, but the driver's own message is kept: the same exception
                    // type also covers other invalid connection states.
                    return CompletedTransactionFailure(
                        $"Could not store the entry in the outbox transaction enlisted in this scope: {ex.Message}");
                }
            }
            else
            {
                await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
                await using var command = CreateInsert(connection, @event, headers, id);
                await command.ExecuteNonQueryAsync(cancellationToken);
            }
        }
        catch (DbException ex)
        {
            return Result.Failure(ex.Message);
        }

        // Not remembered for DiscardAsync: whether the row exists is up to that transaction alone.
        if (_transaction.Current is not null)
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
                    RememberStored(@event, id);
                }
            };
            return Result.Success();
        }

        RememberStored(@event, id);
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
    ///     Each entry's event is rehydrated by the <see cref="IOutboxEventSerializer" />. A row that cannot be
    ///     read (its name is unknown, its type is not an <see cref="IEvent" />, or its payload or headers do not
    ///     deserialize) is moved to the dead-letter queue with the reason and logged as an error;
    ///     the other entries are returned. Such a row is not retried, so an instance that does not know an event
    ///     name yet, during a rolling deployment, dead-letters it until an operator requeues it.
    /// </remarks>
    public async ValueTask<IReadOnlyList<OutboxEntry>> GetPendingEventsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = CreateCommand(connection, _sql.SelectClaimable);
        var now = DateTimeOffset.UtcNow;
        AddParameter(command, "now", now, DbType.DateTimeOffset);
        var entries = new List<OutboxEntry>();
        await ReadOrDeadLetterAsync(entries, command, _sql.DeadLetterClaimable,
            update => AddParameter(update, "now", now, DbType.DateTimeOffset), cancellationToken);
        return entries;
    }

    /// <inheritdoc />
    /// <remarks>
    ///     A single statement locks the candidate rows, skipping rows another claimer has locked
    ///     (<c>FOR UPDATE SKIP LOCKED</c> on PostgreSQL, <c>UPDLOCK, READPAST</c> on SQL Server), stamps the lease on
    ///     them and returns them. Concurrent claimers therefore split the backlog rather than contend for it. A row
    ///     that cannot be read is dead-lettered as in <see cref="GetPendingEventsAsync" />, unless this call's claim
    ///     on it has been lost in the meantime.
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
        var token = Guid.NewGuid();
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = CreateCommand(connection, maxCount.HasValue ? _sql.ClaimLimited : _sql.Claim);
        AddParameter(command, "now", now, DbType.DateTimeOffset);
        AddParameter(command, "claimed_until", now + leaseDuration, DbType.DateTimeOffset);
        AddParameter(command, "claim_token", token, DbType.Guid);
        if (maxCount.HasValue)
        {
            AddParameter(command, "max_count", maxCount.Value, DbType.Int32);
        }

        return await ReadOrDeadLetterAsync(entries, command, _sql.DeadLetterClaimed,
            update => AddParameter(update, "claim_token", token, DbType.Guid), cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<Result> MarkAsProcessedAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return await ExecuteOnRowAsync(id, _sql.MarkProcessed, command =>
            AddParameter(command, "now", DateTimeOffset.UtcNow, DbType.DateTimeOffset), cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<Result> MarkAsFailedAsync(Guid id,
        string reason,
        bool deadLetter,
        DateTimeOffset? nextAttemptAt = null,
        CancellationToken cancellationToken = default)
    {
        return await ExecuteOnRowAsync(id, deadLetter ? _sql.MarkDeadLetter : _sql.MarkFailed, command =>
        {
            AddParameter(command, "last_error", reason, DbType.String);
            if (!deadLetter)
            {
                AddParameter(command, "next_attempt_at", nextAttemptAt, DbType.DateTimeOffset);
            }
        }, cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<Result> ClearAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
            await using var command = CreateCommand(connection, _sql.Clear);
            await command.ExecuteNonQueryAsync(cancellationToken);
            return Result.Success();
        }
        catch (DbException ex)
        {
            return Result.Failure(ex.Message);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    ///     Returns the entries that can be read. A row dead-lettered because it cannot be rehydrated has no event to
    ///     return, so it is left out and logged as a warning. It still counts in
    ///     <see cref="GetDeadLetterCountAsync" />, and its reason stays in its <c>last_error</c> column.
    /// </remarks>
    public async ValueTask<IReadOnlyList<OutboxEntry>> GetDeadLetterEventsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = CreateCommand(connection, _sql.SelectDeadLetter);

        var entries = new List<OutboxEntry>();
        foreach (var row in await ReadRowsAsync(command, cancellationToken))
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
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = CreateCommand(connection, _sql.SelectAttempts);
        AddParameter(command, "id", id, DbType.Guid);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is null or DBNull ? null : Convert.ToInt32(value);
    }

    /// <inheritdoc />
    public ValueTask<int> GetPendingCountAsync(CancellationToken cancellationToken = default)
    {
        return CountAsync(_sql.CountPending, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<int> GetRetryingCountAsync(CancellationToken cancellationToken = default)
    {
        return CountAsync(_sql.CountRetrying, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<int> GetDeadLetterCountAsync(CancellationToken cancellationToken = default)
    {
        return CountAsync(_sql.CountDeadLetter, cancellationToken);
    }

    /// <inheritdoc />
    public async ValueTask<TimeSpan?> GetOldestPendingAgeAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = CreateCommand(connection, _sql.OldestPending);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken) || await reader.IsDBNullAsync(0, cancellationToken))
        {
            return null;
        }

        return DateTimeOffset.UtcNow - reader.GetFieldValue<DateTimeOffset>(0);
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
            await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
            var names = ids.Select((_, index) => $"@id{index}");
            await using var command = CreateCommand(connection, $"{_sql.DiscardPrefix} ({string.Join(", ", names)})");
            for (var index = 0; index < ids.Count; index++)
            {
                AddParameter(command, $"id{index}", ids[index], DbType.Guid);
            }

            await command.ExecuteNonQueryAsync(cancellationToken);
            return Result.Success();
        }
        catch (DbException ex)
        {
            return Result.Failure(ex.Message);
        }
    }

    private static Result CompletedTransactionFailure(string reason)
    {
        return Result.Failure(
            $"{reason} If it has completed, enlist the new transaction, or call AdoNetOutboxTransaction.Clear() to " +
            "store outside one.");
    }

    private DbCommand CreateInsert<TEvent>(DbConnection connection,
        TEvent @event,
        IReadOnlyDictionary<string, string> headers,
        Guid id)
        where TEvent : class, IEvent
    {
        var (name, payload) = _serializer.Serialize(@event);
        var command = CreateCommand(connection, _sql.Insert);
        AddParameter(command, "id", id, DbType.Guid);
        AddParameter(command, "event_type", name, DbType.String);
        AddParameter(command, "payload", payload, DbType.String);
        AddParameter(command, "headers", OutboxHeaders.Serialize(headers), DbType.String);
        AddParameter(command, "created_at", DateTimeOffset.UtcNow, DbType.DateTimeOffset);
        return command;
    }

    private async ValueTask<Result> ExecuteOnRowAsync(Guid id,
        string sql,
        Action<DbCommand> addParameters,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
            await using var command = CreateCommand(connection, sql);
            AddParameter(command, "id", id, DbType.Guid);
            addParameters(command);
            var affected = await command.ExecuteNonQueryAsync(cancellationToken);
            return affected == 0
                ? Result.Failure($"Outbox item '{id}' was not found in the outbox storage")
                : Result.Success();
        }
        catch (DbException ex)
        {
            return Result.Failure(ex.Message);
        }
    }

    private async ValueTask<int> CountAsync(string sql, CancellationToken cancellationToken)
    {
        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken);
        await using var command = CreateCommand(connection, sql);
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return Convert.ToInt32(value);
    }

    private static DbCommand CreateCommand(DbConnection connection, string sql)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        return command;
    }

    private static void AddParameter(DbCommand command, string name, object? value, DbType type)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.DbType = type;
        // Npgsql only writes timestamptz from a zero-offset DateTimeOffset; normalizing keeps a caller-supplied
        // next-attempt time with any offset writable, and changes nothing on SQL Server.
        parameter.Value = value switch
        {
            null => DBNull.Value,
            DateTimeOffset timestamp => timestamp.ToUniversalTime(),
            _ => value
        };
        command.Parameters.Add(parameter);
    }

    /// <summary>
    ///     Runs the statement and rehydrates its rows, moving the ones that cannot be read to the dead-letter queue.
    /// </summary>
    /// <param name="entries">Receives the entries that can be read.</param>
    /// <param name="command">The statement that returns the batch.</param>
    /// <param name="deadLetterSql">
    ///     Dead-letters one row, provided no other process has claimed or completed it since it was read.
    /// </param>
    /// <param name="addGuardParameter">Adds the parameter that condition compares with.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns><see langword="true" /> when some rows could not be read.</returns>
    private async ValueTask<bool> ReadOrDeadLetterAsync(List<OutboxEntry> entries,
        DbCommand command,
        string deadLetterSql,
        Action<DbCommand> addGuardParameter,
        CancellationToken cancellationToken)
    {
        var unreadable = false;
        foreach (var row in await ReadRowsAsync(command, cancellationToken))
        {
            if (TryReadEntry(row, out var reason) is { } entry)
            {
                entries.Add(entry);
                continue;
            }

            unreadable = true;
            var id = row.Id;
            await using var update = CreateCommand(command.Connection!, deadLetterSql);
            AddParameter(update, "id", id, DbType.Guid);
            AddParameter(update, "last_error", reason, DbType.String);
            addGuardParameter(update);
            if (await update.ExecuteNonQueryAsync(cancellationToken) > 0)
            {
                _logger.LogError(
                    "Outbox item {OutboxItemId} cannot be read and was moved to the dead-letter queue: {Reason}",
                    id, reason);
            }
        }

        return unreadable;
    }

    private static async ValueTask<List<StoredRow>> ReadRowsAsync(DbCommand command,
        CancellationToken cancellationToken)
    {
        var rows = new List<StoredRow>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add(new StoredRow(reader.GetGuid(0), reader.GetString(1), reader.GetString(2),
                    reader.GetString(3), reader.GetFieldValue<DateTimeOffset>(4)));
            }
        }

        // Sorted here rather than trusted to the statement: RETURNING and OUTPUT do not preserve an order.
        rows.Sort((left, right) =>
        {
            var byCreatedAt = left.CreatedAt.CompareTo(right.CreatedAt);
            return byCreatedAt != 0 ? byCreatedAt : left.Id.CompareTo(right.Id);
        });
        return rows;
    }

    /// <summary>
    ///     Rehydrates a stored row, or returns <see langword="null" /> and why when its content cannot be read.
    /// </summary>
    /// <remarks>
    ///     Works only on values already fetched, so nothing here can be a database error.
    /// </remarks>
    private OutboxEntry? TryReadEntry(StoredRow row, out string reason)
    {
        reason = string.Empty;
        if (!_serializer.Deserialize(row.EventType, row.Payload).TryGet(out var @event, out var failure))
        {
            reason = failure.Message;
            return null;
        }

        try
        {
            return new OutboxEntry(row.Id, @event, OutboxHeaders.Deserialize(row.Headers));
        }
        catch (JsonException ex)
        {
            reason = $"The headers could not be deserialized: {ex.Message}";
            return null;
        }
    }

    private readonly record struct StoredRow(
        Guid Id,
        string EventType,
        string Payload,
        string Headers,
        DateTimeOffset CreatedAt);
}

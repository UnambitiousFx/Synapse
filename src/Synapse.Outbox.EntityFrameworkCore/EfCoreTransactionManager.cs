using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using UnambitiousFx.Synapse.Abstractions;

namespace UnambitiousFx.Synapse.Outbox.EntityFrameworkCore;

/// <summary>
///     <see cref="ITransactionManager" /> over one or more EF Core <see cref="DbContext" />s that share one
///     connection: a single <see cref="DbTransaction" /> spans all of them, and a scope opened while a transaction
///     is already open becomes a savepoint inside it.
/// </summary>
/// <remarks>
///     <para>
///         Register it with <see cref="ServiceCollectionExtensions.AddEfCoreTransactions" />, then
///         <c>AddSynapse(cfg =&gt; cfg.AddTransactions&lt;EfCoreTransactionManager&gt;())</c>. It is Scoped: the
///         contexts it enlists are the ones of the current scope, the same instances the handlers receive.
///     </para>
///     <para>
///         The first enlisted context opens the transaction and the others join it with
///         <c>Database.UseTransactionAsync</c>, which requires them to use the very same
///         <see cref="DbConnection" /> instance. When that first context already has a transaction, whether a
///         Synapse scope or one the application opened itself, the new scope is a savepoint: committing it
///         releases the savepoint, disposing it without a commit rolls back to it, and the enclosing transaction
///         stays open.
///     </para>
///     <para>
///         Once the outermost transaction commits, the pending outbox events are dispatched through
///         <see cref="IOutboxCommit.CommitAsync" /> (see <see cref="EfCoreTransactionOptions.FlushOutboxOnCommit" />).
///         That runs after the commit, not inside the transaction: each event is dispatched in a fresh scope on its
///         own connection, which can only see committed rows. Enlisting the outbox context is what puts the stored
///         events in the same transaction as the business data.
///     </para>
///     <para>
///         The flush never fails the commit. An exception it throws is logged and swallowed, and so is a cancellation
///         of the request's token: by then the writes are durable, so reporting a failure would invite a retry that
///         repeats them. The events stay in the outbox, and a later <see cref="IOutboxCommit.CommitAsync" /> or the
///         background dispatcher delivers them once any claim taken by the failed flush has expired.
///     </para>
///     <para>
///         It also provides <see cref="IAfterCommit" />: the registered actions run after the outermost commit and
///         before that flush, so a crash in between loses no stored event. Inside a transaction the application
///         opened itself, <see cref="Register" /> throws, because the manager never sees that commit.
///     </para>
///     <para>
///         Savepoints only compose within one dependency injection scope. A nested command dispatched from a child
///         scope gets its own contexts and connection, and therefore its own root transaction.
///     </para>
///     <para>
///         A rollback reverts the database, not the change trackers: entities a rolled-back scope saved stay
///         tracked as unchanged, so a later <c>SaveChangesAsync</c> in the enclosing scope does not see that they
///         are gone. Do not keep using them after a failure.
///     </para>
///     <para>
///         When a nested scope fails to roll back to its savepoint, the enclosing scopes refuse to commit: writes
///         that were meant to be undone may still be in the transaction.
///     </para>
/// </remarks>
public sealed class EfCoreTransactionManager : ITransactionManager, IAfterCommit
{
    private static long _savepointCounter;

    private readonly ILogger _logger;
    private readonly EfCoreTransactionOptions _options;
    private readonly IServiceProvider _services;

    // Created by the first registration of a transaction, so a request that registers nothing allocates nothing.
    private List<Func<CancellationToken, ValueTask>>? _afterCommit;
    private int _brokenDepth;

    // The transaction a nested scope failed to roll back in, and that scope's depth.
    private IDbContextTransaction? _brokenTransaction;
    private DbContext[]? _contexts;

    // The flushes owed to transactions that committed while after-commit actions were running.
    private int _deferredFlushes;
    private int _depth;

    // False inside a transaction the application opened: its commit is never seen here.
    private bool _ownsTransaction;
    private bool _runningAfterCommit;

    /// <summary>
    ///     Creates the manager.
    /// </summary>
    /// <param name="services">The scope's service provider, used to resolve the enlisted contexts.</param>
    /// <param name="options">The contexts to enlist and the outbox flush setting.</param>
    /// <param name="logger">Logs a post-commit action or outbox flush that failed. Optional.</param>
    public EfCoreTransactionManager(IServiceProvider services,
        EfCoreTransactionOptions options,
        ILogger<EfCoreTransactionManager>? logger = null)
    {
        _services = services;
        _options = options;
        _logger = logger ?? NullLogger<EfCoreTransactionManager>.Instance;
    }

    /// <inheritdoc />
    public async ValueTask<ITransactionScope> BeginAsync(CancellationToken cancellationToken = default)
    {
        var contexts = _contexts ??= ResolveContexts();
        var primary = contexts[0];

        if (primary.Database.CurrentTransaction is { } current)
        {
            return await BeginSavepointAsync(contexts, current, cancellationToken);
        }

        var transaction = await primary.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            var joined = await JoinAsync(contexts, transaction.GetDbTransaction(), cancellationToken);
            _ownsTransaction = true;
            return new RootScope(this, transaction, joined, ++_depth);
        }
        catch
        {
            await transaction.DisposeAsync();
            throw;
        }
    }

    /// <inheritdoc />
    public void Register(Func<CancellationToken, ValueTask> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (!_ownsTransaction)
        {
            throw new InvalidOperationException(_depth > 0
                ? "An after-commit action cannot be registered in a transaction opened by the application: Synapse " +
                  "only holds a savepoint in it and never sees its commit. Run the action after committing that " +
                  "transaction."
                : "An after-commit action needs an open transaction. Register it from the handler of an " +
                  $"{nameof(ITransactional)} request, before the transaction completes.");
        }

        (_afterCommit ??= []).Add(action);
    }

    private async ValueTask<ITransactionScope> BeginSavepointAsync(DbContext[] contexts,
        IDbContextTransaction current,
        CancellationToken cancellationToken)
    {
        // Contexts already sharing the transaction are skipped; only a transaction the application opened on the
        // first context alone leaves some to join here.
        var joined = await JoinAsync(contexts, current.GetDbTransaction(), cancellationToken);
        var name = $"synapse_{Interlocked.Increment(ref _savepointCounter)}";
        try
        {
            await current.CreateSavepointAsync(name, cancellationToken);
        }
        catch
        {
            await LeaveAsync(joined);
            throw;
        }

        return new SavepointScope(this, current, name, joined, ++_depth, _afterCommit?.Count ?? 0);
    }

    private DbContext[] ResolveContexts()
    {
        if (_options.ContextTypes.Count == 0)
        {
            throw new InvalidOperationException(
                $"{nameof(EfCoreTransactionManager)} has no DbContext to open a transaction on. Enlist at least " +
                $"one with services.AddEfCoreTransactions(t => t.{nameof(EfCoreTransactionOptions.Enlist)}<TContext>()).");
        }

        var contexts = new DbContext[_options.ContextTypes.Count];
        for (var i = 0; i < contexts.Length; i++)
        {
            contexts[i] = (DbContext)_services.GetRequiredService(_options.ContextTypes[i]);
        }

        return contexts;
    }

    /// <summary>
    ///     Enlists every context after the first in <paramref name="transaction" />, returning the ones this call
    ///     enlisted so the scope that owns them can release them.
    /// </summary>
    private static async ValueTask<List<DbContext>> JoinAsync(DbContext[] contexts,
        DbTransaction transaction,
        CancellationToken cancellationToken)
    {
        var joined = new List<DbContext>(contexts.Length - 1);
        try
        {
            for (var i = 1; i < contexts.Length; i++)
            {
                var database = contexts[i].Database;
                if (database.CurrentTransaction is { } existing)
                {
                    if (!ReferenceEquals(existing.GetDbTransaction(), transaction))
                    {
                        throw new InvalidOperationException(
                            $"{contexts[i].GetType().Name} is already enlisted in another transaction than " +
                            $"{contexts[0].GetType().Name}'s, so they cannot commit or roll back together.");
                    }

                    continue;
                }

                if (!ReferenceEquals(database.GetDbConnection(), transaction.Connection))
                {
                    throw new InvalidOperationException(
                        $"{contexts[i].GetType().Name} does not use the same DbConnection instance as " +
                        $"{contexts[0].GetType().Name}, so it cannot join its transaction. Register one Scoped " +
                        "connection and pass it to every enlisted context, e.g. " +
                        "AddDbContext<TContext>((sp, o) => o.UseNpgsql(sp.GetRequiredService<NpgsqlConnection>())).");
                }

                await database.UseTransactionAsync(transaction, cancellationToken);
                joined.Add(contexts[i]);
            }
        }
        catch
        {
            await LeaveAsync(joined);
            throw;
        }

        return joined;
    }

    private static async ValueTask LeaveAsync(List<DbContext> joined)
    {
        foreach (var context in joined)
        {
            await context.Database.UseTransactionAsync(null);
        }
    }

    private void EnsureInnermost(int depth)
    {
        if (depth != _depth)
        {
            throw new InvalidOperationException(
                "A transaction scope was completed while a scope nested inside it was still open. Complete " +
                "nested scopes first.");
        }
    }

    private void EnsureNotBroken(IDbContextTransaction transaction)
    {
        if (ReferenceEquals(_brokenTransaction, transaction))
        {
            throw new InvalidOperationException(
                "The transaction cannot be committed: a nested scope failed to roll back to its savepoint, so " +
                "writes that were meant to be undone may still be in it.");
        }
    }

    private void MarkBroken(IDbContextTransaction transaction, int depth)
    {
        _brokenDepth = ReferenceEquals(_brokenTransaction, transaction) ? Math.Min(_brokenDepth, depth) : depth;
        _brokenTransaction = transaction;
    }

    // Rolling back an enclosing scope undoes what the broken one left; rolling back a sibling does not.
    private void MarkRolledBack(IDbContextTransaction transaction, int depth)
    {
        if (ReferenceEquals(_brokenTransaction, transaction) && depth < _brokenDepth)
        {
            _brokenTransaction = null;
        }
    }

    /// <summary>
    ///     Ends the outermost transaction for <see cref="Register" /> and hands over the actions it collected.
    /// </summary>
    private List<Func<CancellationToken, ValueTask>>? TakeAfterCommit()
    {
        var actions = _afterCommit;
        _afterCommit = null;
        _ownsTransaction = false;
        return actions;
    }

    // Drops the actions registered since a nested scope began, when count were registered.
    private void TruncateAfterCommit(int count)
    {
        if (_afterCommit is { } actions && actions.Count > count)
        {
            actions.RemoveRange(count, actions.Count - count);
        }
    }

    private async ValueTask RunAfterCommitAsync(List<Func<CancellationToken, ValueTask>> actions)
    {
        var alreadyRunning = _runningAfterCommit;
        _runningAfterCommit = true;
        foreach (var action in actions)
        {
            try
            {
                // Not the request's token: a caller that went away must not cancel the clean-up of a durable write.
                await action(CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "An after-commit action failed; the transaction stays committed");
            }
        }

        _runningAfterCommit = alreadyRunning;
    }

    /// <summary>
    ///     Dispatches the pending outbox events once the outermost transaction has committed. Never throws: see the
    ///     class remarks.
    /// </summary>
    private async ValueTask FlushOutboxAsync(CancellationToken cancellationToken)
    {
        if (!_options.FlushOutboxOnCommit)
        {
            return;
        }

        // A flush claims any pending event. In a command invoked by an after-commit action, it would dispatch the
        // events of the enclosing request before its remaining actions, so that request does it once they ran.
        if (_runningAfterCommit)
        {
            _deferredFlushes++;
            return;
        }

        // Still one flush per commit: each one is limited to OutboxOptions.BatchSize events.
        var flushes = 1 + _deferredFlushes;
        _deferredFlushes = 0;

        try
        {
            if (_services.GetService<IOutboxCommit>() is { } outboxCommit)
            {
                // A failed dispatch is recorded by the outbox itself (retry, dead letter), and the transaction has
                // committed, so the request's own outcome does not change.
                for (var i = 0; i < flushes; i++)
                {
                    await outboxCommit.CommitAsync(cancellationToken);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Swallowed on purpose, unlike a cancellation anywhere else: the commit has already completed, so
            // surfacing it would report a durable write as canceled.
            _logger.LogInformation(
                "The outbox flush after a committed transaction was canceled; the pending events stay in the outbox");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "The outbox flush after a committed transaction failed; the pending events stay in the outbox");
        }
    }

    private sealed class RootScope(
        EfCoreTransactionManager manager,
        IDbContextTransaction transaction,
        List<DbContext> joined,
        int depth) : ITransactionScope
    {
        private bool _completed;

        public async ValueTask CommitAsync(CancellationToken cancellationToken = default)
        {
            if (_completed)
            {
                throw new InvalidOperationException("The transaction scope has already been completed.");
            }

            manager.EnsureInnermost(depth);
            manager.EnsureNotBroken(transaction);
            // Completed before the commit: if it throws, disposing the transaction below rolls it back, and a
            // second rollback from DisposeAsync would only fail on the disposed transaction.
            _completed = true;
            manager._depth = depth - 1;
            var afterCommit = manager.TakeAfterCommit();
            try
            {
                await transaction.CommitAsync(cancellationToken);
            }
            finally
            {
                await ReleaseAsync();
            }

            // Before the flush: the events are stored and survive a crash, the actions do not.
            if (afterCommit is not null)
            {
                await manager.RunAfterCommitAsync(afterCommit);
            }

            await manager.FlushOutboxAsync(cancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            if (_completed)
            {
                return;
            }

            _completed = true;
            // Depth is only rebalanced here: an out-of-order dispose still rolls back everything it covers.
            manager._depth = depth - 1;
            manager.TakeAfterCommit();
            try
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }
            finally
            {
                await ReleaseAsync();
            }
        }

        private async ValueTask ReleaseAsync()
        {
            try
            {
                await LeaveAsync(joined);
            }
            finally
            {
                await transaction.DisposeAsync();
            }
        }
    }

    private sealed class SavepointScope(
        EfCoreTransactionManager manager,
        IDbContextTransaction transaction,
        string name,
        List<DbContext> joined,
        int depth,
        int afterCommitCount) : ITransactionScope
    {
        private bool _completed;

        public async ValueTask CommitAsync(CancellationToken cancellationToken = default)
        {
            if (_completed)
            {
                throw new InvalidOperationException("The transaction scope has already been completed.");
            }

            manager.EnsureInnermost(depth);
            manager.EnsureNotBroken(transaction);
            // Completed only once the release succeeded, so disposing after a failed release still rolls back.
            await transaction.ReleaseSavepointAsync(name, cancellationToken);
            _completed = true;
            manager._depth = depth - 1;
            await LeaveAsync(joined);
        }

        public async ValueTask DisposeAsync()
        {
            if (_completed)
            {
                return;
            }

            _completed = true;
            manager._depth = depth - 1;
            manager.TruncateAfterCommit(afterCommitCount);
            try
            {
                // ROLLBACK TO leaves the savepoint defined; that is harmless and it disappears with the transaction.
                await transaction.RollbackToSavepointAsync(name, CancellationToken.None);
                manager.MarkRolledBack(transaction, depth);
            }
            catch
            {
                manager.MarkBroken(transaction, depth);
                throw;
            }
            finally
            {
                await LeaveAsync(joined);
            }
        }
    }
}

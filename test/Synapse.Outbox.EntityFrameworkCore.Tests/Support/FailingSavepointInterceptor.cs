using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace UnambitiousFx.Synapse.Outbox.EntityFrameworkCore.Tests.Support;

/// <summary>
///     Makes the next savepoint creation, release or rollback throw once armed. Armed by hand, because EF Core's own
///     <c>SaveChanges</c> also creates and releases savepoints inside a transaction.
/// </summary>
public sealed class FailingSavepointInterceptor : DbTransactionInterceptor
{
    public bool FailNextCreate { get; set; }

    public bool FailNextRelease { get; set; }

    public bool FailNextRollback { get; set; }

    public override ValueTask<InterceptionResult> RollingBackToSavepointAsync(DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default)
    {
        if (FailNextRollback)
        {
            FailNextRollback = false;
            throw new InvalidOperationException("Simulated savepoint rollback failure.");
        }

        return base.RollingBackToSavepointAsync(transaction, eventData, result, cancellationToken);
    }

    public override ValueTask<InterceptionResult> CreatingSavepointAsync(DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default)
    {
        if (FailNextCreate)
        {
            FailNextCreate = false;
            throw new InvalidOperationException("Simulated savepoint creation failure.");
        }

        return base.CreatingSavepointAsync(transaction, eventData, result, cancellationToken);
    }

    public override ValueTask<InterceptionResult> ReleasingSavepointAsync(DbTransaction transaction,
        TransactionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default)
    {
        if (FailNextRelease)
        {
            FailNextRelease = false;
            throw new InvalidOperationException("Simulated savepoint release failure.");
        }

        return base.ReleasingSavepointAsync(transaction, eventData, result, cancellationToken);
    }
}

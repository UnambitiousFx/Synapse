namespace UnambitiousFx.Synapse.Abstractions;

/// <summary>
///     Registers in-process, best-effort actions that run once the outermost transaction has committed: deleting a
///     file no row references any more, clearing a cache entry. For work that must survive a crash, emit an event
///     through the outbox instead.
/// </summary>
/// <remarks>
///     <para>
///         Inject it into the handler of an <see cref="ITransactional" /> request. It is available when the registered
///         <see cref="ITransactionManager" /> also implements this interface, as <c>EfCoreTransactionManager</c> does;
///         with any other manager, resolving it throws an <see cref="InvalidOperationException" />.
///     </para>
///     <para>
///         An implementation runs the actions in registration order, after the outermost commit only. It drops the
///         actions registered in a nested scope that rolls back, and all of them when the transaction rolls back or
///         its commit throws. An action that throws is logged; it changes neither the result of the request nor the
///         actions after it.
///     </para>
///     <para>
///         Like the transaction, it belongs to one dependency injection scope and is not thread-safe.
///     </para>
/// </remarks>
public interface IAfterCommit
{
    /// <summary>
    ///     Registers an action to run after the outermost transaction has committed.
    /// </summary>
    /// <param name="action">
    ///     The action. Its token is not the one of the request: the commit is done, so a caller that goes away must not
    ///     cancel it. <c>EfCoreTransactionManager</c> passes <see cref="CancellationToken.None" />, so an action that
    ///     may hang needs its own timeout.
    /// </param>
    /// <exception cref="InvalidOperationException">
    ///     No transaction is open, or the application opened it itself, so its commit cannot be observed. This includes
    ///     a call made by an action that is already running after the commit.
    /// </exception>
    void Register(Func<CancellationToken, ValueTask> action);
}

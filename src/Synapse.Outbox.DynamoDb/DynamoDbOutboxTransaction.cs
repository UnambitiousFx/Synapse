using Amazon.DynamoDBv2.Model;

namespace UnambitiousFx.Synapse.Outbox.DynamoDb;

/// <summary>
///     Makes the events stored in the current scope part of the application's own DynamoDB transaction.
/// </summary>
/// <remarks>
///     <para>
///         Registered Scoped by <see cref="ServiceCollectionExtensions.AddDynamoDbEventOutbox" />. Between
///         <see cref="Enlist" /> and the disposal of what it returns, an event emitted with <c>EmitMode.Outbox</c> is
///         not written: its write is added to the application's list, which the application then sends with
///         <c>TransactWriteItems</c>. The event is stored if, and only if, that transaction succeeds.
///     </para>
///     <para>
///         At any other time, an event is written at once, on its own. Like the list, it is not thread-safe.
///     </para>
/// </remarks>
public sealed class DynamoDbOutboxTransaction
{
    private Enlistment? _enlistment;

    /// <summary>
    ///     The list that outbox writes are added to, or <see langword="null" /> when they are sent on their own.
    /// </summary>
    internal ICollection<TransactWriteItem>? Current => _enlistment?.Items;

    /// <summary>
    ///     Adds the outbox writes of this scope to <paramref name="items" /> until the returned object is disposed.
    /// </summary>
    /// <remarks>
    ///     Dispose it before sending the transaction: an event added to a list that has already been sent is lost.
    /// </remarks>
    /// <param name="items">The writes of the transaction the application is about to send.</param>
    /// <returns>An object that ends the enlistment when disposed.</returns>
    /// <exception cref="InvalidOperationException">Another list is already enlisted.</exception>
    public IDisposable Enlist(ICollection<TransactWriteItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (_enlistment is not null)
        {
            throw new InvalidOperationException(
                "Outbox writes of this scope already go to another list. Dispose what Enlist returned for it first.");
        }

        return _enlistment = new Enlistment(this, items);
    }

    private sealed class Enlistment(DynamoDbOutboxTransaction owner, ICollection<TransactWriteItem> items) : IDisposable
    {
        public ICollection<TransactWriteItem> Items { get; } = items;

        public void Dispose()
        {
            if (owner._enlistment == this)
            {
                owner._enlistment = null;
            }
        }
    }
}

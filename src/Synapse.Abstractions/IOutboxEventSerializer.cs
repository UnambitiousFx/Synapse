using UnambitiousFx.Functional;

namespace UnambitiousFx.Synapse.Abstractions;

/// <summary>
///     Converts events to and from the form an <see cref="IEventOutboxStorage" /> persists.
/// </summary>
/// <remarks>
///     <c>AddSynapse</c> registers <see cref="OutboxEventSerializer" /> as a singleton, unless the application has
///     registered its own implementation before. Use <see cref="OutboxHeaders" /> for the headers of the entry.
/// </remarks>
public interface IOutboxEventSerializer
{
    /// <summary>
    ///     Converts an event to its name and payload.
    /// </summary>
    /// <typeparam name="TEvent">The type of the event.</typeparam>
    /// <param name="event">The event to store.</param>
    /// <returns>The name and payload to persist.</returns>
    SerializedEvent Serialize<TEvent>(TEvent @event)
        where TEvent : class, IEvent;

    /// <summary>
    ///     Converts a stored name and payload back to an event.
    /// </summary>
    /// <remarks>
    ///     A failure means that this entry cannot be read, and a storage is expected to dead-letter it with the failure's
    ///     message. An exception means that no entry can be read, for example because of a configuration error: a storage
    ///     lets it propagate and leaves the entries pending.
    /// </remarks>
    /// <param name="name">The stored name.</param>
    /// <param name="payload">The stored payload.</param>
    /// <returns>The event, or a failure that says why the entry cannot be read.</returns>
    Result<IEvent> Deserialize(string name, string payload);
}

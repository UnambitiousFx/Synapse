namespace UnambitiousFx.Synapse.Abstractions;

/// <summary>
///     Gives an event the stable name the outbox stores instead of its CLR type name, so the class can be renamed or
///     moved while entries are pending.
/// </summary>
/// <remarks>
///     <para>
///         The name must be unique among the names and aliases of the application's events. It is used for the events
///         registered with <c>AddSynapse</c>, through a generated register group or an event handler; an unregistered
///         event is stored under its type name.
///     </para>
///     <para>
///         During a rolling deployment, instances that do not know the name dead-letter the entry. For an event that is
///         already in use, first release the name as an <see cref="EventAliasAttribute" />, then turn it into the
///         event's name once every instance can read it.
///     </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class EventNameAttribute : Attribute
{
    /// <summary>
    ///     Initializes the attribute.
    /// </summary>
    /// <param name="name">The name to store, for example <c>catalog.book-added</c>.</param>
    /// <exception cref="ArgumentException"><paramref name="name" /> is null, empty or white space.</exception>
    public EventNameAttribute(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Name = name;
    }

    /// <summary>
    ///     Gets the name to store.
    /// </summary>
    public string Name { get; }
}

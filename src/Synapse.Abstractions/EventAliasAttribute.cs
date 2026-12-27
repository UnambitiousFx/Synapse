namespace UnambitiousFx.Synapse.Abstractions;

/// <summary>
///     Declares another name under which stored entries of this event can be read. It is never written.
/// </summary>
/// <remarks>
///     Use it for a name the event had before, or for the name it will get in the next release (see
///     <see cref="EventNameAttribute" />). For a class renamed before it had a stable name, pass its previous type and
///     assembly: <c>"Shop.OldName, Shop.Catalog"</c>.
/// </remarks>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = true, Inherited = false)]
public sealed class EventAliasAttribute : Attribute
{
    /// <summary>
    ///     Initializes the attribute.
    /// </summary>
    /// <param name="name">The name to recognize.</param>
    /// <exception cref="ArgumentException"><paramref name="name" /> is null, empty or white space.</exception>
    public EventAliasAttribute(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Name = name;
    }

    /// <summary>
    ///     Gets the name to recognize.
    /// </summary>
    public string Name { get; }
}

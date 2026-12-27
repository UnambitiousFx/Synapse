using System.Text.Json.Serialization.Metadata;

namespace UnambitiousFx.Synapse.Publish.Outbox;

/// <summary>
///     Provides the JSON metadata used to store outbox events.
/// </summary>
public sealed class OutboxSerializationOptions
{
    /// <summary>
    ///     Gets the resolvers queried in order for the metadata of an event, typically one source-generated
    ///     <c>JsonSerializerContext</c> per module.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         When empty, reflection is used if the application allows it. As soon as it holds a resolver, reflection is
    ///         no longer used: storing an event that no resolver knows throws <see cref="NotSupportedException" />. Add a
    ///         <see cref="DefaultJsonTypeInfoResolver" /> last to keep reflection as a fallback outside Native AOT.
    ///     </para>
    ///     <para>
    ///         Only the metadata is taken from a context. Its options, such as a naming policy, do not apply, so that the
    ///         format of the stored payload does not change.
    ///     </para>
    /// </remarks>
    public IList<IJsonTypeInfoResolver> TypeInfoResolverChain { get; } = [];
}

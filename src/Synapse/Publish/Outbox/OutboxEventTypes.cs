namespace UnambitiousFx.Synapse.Publish.Outbox;

/// <summary>
///     The event types registered by every <c>AddSynapse</c> call so far, so that a name used twice is reported by the
///     call that introduces it.
/// </summary>
internal sealed class OutboxEventTypes : HashSet<Type>;

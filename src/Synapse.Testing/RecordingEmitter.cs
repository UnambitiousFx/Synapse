using System.Collections.Concurrent;
using UnambitiousFx.Functional;
using UnambitiousFx.Functional.Failures;
using UnambitiousFx.Synapse.Abstractions;

namespace UnambitiousFx.Synapse.Testing;

/// <summary>
///     An <see cref="IEmitter" /> for tests: it records every event, dispatches none, and succeeds unless
///     <see cref="Fails{TEvent}" /> says otherwise.
/// </summary>
public sealed class RecordingEmitter : IEmitter
{
    private readonly ConcurrentQueue<EmittedEvent> _events = new();
    private readonly List<(Type EventType, Failure Failure)> _failures = [];

    /// <summary>
    ///     Gets a snapshot of every event received, in order, with its <see cref="EmitMode" />. Events that were told
    ///     to fail are included.
    /// </summary>
    public IReadOnlyList<EmittedEvent> Events => [.. _events];

    /// <summary>
    ///     Gets a snapshot of the received events that are of type <typeparamref name="TEvent" /> or derive from it, in
    ///     order. Events that were told to fail are included.
    /// </summary>
    /// <typeparam name="TEvent">The type of the events to return.</typeparam>
    /// <returns>The matching events, empty when there are none.</returns>
    public IReadOnlyList<TEvent> Emitted<TEvent>()
        where TEvent : class, IEvent
    {
        return [.. _events.Select(e => e.Event).OfType<TEvent>()];
    }

    /// <summary>
    ///     Makes the emission of every event that is of type <typeparamref name="TEvent" />, or derives from it, return
    ///     a failure. When several calls match an event, the last one wins.
    /// </summary>
    /// <typeparam name="TEvent">The type of the events that fail.</typeparam>
    /// <param name="failure">The failure to return.</param>
    /// <returns>The same emitter, for chaining.</returns>
    public RecordingEmitter Fails<TEvent>(Failure failure)
        where TEvent : class, IEvent
    {
        ArgumentNullException.ThrowIfNull(failure);
        _failures.Add((typeof(TEvent), failure));
        return this;
    }

    /// <inheritdoc />
    public ValueTask<Result> EmitAsync<TEvent>(TEvent @event,
        CancellationToken cancellationToken = default)
        where TEvent : class, IEvent
    {
        return EmitAsync(@event, EmitMode.Default, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<Result> EmitAsync<TEvent>(TEvent @event,
        EmitMode emitMode,
        CancellationToken cancellationToken = default)
        where TEvent : class, IEvent
    {
        return ValueTask.FromResult(Record(@event, emitMode));
    }

    /// <inheritdoc />
    public ValueTask<Result> EmitBatchAsync<TEvent>(IEnumerable<TEvent> events,
        CancellationToken cancellationToken = default)
        where TEvent : class, IEvent
    {
        return EmitBatchAsync(events, EmitMode.Default, cancellationToken);
    }

    /// <summary>
    ///     Records every event of the batch. Like the real emitter, it does not stop at the first failing event, and
    ///     returns one failure that counts them instead of the failure of each event.
    /// </summary>
    /// <inheritdoc />
    public ValueTask<Result> EmitBatchAsync<TEvent>(IEnumerable<TEvent> events,
        EmitMode emitMode,
        CancellationToken cancellationToken = default)
        where TEvent : class, IEvent
    {
        var results = events.Select(e => Record(e, emitMode)).ToList();
        var failed = results.Count(r => !r.IsSuccess);

        return ValueTask.FromResult(failed == 0
            ? Result.Success()
            : Result.Failure($"{failed} out of {results.Count} events failed to emit"));
    }

    private Result Record(IEvent @event, EmitMode emitMode)
    {
        ArgumentNullException.ThrowIfNull(@event);
        _events.Enqueue(new EmittedEvent(@event, emitMode));

        var index = _failures.FindLastIndex(f => f.EventType.IsInstanceOfType(@event));
        return index < 0 ? Result.Success() : Result.Failure(_failures[index].Failure);
    }
}

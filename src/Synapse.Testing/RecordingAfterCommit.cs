using UnambitiousFx.Synapse.Abstractions;

namespace UnambitiousFx.Synapse.Testing;

/// <summary>
///     An <see cref="IAfterCommit" /> for tests: it records every action and runs none until the test calls
///     <see cref="RunAsync" />. It needs no open transaction.
/// </summary>
public sealed class RecordingAfterCommit : IAfterCommit
{
    private readonly Queue<Func<CancellationToken, ValueTask>> _actions = new();
    private bool _running;

    /// <summary>
    ///     Gets a snapshot of the registered actions that have not run yet, in order.
    /// </summary>
    public IReadOnlyList<Func<CancellationToken, ValueTask>> Actions => [.. _actions];

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The call is made by an action that is already running.</exception>
    public void Register(Func<CancellationToken, ValueTask> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        if (_running)
        {
            throw new InvalidOperationException(
                "An after-commit action cannot register another one: the transaction is over. Do the work directly.");
        }

        _actions.Enqueue(action);
    }

    /// <summary>
    ///     Runs the registered actions in order, as a commit does, with <see cref="CancellationToken.None" />. Each
    ///     action runs once. Unlike after a real commit, an exception thrown by an action is not swallowed: it reaches
    ///     the caller, and the actions after it stay in <see cref="Actions" />.
    /// </summary>
    /// <returns>A task that completes when every action has run.</returns>
    public async ValueTask RunAsync()
    {
        _running = true;
        try
        {
            while (_actions.TryDequeue(out var action))
            {
                await action(CancellationToken.None);
            }
        }
        finally
        {
            _running = false;
        }
    }
}

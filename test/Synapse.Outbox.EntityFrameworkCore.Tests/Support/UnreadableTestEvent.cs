using UnambitiousFx.Synapse.Abstractions;

namespace UnambitiousFx.Synapse.Outbox.EntityFrameworkCore.Tests.Support;

/// <summary>
///     An event that stores fine but can never be read back: its deserialization runs the test's hook, then throws.
///     The hook runs between the storage reading the row and dead-lettering it, which is where races happen.
/// </summary>
public sealed class UnreadableTestEvent : IEvent
{
    private static readonly AsyncLocal<Action?> Hook = new();

    private readonly string _name = string.Empty;

    public static Action? OnDeserializing
    {
        set => Hook.Value = value;
    }

    public string Name
    {
        get => _name;
        init
        {
            Hook.Value?.Invoke();
            throw new InvalidOperationException("cannot be read back");
        }
    }
}

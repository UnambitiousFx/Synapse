using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using UnambitiousFx.Functional;

namespace UnambitiousFx.Synapse.Abstractions;

/// <summary>
///     Serializes outbox events with System.Text.Json, under the name given by <see cref="EventNameAttribute" /> or, by
///     default, the assembly-qualified type name.
/// </summary>
/// <remarks>
///     A type name is looked up among the known events first, ignoring the assembly version, which needs no
///     reflection. Only a type that is not known is loaded by name, and only when reflection-based JSON is enabled.
/// </remarks>
public sealed partial class OutboxEventSerializer : IOutboxEventSerializer
{
    private readonly Dictionary<Type, string> _namesByType = new();
    private readonly JsonSerializerOptions _options;
    private readonly Dictionary<string, Type> _typesByName = new(StringComparer.Ordinal);

    /// <summary>
    ///     Initializes the serializer.
    /// </summary>
    /// <param name="eventTypes">The events whose names and aliases are recognized.</param>
    /// <param name="typeInfoResolver">
    ///     Provides the JSON metadata of the events, typically a source-generated <c>JsonSerializerContext</c>. It is
    ///     used alone: an event it does not know cannot be serialized. When null, reflection is used if the application
    ///     allows it.
    /// </param>
    /// <exception cref="InvalidOperationException">Two events declare the same name or alias.</exception>
    public OutboxEventSerializer(IEnumerable<Type> eventTypes, IJsonTypeInfoResolver? typeInfoResolver = null)
    {
        ArgumentNullException.ThrowIfNull(eventTypes);
        _options = new JsonSerializerOptions { TypeInfoResolver = typeInfoResolver ?? ReflectionResolver() };

        // Every type name first, so that an alias equal to the name of an existing type is reported too.
        var types = eventTypes.Distinct().ToArray();
        foreach (var type in types)
        {
            if (type.AssemblyQualifiedName is { } typeName)
            {
                _typesByName.TryAdd(typeName, type);
                _typesByName.TryAdd(WithoutVersion(typeName), type);
            }
        }

        foreach (var type in types)
        {
            if (type.GetCustomAttribute<EventNameAttribute>(false) is { } declared)
            {
                AddDeclaredName(declared.Name, type);
                _namesByType.Add(type, declared.Name);
            }

            foreach (var alias in type.GetCustomAttributes<EventAliasAttribute>(false))
            {
                AddDeclaredName(WithoutVersion(alias.Name), type);
            }
        }
    }

    /// <summary>
    ///     Gets a serializer that knows no event in advance: it stores type names and loads the types by reflection.
    /// </summary>
    public static OutboxEventSerializer Default { get; } = new([]);

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">
    ///     Reflection-based JSON is disabled and no JSON metadata was provided.
    /// </exception>
    /// <exception cref="NotSupportedException">The provided JSON metadata does not include the event.</exception>
    public SerializedEvent Serialize<TEvent>(TEvent @event)
        where TEvent : class, IEvent
    {
        ThrowIfNoMetadata();
        var name = _namesByType.GetValueOrDefault(typeof(TEvent)) ?? typeof(TEvent).AssemblyQualifiedName!;
        return new SerializedEvent(name, JsonSerializer.Serialize(@event, _options.GetTypeInfo(typeof(TEvent))));
    }

    /// <inheritdoc />
    /// <remarks>
    ///     An event missing from the provided JSON metadata is a failure, not an exception: only its own entries cannot be
    ///     read, and they must not hold back those of the other events.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    ///     Reflection-based JSON is disabled and no JSON metadata was provided.
    /// </exception>
    public Result<IEvent> Deserialize(string name, string payload)
    {
        ThrowIfNoMetadata();
        var reason = $"Event type '{name}' could not be resolved";
        try
        {
            if (ResolveType(name) is not { } type)
            {
                return Result.Failure<IEvent>($"{reason}: no registered event has this name or alias");
            }

            if (!typeof(IEvent).IsAssignableFrom(type))
            {
                return Result.Failure<IEvent>($"Event type '{name}' does not implement {nameof(IEvent)}");
            }

            reason = $"The payload could not be deserialized as '{type.FullName}'";
            return JsonSerializer.Deserialize(payload, _options.GetTypeInfo(type)) is IEvent @event
                ? Result.Success(@event)
                : Result.Failure<IEvent>($"{reason}: it is a JSON null");
        }
        // Not listed one by one because the event's own constructor or converter can throw anything.
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            return Result.Failure<IEvent>($"{reason}: {ex.Message}");
        }
    }

    [UnconditionalSuppressMessage("Trimming", "IL2057",
        Justification = "Only reached when reflection-based JSON is enabled, which trimming and Native AOT disable.")]
    private Type? ResolveType(string name)
    {
        if (_typesByName.TryGetValue(name, out var type) || _typesByName.TryGetValue(WithoutVersion(name), out type))
        {
            return type;
        }

        // Without an assembly it is a stable name, which no type could match.
        return JsonSerializer.IsReflectionEnabledByDefault && name.Contains(',')
            ? Type.GetType(name, throwOnError: true)
            : null;
    }

    private void AddDeclaredName(string name, Type type)
    {
        if (!_typesByName.TryAdd(name, type) && _typesByName[name] != type)
        {
            throw new InvalidOperationException(
                $"The outbox event name '{name}' is used by both '{_typesByName[name].FullName}' and " +
                $"'{type.FullName}'. Names and aliases must be unique: change one of the [EventName] or [EventAlias] " +
                "attributes.");
        }
    }

    private void ThrowIfNoMetadata()
    {
        if (_options.TypeInfoResolver is null)
        {
            throw new InvalidOperationException(
                "Outbox events cannot be serialized: reflection-based JSON is disabled, as it is under Native AOT, " +
                "and no JSON metadata was provided. Add a source-generated JsonSerializerContext that includes the " +
                "events with ISynapseConfig.ConfigureOutboxSerialization.");
        }
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Only reached when reflection-based JSON is enabled, which trimming and Native AOT disable.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Only reached when reflection-based JSON is enabled, which trimming and Native AOT disable.")]
    private static DefaultJsonTypeInfoResolver? ReflectionResolver()
    {
        return JsonSerializer.IsReflectionEnabledByDefault ? new DefaultJsonTypeInfoResolver() : null;
    }

    private static string WithoutVersion(string typeName)
    {
        return AssemblyDetails().Replace(typeName, string.Empty);
    }

    [GeneratedRegex(@", (?:Version|Culture|PublicKeyToken)=[^,\]]*")]
    private static partial Regex AssemblyDetails();
}

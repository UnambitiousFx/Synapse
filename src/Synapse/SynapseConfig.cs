using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using UnambitiousFx.Functional;
using UnambitiousFx.Synapse.Abstractions;
using UnambitiousFx.Synapse.Contexts;
using UnambitiousFx.Synapse.Pipelines;
using UnambitiousFx.Synapse.Publish;
using UnambitiousFx.Synapse.Publish.Orchestrators;
using UnambitiousFx.Synapse.Publish.Outbox;
using UnambitiousFx.Synapse.Resolvers;
using UnambitiousFx.Synapse.Validation;

namespace UnambitiousFx.Synapse;

internal sealed class SynapseConfig(IServiceCollection services) : ISynapseConfig
{
    private const string OpenGenericBehaviorAotMessage =
        "Open-generic pipeline behaviors require runtime code generation to close over their type arguments " +
        "and are not Native-AOT safe (value-type responses throw at resolution time). Decorate the behavior " +
        "with [PipelineBehavior] so the source generator emits closed registrations instead.";

    private bool _validateOnStart;
    private readonly List<Action<IServiceCollection>> _actions = new();
    private readonly Dictionary<Type, DispatchEventDelegate> _eventDispatchers = new();
    private readonly Dictionary<Type, Delegate> _requestDispatchers = new();
    private readonly Dictionary<Type, Delegate> _voidRequestDispatchers = new();
    private readonly Dictionary<Type, Delegate> _streamRequestDispatchers = new();
    private readonly Dictionary<Type, Func<IPipelineDescriber, PipelineDescription?>> _eventProbes = new();
    private readonly Dictionary<Type, Action<IRequestRegistrationVisitor>> _visits = new();

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    private Type? _contextFactory;

    private EmitMode? _defaultPublisherMode;

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    private Type? _eventOrchestrator;

    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    private Type? _eventOutBoxStorage;

    private ServiceLifetime _eventOutBoxStorageLifetime = ServiceLifetime.Singleton;

    private Action<OutboxOptions> _outboxConfigure = _ => { };
    private Action<OutboxDispatcherOptions>? _outboxDispatcherConfigure;
    private bool _inMemoryOutboxProductionWarning = true;

    // ── Pipeline behaviors ───────────────────────────────────────────────────

    public ISynapseConfig ConfigureBehaviorOrdering(Type behaviorType,
        PipelineStage? stage = null,
        Type? before = null,
        Type? after = null)
    {
        var rule = BehaviorOrderingRule.Create(behaviorType, stage, before, after);
        _actions.Add(svc => svc.AddSingleton(rule));
        return this;
    }

    public ISynapseConfig RegisterRequestPipelineBehavior<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    TBehavior, TRequest>()
        where TBehavior : class, IRequestPipelineBehavior<TRequest>
        where TRequest : IRequest
    {
        _actions.Add(svc => svc.RegisterRequestPipelineBehavior<TBehavior, TRequest>());
        return this;
    }

    public ISynapseConfig RegisterRequestPipelineBehavior<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    TBehavior, TRequest, TResponse>()
        where TBehavior : class, IRequestPipelineBehavior<TRequest, TResponse>
        where TRequest : IRequest<TResponse>
        where TResponse : notnull
    {
        _actions.Add(svc => svc.RegisterRequestPipelineBehavior<TBehavior, TRequest, TResponse>());
        return this;
    }

    public ISynapseConfig RegisterResultPipelineBehavior<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    TBehavior, TRequest>()
        where TBehavior : class, IResultPipelineBehavior<TRequest, Result>
        where TRequest : IRequest
    {
        _actions.Add(svc => svc.RegisterResultPipelineBehavior<TBehavior, TRequest>());
        return this;
    }

    public ISynapseConfig RegisterResultPipelineBehavior<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    TBehavior, TRequest, TResponse>()
        where TBehavior : class, IResultPipelineBehavior<TRequest, Result<TResponse>>
        where TRequest : IRequest<TResponse>
        where TResponse : notnull
    {
        _actions.Add(svc => svc.RegisterResultPipelineBehavior<TBehavior, TRequest, TResponse>());
        return this;
    }

    public ISynapseConfig RegisterEventPipelineBehavior<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    TBehavior, TEvent>()
        where TBehavior : class, IEventPipelineBehavior<TEvent>
        where TEvent : class, IEvent
    {
        _actions.Add(svc => svc.RegisterEventPipelineBehavior<TBehavior, TEvent>());
        return this;
    }

    public ISynapseConfig RegisterStreamRequestPipelineBehavior<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    TBehavior, TRequest, TItem>()
        where TBehavior : class, IStreamRequestPipelineBehavior<TRequest, TItem>
        where TRequest : IStreamRequest<TItem>
        where TItem : notnull
    {
        _actions.Add(svc => svc.RegisterStreamRequestPipelineBehavior<TBehavior, TRequest, TItem>());
        return this;
    }

    public ISynapseConfig RegisterCqrsBoundaryEnforcement<TRequest>()
        where TRequest : IRequest
    {
        _actions.Add(svc => svc.RegisterCqrsBoundaryEnforcement<TRequest>());
        return this;
    }

    public ISynapseConfig RegisterCqrsBoundaryEnforcement<TRequest, TResponse>()
        where TRequest : IRequest<TResponse>
        where TResponse : notnull
    {
        _actions.Add(svc => svc.RegisterCqrsBoundaryEnforcement<TRequest, TResponse>());
        return this;
    }

    public ISynapseConfig RegisterOutboxDiscardOnFailure<TRequest>()
        where TRequest : IRequest
    {
        _actions.Add(svc => svc.RegisterOutboxDiscardOnFailure<TRequest>());
        return this;
    }

    public ISynapseConfig RegisterOutboxDiscardOnFailure<TRequest, TResponse>()
        where TRequest : IRequest<TResponse>
        where TResponse : notnull
    {
        _actions.Add(svc => svc.RegisterOutboxDiscardOnFailure<TRequest, TResponse>());
        return this;
    }

    public ISynapseConfig AddTransactions<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    TManager>(Action<TransactionBehaviorOptions>? configure = null)
        where TManager : class, ITransactionManager
    {
        AddTransactionManager<TManager>(configure);
        // The visitor registers closed behaviors, deduplicated, so calling this twice does not run them twice.
        _actions.Add(svc => svc.AddRequestRegistrationVisitor(new TransactionRegistrationVisitor(svc)));
        return this;
    }

    public ISynapseConfig AddTransactionManager<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    TManager>(Action<TransactionBehaviorOptions>? configure = null)
        where TManager : class, ITransactionManager
    {
        var options = new TransactionBehaviorOptions();
        configure?.Invoke(options);
        _actions.Add(svc =>
        {
            svc.Replace(ServiceDescriptor.Singleton(options));
            svc.Replace(ServiceDescriptor.Scoped<ITransactionManager, TManager>());
            // Only the manager knows which commit is final, so it is the one that provides IAfterCommit.
            svc.TryAddScoped<IAfterCommit>(sp =>
            {
                var manager = sp.GetRequiredService<ITransactionManager>();
                return manager as IAfterCommit ?? throw new InvalidOperationException(
                    $"{manager.GetType().Name} does not support {nameof(IAfterCommit)}. Implement " +
                    $"{nameof(IAfterCommit)} on the transaction manager to run actions after its outermost commit.");
            });
        });
        return this;
    }

    public ISynapseConfig AddOpenGenericRequestPipelineBehavior(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
        Type openGenericBehaviorType)
    {
        return AddOpenGenericBehavior(typeof(IRequestPipelineBehavior<>), openGenericBehaviorType);
    }

    [RequiresDynamicCode(OpenGenericBehaviorAotMessage)]
    public ISynapseConfig AddOpenGenericRequestWithResponsePipelineBehavior(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
        Type openGenericBehaviorType)
    {
        return AddOpenGenericBehavior(typeof(IRequestPipelineBehavior<,>), openGenericBehaviorType);
    }

    [RequiresDynamicCode(OpenGenericBehaviorAotMessage)]
    public ISynapseConfig AddOpenGenericResultPipelineBehavior(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
        Type openGenericBehaviorType)
    {
        return AddOpenGenericBehavior(typeof(IResultPipelineBehavior<,>), openGenericBehaviorType);
    }

    public ISynapseConfig AddOpenGenericEventPipelineBehavior(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
        Type openGenericBehaviorType)
    {
        return AddOpenGenericBehavior(typeof(IEventPipelineBehavior<>), openGenericBehaviorType);
    }

    [RequiresDynamicCode(OpenGenericBehaviorAotMessage)]
    public ISynapseConfig AddOpenGenericStreamRequestPipelineBehavior(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
        Type openGenericBehaviorType)
    {
        return AddOpenGenericBehavior(typeof(IStreamRequestPipelineBehavior<,>), openGenericBehaviorType);
    }

    private ISynapseConfig AddOpenGenericBehavior(
        Type pipelineInterfaceType,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
        Type openGenericBehaviorType)
    {
        _actions.Add(svc => svc.AddScoped(pipelineInterfaceType, openGenericBehaviorType));
        return this;
    }

    // ── Handlers ────────────────────────────────────────────────────────────

    public ISynapseConfig RegisterRequestHandler<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    THandler, TRequest, TResponse>()
        where TResponse : notnull
        where TRequest : IRequest<TResponse>
        where THandler : class, IRequestHandler<TRequest, TResponse>
    {
        _actions.Add(scv => scv.RegisterRequestHandler<THandler, TRequest, TResponse>());
        _requestDispatchers.TryAdd(typeof(TRequest),
            (Func<IRequest<TResponse>, IDependencyResolver, CancellationToken, ValueTask<Result<TResponse>>>)(
                (request, resolver, ct) =>
                {
                    var handler = resolver.GetRequiredService<IRequestHandler<TRequest, TResponse>>();
                    return handler.HandleAsync((TRequest)request, ct);
                }));
        _visits.TryAdd(typeof(IRequestHandler<TRequest, TResponse>), visitor => visitor.VisitRequest<TRequest, TResponse>());
        return this;
    }

    public ISynapseConfig RegisterRequestHandler<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    THandler, TRequest>()
        where TRequest : IRequest
        where THandler : class, IRequestHandler<TRequest>
    {
        _actions.Add(scv => scv.RegisterRequestHandler<THandler, TRequest>());
        _voidRequestDispatchers.TryAdd(typeof(TRequest),
            (Func<IRequest, IDependencyResolver, CancellationToken, ValueTask<Result>>)(
                (request, resolver, ct) =>
                {
                    var handler = resolver.GetRequiredService<IRequestHandler<TRequest>>();
                    return handler.HandleAsync((TRequest)request, ct);
                }));
        _visits.TryAdd(typeof(IRequestHandler<TRequest>), visitor => visitor.VisitRequest<TRequest>());
        return this;
    }

    public ISynapseConfig RegisterEventHandler<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    THandler, TEvent>()
        where THandler : class, IEventHandler<TEvent>
        where TEvent : class, IEvent
    {
        _actions.Add(scv => scv.RegisterEventHandler<THandler, TEvent>());
        _eventDispatchers.TryAdd(typeof(TEvent), (@event,
            dispatcher,
            cancellationToken) =>
        {
            if (@event is not TEvent typedEvent)
            {
                throw new InvalidOperationException(
                    $"Event type mismatch. Expected {typeof(TEvent)}, got {@event.GetType()}");
            }

            return dispatcher.DispatchAsync(typedEvent, cancellationToken);
        });
        _eventProbes.TryAdd(typeof(TEvent), describer => describer.DescribeEvent<TEvent>());
        return this;
    }

    public ISynapseConfig RegisterStreamRequestHandler<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    THandler, TRequest, TItem>()
        where TItem : notnull
        where TRequest : IStreamRequest<TItem>
        where THandler : class, IStreamRequestHandler<TRequest, TItem>
    {
        _actions.Add(svc => svc.RegisterStreamRequestHandler<THandler, TRequest, TItem>());
        _streamRequestDispatchers.TryAdd(typeof(TRequest),
            (Func<IStreamRequest<TItem>, IDependencyResolver, CancellationToken, IAsyncEnumerable<Result<TItem>>>)(
                (request, resolver, ct) =>
                {
                    var handler = resolver.GetRequiredService<IStreamRequestHandler<TRequest, TItem>>();
                    return handler.HandleAsync((TRequest)request, ct);
                }));
        _visits.TryAdd(typeof(IStreamRequestHandler<TRequest, TItem>), visitor => visitor.VisitStreamRequest<TRequest, TItem>());
        return this;
    }

    // ── Conditional handler registration ────────────────────────────────────

    public ISynapseConfig RegisterRequestHandlerWhen<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    THandler, TRequest, TResponse>(Func<bool> condition)
        where TResponse : notnull
        where TRequest : IRequest<TResponse>
        where THandler : class, IRequestHandler<TRequest, TResponse>
    {
        _actions.Add(scv =>
        {
            if (condition())
            {
                scv.RegisterRequestHandler<THandler, TRequest, TResponse>();
                _requestDispatchers.TryAdd(typeof(TRequest),
                    (Func<IRequest<TResponse>, IDependencyResolver, CancellationToken, ValueTask<Result<TResponse>>>)(
                        (request, resolver, ct) =>
                        {
                            var handler = resolver.GetRequiredService<IRequestHandler<TRequest, TResponse>>();
                            return handler.HandleAsync((TRequest)request, ct);
                        }));
                _visits.TryAdd(typeof(IRequestHandler<TRequest, TResponse>), visitor => visitor.VisitRequest<TRequest, TResponse>());
            }
        });
        return this;
    }

    public ISynapseConfig RegisterRequestHandlerWhen<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    THandler, TRequest>(Func<bool> condition)
        where TRequest : IRequest
        where THandler : class, IRequestHandler<TRequest>
    {
        _actions.Add(scv =>
        {
            if (condition())
            {
                scv.RegisterRequestHandler<THandler, TRequest>();
                _voidRequestDispatchers.TryAdd(typeof(TRequest),
                    (Func<IRequest, IDependencyResolver, CancellationToken, ValueTask<Result>>)(
                        (request, resolver, ct) =>
                        {
                            var handler = resolver.GetRequiredService<IRequestHandler<TRequest>>();
                            return handler.HandleAsync((TRequest)request, ct);
                        }));
                _visits.TryAdd(typeof(IRequestHandler<TRequest>), visitor => visitor.VisitRequest<TRequest>());
            }
        });
        return this;
    }

    public ISynapseConfig RegisterEventHandlerWhen<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    THandler, TEvent>(Func<bool> condition)
        where THandler : class, IEventHandler<TEvent>
        where TEvent : class, IEvent
    {
        _actions.Add(scv =>
        {
            if (condition())
            {
                scv.RegisterEventHandler<THandler, TEvent>();
                _eventDispatchers.TryAdd(typeof(TEvent), (@event,
                    dispatcher,
                    cancellationToken) =>
                {
                    if (@event is not TEvent typedEvent)
                    {
                        throw new InvalidOperationException(
                            $"Event type mismatch. Expected {typeof(TEvent)}, got {@event.GetType()}");
                    }

                    return dispatcher.DispatchAsync(typedEvent, cancellationToken);
                });
                _eventProbes.TryAdd(typeof(TEvent), describer => describer.DescribeEvent<TEvent>());
            }
        });
        return this;
    }

    // ── Infrastructure ───────────────────────────────────────────────────────

    public ISynapseConfig SetEventOrchestrator<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    TEventOrchestrator>()
        where TEventOrchestrator : class, IEventOrchestrator
    {
        _eventOrchestrator = typeof(TEventOrchestrator);
        return this;
    }

    public ISynapseConfig AddRegisterGroup(IRegisterGroup group)
    {
        var builder = new DefaultDependencyInjectionBuilder();
        group.Register(builder);

        // If the group also implements IEventDispatcherRegistration (e.g. the source-generated
        // RegisterGroup), register its dispatch delegates eagerly so the _eventDispatchers map
        // is populated before Apply() merges it into EventDispatcherOptions.
        if (group is IEventDispatcherRegistration registration)
        {
            registration.RegisterDispatchers((type, dispatch) => _eventDispatchers.TryAdd(type, dispatch));
        }

        _actions.Add(svc =>
        {
            builder.Apply(svc);

            foreach (var (type, dispatcher) in builder.RequestDispatchers)
            {
                _requestDispatchers.TryAdd(type, dispatcher);
            }

            foreach (var (type, dispatcher) in builder.VoidRequestDispatchers)
            {
                _voidRequestDispatchers.TryAdd(type, dispatcher);
            }

            foreach (var (type, dispatcher) in builder.EventDispatchers)
            {
                _eventDispatchers.TryAdd(type, dispatcher);
            }

            foreach (var (type, dispatcher) in builder.StreamRequestDispatchers)
            {
                _streamRequestDispatchers.TryAdd(type, dispatcher);
            }

            foreach (var (type, probe) in builder.EventProbes)
            {
                _eventProbes.TryAdd(type, probe);
            }

            foreach (var (type, visit) in builder.Visits)
            {
                _visits.TryAdd(type, visit);
            }
        });

        return this;
    }

    public ISynapseConfig SetEventOutboxStorage<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    TEventOutboxStorage>(ServiceLifetime lifetime = ServiceLifetime.Scoped)
        where TEventOutboxStorage : class, IEventOutboxStorage
    {
        _eventOutBoxStorage = typeof(TEventOutboxStorage);
        _eventOutBoxStorageLifetime = lifetime;
        return this;
    }

    public ISynapseConfig SetDefaultPublishingMode(EmitMode mode)
    {
        _defaultPublisherMode = mode;
        return this;
    }

    public ISynapseConfig ConfigureOutbox(Action<OutboxOptions> configure)
    {
        _outboxConfigure = configure;
        return this;
    }

    public ISynapseConfig ConfigureOutboxSerialization(Action<OutboxSerializationOptions> configure)
    {
        _actions.Add(svc => svc.Configure(configure));
        return this;
    }

    public ISynapseConfig AddOutboxDispatcher(Action<OutboxDispatcherOptions>? configure = null)
    {
        _outboxDispatcherConfigure = configure ?? (_ => { });
        return this;
    }

    public ISynapseConfig DisableInMemoryOutboxProductionWarning()
    {
        _inMemoryOutboxProductionWarning = false;
        return this;
    }

    public ISynapseConfig AddValidator<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    TValidator, TRequest>()
        where TValidator : class, IRequestValidator<TRequest>
        where TRequest : IRequest
    {
        _actions.Add(scv => scv.RegisterValidator<TValidator, TRequest>());
        return this;
    }

    public ISynapseConfig AddValidator<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    TValidator, TRequest, TResponse>()
        where TValidator : class, IRequestValidator<TRequest>
        where TRequest : IRequest<TResponse>
        where TResponse : notnull
    {
        _actions.Add(scv => scv.RegisterValidator<TValidator, TRequest, TResponse>());
        return this;
    }

    public ISynapseConfig UseDefaultContextFactory()
    {
        return UseContextFactory<DefaultContextFactory>();
    }

    public ISynapseConfig UseSlimContextFactory()
    {
        return UseContextFactory<SlimContextFactory>();
    }

    public ISynapseConfig UseContextFactory<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    TContextFactory>()
        where TContextFactory : class, IContextFactory
    {
        _contextFactory = typeof(TContextFactory);
        return this;
    }

    public ISynapseConfig ValidateOnStart()
    {
        _validateOnStart = true;
        return this;
    }

    public void Apply()
    {
        foreach (var action in _actions)
        {
            action(services);
        }

        // After the loop: conditional registrations add their visits inside their action.
        services.RecordRequestRegistrations(_visits);

        // The registry replaces the one of an earlier AddSynapse call, so it carries that call's probes over.
        var earlier = services.LastOrDefault(d => d.ServiceType == typeof(SynapseRegistry))?.ImplementationInstance
            as SynapseRegistry;
        if (earlier is not null)
        {
            foreach (var (type, probe) in earlier.EventProbes)
            {
                _eventProbes.TryAdd(type, probe);
            }
        }

        services.AddSingleton(SynapseRegistry.Create(services, RequestProbeVisitor.Collect(services), _eventProbes));

        // A default never replaces what an earlier AddSynapse call chose: a module that only adds its handlers must
        // not move the application's outbox back to memory. An explicit choice replaces it.
        if (_eventOutBoxStorage is not null)
        {
            services.Add(OutboxStorageDescriptor(_eventOutBoxStorage));
        }
        else
        {
            services.TryAdd(OutboxStorageDescriptor(typeof(InMemoryEventOutboxStorage)));
        }

        ApplyInMemoryOutboxProductionWarning();
        ApplyOutboxEventSerializer();

        if (_outboxDispatcherConfigure is not null)
        {
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, OutboxDispatcherService>());
            services.Configure(_outboxDispatcherConfigure);
        }

        if (_validateOnStart)
        {
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, SynapseValidationStartup>());
        }

        if (_contextFactory is not null)
        {
            services.AddScoped(typeof(IContextFactory), _contextFactory);
        }
        else
        {
            services.TryAddScoped<IContextFactory, DefaultContextFactory>();
        }

        if (_eventOrchestrator is not null)
        {
            services.AddScoped(typeof(IEventOrchestrator), _eventOrchestrator);
        }
        else
        {
            services.TryAddScoped<IEventOrchestrator, SequentialEventOrchestrator>();
        }

        if (_defaultPublisherMode is { } mode)
        {
            services.Configure<PublisherOptions>(options => { options.DefaultMode = mode; });
        }

        services.Configure<EventDispatcherOptions>(options =>
        {
            options.DispatchStrategy = DispatchStrategy.Immediate;
            Merge(_eventDispatchers, options.Dispatchers);
        });
        services.Configure<OutboxOptions>(options => { _outboxConfigure(options); });
        services.Configure<InvokerOptions>(opts =>
        {
            Merge(_requestDispatchers, opts.RequestDispatchers);
            Merge(_voidRequestDispatchers, opts.VoidRequestDispatchers);
            Merge(_streamRequestDispatchers, opts.StreamRequestDispatchers);
        });
    }

    private void ApplyOutboxEventSerializer()
    {
        var types = services.FirstOrDefault(d => d.ServiceType == typeof(OutboxEventTypes))?.ImplementationInstance
            as OutboxEventTypes;
        if (types is null)
        {
            types = [];
            services.AddSingleton(types);
        }

        types.UnionWith(_eventDispatchers.Keys);

        // Built only for its check of duplicate names, which must stop the start-up rather than the first event stored.
        _ = new OutboxEventSerializer(types);

        services.TryAddSingleton<IOutboxEventSerializer>(sp =>
        {
            var resolvers = sp.GetRequiredService<IOptions<OutboxSerializationOptions>>().Value.TypeInfoResolverChain;
            return new OutboxEventSerializer(
                sp.GetRequiredService<IOptions<EventDispatcherOptions>>().Value.Dispatchers.Keys,
                resolvers.Count == 0 ? null : JsonTypeInfoResolver.Combine(resolvers.ToArray()));
        });
    }

    // Two AddSynapse calls can know the same type: a generated RegisterGroup also covers the events of the assemblies
    // it references. Both delegates then do the same thing, so the first one stays.
    private static void Merge<TDelegate>(Dictionary<Type, TDelegate> source, Dictionary<Type, TDelegate> target)
    {
        foreach (var (type, dispatcher) in source)
        {
            target.TryAdd(type, dispatcher);
        }
    }

    // If the storage type is already registered as itself (e.g. AddEfCoreEventOutbox<TContext>()),
    // forward IEventOutboxStorage to that registration instead of adding an independent descriptor
    // for the same implementation type — two descriptors mean two instances per scope, so a caller
    // who injects the concrete type directly never sees what IEventOutboxStorage consumers wrote.
    private ServiceDescriptor OutboxStorageDescriptor(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
        Type storage)
    {
        var ownRegistration = services.FirstOrDefault(d => d.ServiceType == storage);
        return ownRegistration is not null
            ? new ServiceDescriptor(typeof(IEventOutboxStorage),
                sp => sp.GetRequiredService(storage), ownRegistration.Lifetime)
            : new ServiceDescriptor(typeof(IEventOutboxStorage), storage, _eventOutBoxStorageLifetime);
    }

    // Disabling the warning in any AddSynapse call disables it for the application, whatever the order of the calls.
    private void ApplyInMemoryOutboxProductionWarning()
    {
        if (!_inMemoryOutboxProductionWarning)
        {
            services.TryAddSingleton<InMemoryOutboxWarningDisabled>();
            foreach (var check in services
                         .Where(d => !d.IsKeyedService &&
                                     d.ImplementationType == typeof(InMemoryOutboxProductionCheck)).ToArray())
            {
                services.Remove(check);
            }
        }
        else if (services.All(d => d.ServiceType != typeof(InMemoryOutboxWarningDisabled)))
        {
            services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, InMemoryOutboxProductionCheck>());
        }
    }

    private sealed class InMemoryOutboxWarningDisabled;
}

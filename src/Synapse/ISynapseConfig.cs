using UnambitiousFx.Functional;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using UnambitiousFx.Synapse.Abstractions;
using UnambitiousFx.Synapse.Pipelines;
using UnambitiousFx.Synapse.Publish.Orchestrators;
using UnambitiousFx.Synapse.Publish.Outbox;

namespace UnambitiousFx.Synapse;

/// <summary>
///     Represents the configuration provider for the mediator, allowing the setup of different
///     components such as handlers, pipelines, and orchestrators.
/// </summary>
public interface ISynapseConfig
{
    private const string OpenGenericBehaviorAotMessage =
        "Open-generic pipeline behaviors require runtime code generation to close over their type arguments " +
        "and are not Native-AOT safe (value-type responses throw at resolution time). Decorate the behavior " +
        "with [PipelineBehavior] so the source generator emits closed registrations instead.";

    // ── Pipeline behaviors ───────────────────────────────────────────────────

    /// <summary>
    ///     Registers a typed request pipeline behavior for a specific request type (without response).
    ///     The behavior is resolved by DI only for requests of type <typeparamref name="TRequest" />.
    /// </summary>
    ISynapseConfig RegisterRequestPipelineBehavior<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
        TBehavior, TRequest>()
        where TBehavior : class, IRequestPipelineBehavior<TRequest>
        where TRequest : IRequest;

    /// <summary>
    ///     Registers a typed request pipeline behavior for a specific request/response pair.
    ///     The behavior is resolved by DI only for requests of type <typeparamref name="TRequest" />.
    /// </summary>
    ISynapseConfig RegisterRequestPipelineBehavior<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
        TBehavior, TRequest, TResponse>()
        where TBehavior : class, IRequestPipelineBehavior<TRequest, TResponse>
        where TRequest : IRequest<TResponse>
        where TResponse : notnull;

    /// <summary>
    ///     Registers a typed event pipeline behavior for a specific event type.
    ///     The behavior is resolved by DI only when dispatching events of type <typeparamref name="TEvent" />.
    /// </summary>
    ISynapseConfig RegisterEventPipelineBehavior<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
        TBehavior, TEvent>()
        where TBehavior : class, IEventPipelineBehavior<TEvent>
        where TEvent : class, IEvent;

    /// <summary>
    ///     Registers a typed stream pipeline behavior for a specific request/item pair.
    ///     The behavior is resolved by DI only for streaming requests of type <typeparamref name="TRequest" />.
    /// </summary>
    ISynapseConfig RegisterStreamRequestPipelineBehavior<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
        TBehavior, TRequest, TItem>()
        where TBehavior : class, IStreamRequestPipelineBehavior<TRequest, TItem>
        where TRequest : IStreamRequest<TItem>
        where TItem : notnull;

    /// <summary>
    ///     Declares where a behavior runs relative to the others: the runtime equivalent of
    ///     <c>[PipelineBehavior(Stage = ..., Before = ..., After = ...)]</c>, for behaviors the source generator does
    ///     not see (registered by hand, or shipped in a package). Calling it again for the same behavior adds
    ///     constraints. The order is resolved when a pipeline is first built, and <c>ValidateSynapse</c> reports a
    ///     cycle (SYN005) or a constraint that contradicts the stages (SYN006) at startup.
    /// </summary>
    /// <param name="behaviorType">
    ///     The behavior: an open-generic definition such as <c>typeof(AuditBehavior&lt;,&gt;)</c> to cover every closed
    ///     form, or a concrete type.
    /// </param>
    /// <param name="stage">The stage the behavior runs in, or <c>null</c> to keep the one implied by its <c>Order</c>.</param>
    /// <param name="before">A behavior this one runs before (outside of), matched like <paramref name="behaviorType" />, or <c>null</c>.</param>
    /// <param name="after">A behavior this one runs after (inside of), matched like <paramref name="behaviorType" />, or <c>null</c>.</param>
    /// <returns>The same config, for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="behaviorType" /> is <c>null</c>.</exception>
    /// <exception cref="ArgumentException">
    ///     Nothing is declared, <paramref name="stage" /> is not a defined stage, or <paramref name="before" /> or
    ///     <paramref name="after" /> names the behavior itself.
    /// </exception>
    /// <exception cref="NotSupportedException">
    ///     This implementation does not override the default. Synapse's own config always does; the default only
    ///     exists so implementations written before this member keep compiling.
    /// </exception>
    ISynapseConfig ConfigureBehaviorOrdering(Type behaviorType,
        PipelineStage? stage = null,
        Type? before = null,
        Type? after = null)
    {
        // Ignoring the declaration would silently reorder the pipeline, so a config that cannot store it refuses it.
        throw new NotSupportedException(
            $"{GetType()} does not support behavior ordering declarations. Override ConfigureBehaviorOrdering.");
    }

    /// <summary>
    ///     Registers CQRS boundary enforcement for a specific request type (no-response form).
    /// </summary>
    /// <remarks>
    ///     Use this for handlers the source generator cannot see — handlers registered manually at runtime
    ///     (e.g. <see cref="RegisterRequestHandler{THandler,TRequest}" />) or declared in assemblies the
    ///     generator does not scan. Handlers the generator discovers are wired automatically when the assembly
    ///     carries <c>[assembly: SynapseGlobalBehavior(typeof(CqrsBoundaryEnforcementBehavior&lt;&gt;))]</c>. The
    ///     registration is deduplicated and
    ///     runs outermost via <see cref="IOrderedPipelineBehavior.First" />, so calling this for a request that
    ///     the generator also covers is harmless (the behavior is wired at most once). Registration is closed
    ///     (Native-AOT safe).
    /// </remarks>
    ISynapseConfig RegisterCqrsBoundaryEnforcement<TRequest>()
        where TRequest : IRequest;

    /// <summary>
    ///     Registers CQRS boundary enforcement for a specific request/response pair.
    /// </summary>
    /// <remarks>
    ///     Use this for handlers the source generator cannot see — handlers registered manually at runtime
    ///     (e.g. <see cref="RegisterRequestHandler{THandler,TRequest,TResponse}" />) or declared in assemblies
    ///     the generator does not scan. Handlers the generator discovers are wired automatically when the
    ///     assembly carries <c>[assembly: SynapseGlobalBehavior(typeof(CqrsBoundaryEnforcementBehavior&lt;,&gt;))]</c>.
    ///     The registration is deduplicated and runs outermost via <see cref="IOrderedPipelineBehavior.First" />, so calling this for
    ///     a request that the generator also covers is harmless (the behavior is wired at most once). Registration
    ///     is closed (Native-AOT safe).
    /// </remarks>
    ISynapseConfig RegisterCqrsBoundaryEnforcement<TRequest, TResponse>()
        where TRequest : IRequest<TResponse>
        where TResponse : notnull;

    /// <summary>
    ///     Registers <see cref="OutboxDiscardOnFailureBehavior{TRequest}" /> for a specific request type (no-response
    ///     form): the outbox events the request stored are discarded when it fails or throws.
    /// </summary>
    /// <remarks>
    ///     Only meaningful with the in-memory outbox storage, which is not enlisted in the database transaction.
    ///     Handlers the source generator discovers are wired automatically when the assembly carries
    ///     <c>[assembly: SynapseGlobalBehavior(typeof(OutboxDiscardOnFailureBehavior&lt;&gt;))]</c>; this method is for
    ///     the ones it cannot see. The registration is deduplicated and closed (Native-AOT safe).
    /// </remarks>
    ISynapseConfig RegisterOutboxDiscardOnFailure<TRequest>()
        where TRequest : IRequest;

    /// <summary>
    ///     Registers <see cref="OutboxDiscardOnFailureBehavior{TRequest,TResponse}" /> for a specific request/response
    ///     pair. See the no-response overload.
    /// </summary>
    ISynapseConfig RegisterOutboxDiscardOnFailure<TRequest, TResponse>()
        where TRequest : IRequest<TResponse>
        where TResponse : notnull;

    /// <summary>
    ///     Runs every <see cref="ITransactional" /> request inside a transaction opened by
    ///     <typeparamref name="TManager" />: it commits when the handler returns a successful <c>Result</c> and rolls
    ///     back when the handler returns a failure or throws. Other requests are not affected.
    /// </summary>
    /// <remarks>
    ///     Registers <typeparamref name="TManager" /> as the Scoped <see cref="ITransactionManager" /> and the
    ///     transaction behavior, closed over each <see cref="ITransactional" /> request handler (both in the same
    ///     <c>AddSynapse</c> and registered later). It is Native-AOT safe. Calling it twice, or combining it with
    ///     <c>[assembly: SynapseGlobalBehavior(typeof(TransactionBehavior&lt;,&gt;))]</c>, runs the behavior once. The
    ///     attribute closes it over every request, and requests that are not <see cref="ITransactional" /> pass through.
    /// </remarks>
    /// <param name="configure">Optionally sets the behavior's pipeline order.</param>
    /// <typeparam name="TManager">The transaction manager, e.g. <c>EfCoreTransactionManager</c>.</typeparam>
    /// <returns>The same config, for chaining.</returns>
    ISynapseConfig AddTransactions<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
        TManager>(Action<TransactionBehaviorOptions>? configure = null)
        where TManager : class, ITransactionManager;

    /// <summary>
    ///     Registers <typeparamref name="TManager" /> as the Scoped <see cref="ITransactionManager" /> and the
    ///     options of <see cref="TransactionBehavior{TRequest,TResult}" />, without registering the behavior itself.
    /// </summary>
    /// <remarks>
    ///     For apps that wire the behavior themselves instead of <see cref="AddTransactions{TManager}" />: use
    ///     <c>[assembly: SynapseGlobalBehavior(typeof(TransactionBehavior&lt;,&gt;))]</c>, or per request with
    ///     <see cref="RegisterResultPipelineBehavior{TBehavior,TRequest}" />. A later call replaces the manager and
    ///     options of an earlier one. <see cref="IAfterCommit" /> resolves to the manager when it implements it, and
    ///     throws otherwise.
    /// </remarks>
    /// <param name="configure">Optionally sets the behavior's pipeline order.</param>
    /// <typeparam name="TManager">The transaction manager, e.g. <c>EfCoreTransactionManager</c>.</typeparam>
    /// <returns>The same config, for chaining.</returns>
    ISynapseConfig AddTransactionManager<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
        TManager>(Action<TransactionBehaviorOptions>? configure = null)
        where TManager : class, ITransactionManager;

    /// <summary>
    ///     Registers a result pipeline behavior closed over <see cref="Result" /> for a request type without
    ///     response. Prefer <c>[PipelineBehavior]</c> on an open-generic behavior: the source generator then
    ///     registers it for every request, in both shapes.
    /// </summary>
    ISynapseConfig RegisterResultPipelineBehavior<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
        TBehavior, TRequest>()
        where TBehavior : class, IResultPipelineBehavior<TRequest, Result>
        where TRequest : IRequest;

    /// <summary>
    ///     Registers a result pipeline behavior closed over <see cref="Result{TValue}" /> for a request/response pair.
    /// </summary>
    ISynapseConfig RegisterResultPipelineBehavior<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
        TBehavior, TRequest, TResponse>()
        where TBehavior : class, IResultPipelineBehavior<TRequest, Result<TResponse>>
        where TRequest : IRequest<TResponse>
        where TResponse : notnull;

    /// <summary>
    ///     Registers an open-generic result pipeline behavior (e.g. <c>typeof(ValidationBehavior&lt;,&gt;)</c>
    ///     implementing <see cref="IResultPipelineBehavior{TRequest,TResult}" />) for every request, in both shapes,
    ///     using the MS DI open-generic registration mechanism.
    /// </summary>
    /// <param name="openGenericBehaviorType">An open-generic type with two type parameters (request, result).</param>
    [RequiresDynamicCode(OpenGenericBehaviorAotMessage)]
    ISynapseConfig AddOpenGenericResultPipelineBehavior(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
        Type openGenericBehaviorType);

    /// <summary>
    ///     Registers an open-generic request pipeline behavior (no-response form) using the MS DI open-generic
    ///     registration mechanism. The container closes the generic type on resolution.
    ///     Use this for cross-cutting library behaviors (e.g. logging, CQRS enforcement) that apply to all request types.
    /// </summary>
    /// <param name="openGenericBehaviorType">
    ///     An open-generic type with one type parameter, e.g. <c>typeof(SimpleLoggingBehavior&lt;&gt;)</c>.
    ///     Must implement <c>IRequestPipelineBehavior&lt;TRequest&gt;</c>.
    /// </param>
    ISynapseConfig AddOpenGenericRequestPipelineBehavior(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
        Type openGenericBehaviorType);

    /// <summary>
    ///     Registers an open-generic request pipeline behavior (with-response form) using the MS DI open-generic
    ///     registration mechanism. The container closes the generic type on resolution.
    ///     Use this for cross-cutting library behaviors (e.g. logging, CQRS enforcement) that apply to all request types.
    /// </summary>
    /// <param name="openGenericBehaviorType">
    ///     An open-generic type with two type parameters, e.g. <c>typeof(SimpleLoggingBehavior&lt;,&gt;)</c>.
    ///     Must implement <c>IRequestPipelineBehavior&lt;TRequest, TResponse&gt;</c>.
    /// </param>
    [RequiresDynamicCode(OpenGenericBehaviorAotMessage)]
    ISynapseConfig AddOpenGenericRequestWithResponsePipelineBehavior(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
        Type openGenericBehaviorType);

    /// <summary>
    ///     Registers an open-generic event pipeline behavior using the MS DI open-generic registration mechanism.
    /// </summary>
    /// <param name="openGenericBehaviorType">
    ///     An open-generic type with one type parameter, e.g. <c>typeof(SimpleLoggingEventBehavior&lt;&gt;)</c>.
    ///     Must implement <c>IEventPipelineBehavior&lt;TEvent&gt;</c>.
    /// </param>
    ISynapseConfig AddOpenGenericEventPipelineBehavior(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
        Type openGenericBehaviorType);

    /// <summary>
    ///     Registers an open-generic stream pipeline behavior using the MS DI open-generic registration mechanism.
    /// </summary>
    /// <param name="openGenericBehaviorType">
    ///     An open-generic type with two type parameters.
    ///     Must implement <c>IStreamRequestPipelineBehavior&lt;TRequest, TItem&gt;</c>.
    /// </param>
    [RequiresDynamicCode(OpenGenericBehaviorAotMessage)]
    ISynapseConfig AddOpenGenericStreamRequestPipelineBehavior(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
        Type openGenericBehaviorType);

    // ── Handlers ────────────────────────────────────────────────────────────

    /// <summary>
    ///     Registers a request handler within the mediator configuration.
    /// </summary>
    ISynapseConfig RegisterRequestHandler<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
        THandler, TRequest, TResponse>()
        where TResponse : notnull
        where TRequest : IRequest<TResponse>
        where THandler : class, IRequestHandler<TRequest, TResponse>;

    /// <summary>
    ///     Registers a request handler (no-response) within the mediator configuration.
    /// </summary>
    ISynapseConfig RegisterRequestHandler<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
        THandler, TRequest>()
        where TRequest : IRequest
        where THandler : class, IRequestHandler<TRequest>;

    /// <summary>
    ///     Registers an event handler for a specific event type.
    /// </summary>
    ISynapseConfig RegisterEventHandler<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
        THandler, TEvent>()
        where THandler : class, IEventHandler<TEvent>
        where TEvent : class, IEvent;

    /// <summary>
    ///     Registers a streaming request handler.
    /// </summary>
    ISynapseConfig RegisterStreamRequestHandler<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
        THandler, TRequest, TItem>()
        where TItem : notnull
        where TRequest : IStreamRequest<TItem>
        where THandler : class, IStreamRequestHandler<TRequest, TItem>;

    // ── Conditional handler registration ────────────────────────────────────

    /// <summary>
    ///     Registers a request handler conditionally based on a predicate evaluated at service collection build time.
    /// </summary>
    ISynapseConfig RegisterRequestHandlerWhen<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
        THandler, TRequest, TResponse>(Func<bool> condition)
        where TResponse : notnull
        where TRequest : IRequest<TResponse>
        where THandler : class, IRequestHandler<TRequest, TResponse>;

    /// <summary>
    ///     Registers a request handler (no-response) conditionally.
    /// </summary>
    ISynapseConfig RegisterRequestHandlerWhen<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
        THandler, TRequest>(Func<bool> condition)
        where TRequest : IRequest
        where THandler : class, IRequestHandler<TRequest>;

    /// <summary>
    ///     Registers an event handler conditionally.
    /// </summary>
    ISynapseConfig RegisterEventHandlerWhen<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
        THandler, TEvent>(Func<bool> condition)
        where THandler : class, IEventHandler<TEvent>
        where TEvent : class, IEvent;

    // ── Infrastructure ───────────────────────────────────────────────────────

    /// <summary>
    ///     Specifies the event orchestrator implementation.
    /// </summary>
    ISynapseConfig SetEventOrchestrator<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
        TEventOrchestrator>()
        where TEventOrchestrator : class, IEventOrchestrator;

    /// <summary>
    ///     Adds a register group to the mediator configuration.
    /// </summary>
    ISynapseConfig AddRegisterGroup(IRegisterGroup group);

    /// <summary>
    ///     Configures the mediator to use the specified implementation for event outbox storage.
    /// </summary>
    /// <param name="lifetime">
    ///     The DI lifetime to register the storage with. Defaults to <see cref="ServiceLifetime.Scoped"/>,
    ///     which is required for a storage backed by a scoped dependency such as a <c>DbContext</c>. Pass
    ///     <see cref="ServiceLifetime.Singleton"/> explicitly for a storage that is thread-safe and holds no
    ///     scoped dependency, such as the built-in in-memory one.
    /// </param>
    ISynapseConfig SetEventOutboxStorage<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
        TEventOutboxStorage>(ServiceLifetime lifetime = ServiceLifetime.Scoped)
        where TEventOutboxStorage : class, IEventOutboxStorage;

    /// <summary>
    ///     Sets the default publishing mode for events.
    /// </summary>
    ISynapseConfig SetDefaultPublishingMode(EmitMode mode);

    /// <summary>
    ///     Configures options for the outbox retry, dead-letter and batch processing features.
    /// </summary>
    ISynapseConfig ConfigureOutbox(Action<OutboxOptions> configure);

    /// <summary>
    ///     Provides the JSON metadata of the events stored in the outbox. Required under Native AOT.
    /// </summary>
    /// <remarks>
    ///     <code>
    ///     cfg.ConfigureOutboxSerialization(o =&gt; o.TypeInfoResolverChain.Add(CatalogJsonContext.Default));
    ///     </code>
    ///     Calls add up, so each module can add its own context. The in-memory storage does not serialize events and
    ///     ignores this.
    /// </remarks>
    /// <param name="configure">Adds the source-generated contexts.</param>
    /// <returns>The same config, for chaining.</returns>
    ISynapseConfig ConfigureOutboxSerialization(Action<OutboxSerializationOptions> configure);

    /// <summary>
    ///     Adds a hosted service that polls the outbox and dispatches pending events in the background, so events
    ///     stored with <see cref="EmitMode.Outbox" /> are delivered without an explicit
    ///     <see cref="IOutboxCommit.CommitAsync" /> call. That call keeps working alongside it.
    /// </summary>
    /// <remarks>
    ///     Several instances of an application can run the dispatcher against one shared storage when the storage
    ///     implements <see cref="IClaimableOutboxStorage" />, as the built-in in-memory and EF Core storages do. Only
    ///     generic-host applications start hosted services.
    /// </remarks>
    /// <param name="configure">Optionally configures the polling interval.</param>
    /// <returns>The same config, for chaining.</returns>
    ISynapseConfig AddOutboxDispatcher(Action<OutboxDispatcherOptions>? configure = null);

    /// <summary>
    ///     Stops Synapse from logging a startup warning when the in-memory outbox storage runs in a Production
    ///     environment.
    /// </summary>
    /// <remarks>
    ///     Use it when the application never emits with <see cref="EmitMode.Outbox" />, so there are no pending events
    ///     to lose and the warning is noise. Keep the warning if the outbox is used: the in-memory storage loses
    ///     pending events on restart.
    /// </remarks>
    /// <returns>The same config, for chaining.</returns>
    ISynapseConfig DisableInMemoryOutboxProductionWarning();

    /// <summary>
    ///     Adds a request validator.
    /// </summary>
    ISynapseConfig AddValidator<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
        TValidator, TRequest>()
        where TValidator : class, IRequestValidator<TRequest>
        where TRequest : IRequest;

    /// <summary>
    ///     Adds a request validator for requests that return a typed response.
    /// </summary>
    ISynapseConfig AddValidator<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
        TValidator, TRequest, TResponse>()
        where TValidator : class, IRequestValidator<TRequest>
        where TRequest : IRequest<TResponse>
        where TResponse : notnull;

    /// <summary>
    ///     Configures the mediator to use the default context factory implementation.
    /// </summary>
    ISynapseConfig UseDefaultContextFactory();

    /// <summary>
    ///     Configures the mediator to use the slim context factory implementation for improved performance.
    /// </summary>
    ISynapseConfig UseSlimContextFactory();

    /// <summary>
    ///     Configures the mediator to use a custom context factory implementation.
    /// </summary>
    ISynapseConfig UseContextFactory<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
        TContextFactory>()
        where TContextFactory : class, IContextFactory;

    /// <summary>
    ///     Validates the Synapse configuration when the host starts and fails the start when it is invalid, instead
    ///     of failing at the first request. Errors throw <see cref="SynapseValidationException" />; warnings are
    ///     logged. Only generic-host applications start hosted services; elsewhere call
    ///     <c>ValidateSynapse()</c> yourself. See <see cref="SynapseValidationExtensions.ValidateSynapse" />.
    ///     The check runs on a dedicated thread with a large stack, which avoids a dependency-injection deadlock that
    ///     small stacks can trigger under Native AOT.
    /// </summary>
    /// <returns>The same config, for chaining.</returns>
    ISynapseConfig ValidateOnStart();

    /// <summary>
    ///     Applies the current configuration to set up the mediator.
    /// </summary>
    void Apply();
}

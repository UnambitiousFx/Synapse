using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UnambitiousFx.Synapse.Generator;

/// <summary>
///     SynapseGenerator is responsible for generating source code at compile-time
///     as part of the incremental source generation process within the compilation
///     pipeline. It interacts with the Roslyn API and implements the IIncrementalGenerator
///     interface to enable efficient and reusable code generation.
/// </summary>
/// <remarks>
///     This generator is primarily used to process input syntax and semantic information
///     from the compilation, to generate source files dynamically.
/// </remarks>
[Generator]
public class SynapseGenerator : IIncrementalGenerator
{
    private const string BaseNamespace = "UnambitiousFx.Synapse";
    private const string AbstractionsNamespace = $"{BaseNamespace}.Abstractions";
    private const string ShortRequestHandlerAttributeName = "RequestHandler";
    private const string ShortEventHandlerAttributeName = "EventHandler";
    private const string ShortRequestStreamHandlerAttributeName = "StreamRequestHandler";
    private const string LongRequestHandlerAttributeName = $"{ShortRequestHandlerAttributeName}Attribute";
    private const string LongEventHandlerAttributeName = $"{ShortEventHandlerAttributeName}Attribute";
    private const string LongRequestStreamHandlerAttributeName = $"{ShortRequestStreamHandlerAttributeName}Attribute";
    private const string FullRequestHandlerAttributeName = $"{AbstractionsNamespace}.{LongRequestHandlerAttributeName}";
    private const string FullEventHandlerAttributeName = $"{AbstractionsNamespace}.{LongEventHandlerAttributeName}";
    private const string FullPipelineBehaviorAttributeName = $"{AbstractionsNamespace}.PipelineBehaviorAttribute";
    private const string FullValidatorAttributeName = $"{AbstractionsNamespace}.ValidatorAttribute";
    private const string GlobalBehaviorAttributeName = "SynapseGlobalBehaviorAttribute";

    private const string FullGlobalBehaviorAttributeName =
        $"{AbstractionsNamespace}.{GlobalBehaviorAttributeName}";

    private const string FullRegisterGroupAttributeName = $"{AbstractionsNamespace}.RegisterGroupAttribute";

    private const string FullRequestStreamHandlerAttributeName =
        $"{AbstractionsNamespace}.{LongRequestStreamHandlerAttributeName}";

    // Validator discovery metadata names.
    private const string RequestValidatorInterfaceName = $"{AbstractionsNamespace}.IRequestValidator";
    private const string RequestInterfaceName = $"{AbstractionsNamespace}.IRequest";

    // Pipeline interface metadata names (without arity suffix — appended when matching)
    private const string RequestPipelineBehaviorInterfaceName = $"{AbstractionsNamespace}.IRequestPipelineBehavior";
    private const string EventPipelineBehaviorInterfaceName = $"{AbstractionsNamespace}.IEventPipelineBehavior";

    private const string StreamRequestPipelineBehaviorInterfaceName =
        $"{AbstractionsNamespace}.IStreamRequestPipelineBehavior";

    private const string ResultPipelineBehaviorInterfaceName =
        $"{AbstractionsNamespace}.IResultPipelineBehavior";

    private const string FunctionalNamespace = "UnambitiousFx.Functional";

    /// <summary>
    ///     Display format that yields the fully-qualified name (with <c>global::</c> prefix and the full
    ///     enclosing-type chain) but omits generic type parameters — so nested types register correctly and
    ///     open-generic behaviors keep a base name the factory can close with type arguments.
    /// </summary>
    private static readonly SymbolDisplayFormat FullyQualifiedNoGenericsFormat = new(
        SymbolDisplayGlobalNamespaceStyle.Included,
        SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        SymbolDisplayGenericsOptions.None);

    /// <summary>
    ///     Renders a concrete response/item type ready for emission as a generic type argument. Uses Roslyn's
    ///     <see cref="SymbolDisplayFormat.FullyQualifiedFormat" />, which correctly globalizes every type shape
    ///     — including value tuples, pointers, function pointers, arrays and nullability — so the result needs
    ///     no further string munging (see known issue 012).
    /// </summary>
    private static string ToEmitName(ITypeSymbol symbol)
    {
        return symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
    }

    private static string GetFullyQualifiedName(GeneratorAttributeSyntaxContext ctx, string @namespace, string className)
    {
        return ctx.TargetSymbol is INamedTypeSymbol symbol
            ? symbol.ToDisplayString(FullyQualifiedNoGenericsFormat)
            : $"{@namespace}.{className}";
    }

    /// <summary>
    ///     Initializes the SynapseGenerator by registering post-initialization output with the provided
    ///     <see cref="IncrementalGeneratorInitializationContext" />. This method is called during the
    ///     generator's setup phase to define the generator's behavior, such as adding generated source code.
    /// </summary>
    /// <param name="context">
    ///     The initialization context provided by the Roslyn API. It provides methods and registration points
    ///     that allow the generator to specify how it interacts with the compilation process.
    /// </param>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        // Get the compilation
        var compilationProvider = context.CompilationProvider;

        // Resolve the root namespace used for the fallback (no [RegisterGroup] class) output. The MSBuild
        // RootNamespace is the source of truth and is surfaced to generators as build_property.RootNamespace;
        // it can differ from the assembly name (e.g. assembly "App" with RootNamespace "Keeple.Auth.App").
        // Fall back to the assembly-attribute/assembly-name heuristic when the property is absent.
        var rootNamespaceProvider = context.AnalyzerConfigOptionsProvider
            .Combine(compilationProvider)
            .Select(static (tuple, _) =>
            {
                var (options, compilation) = tuple;
                if (options.GlobalOptions.TryGetValue("build_property.RootNamespace", out var rootNamespace)
                    && !string.IsNullOrWhiteSpace(rootNamespace))
                {
                    return rootNamespace;
                }

                return compilation.GetRootNamespaceFromAssemblyAttributes();
            });


        var requestHandlerWithResponseDetails = context.SyntaxProvider.ForAttributeWithMetadataName(
            $"{FullRequestHandlerAttributeName}`2", static (node,
                _) =>
            {
                var isClass = node is ClassDeclarationSyntax;

                return isClass;
            },
            static (ctx,
                _) => GetRequestHandlerDetail(ctx));
        var requestHandlerWithoutResponseDetails = context.SyntaxProvider.ForAttributeWithMetadataName(
            $"{FullRequestHandlerAttributeName}`1", static (node,
                _) =>
            {
                var isClass = node is ClassDeclarationSyntax;

                return isClass;
            },
            static (ctx,
                _) => GetRequestHandlerDetail(ctx));
        var eventHandlerDetails = context.SyntaxProvider.ForAttributeWithMetadataName(
            $"{FullEventHandlerAttributeName}`1", static (node,
                _) =>
            {
                var isClass = node is ClassDeclarationSyntax;

                return isClass;
            },
            static (ctx,
                _) => GetEventHandlerDetail(ctx));

        var streamRequestDetails = context.SyntaxProvider.ForAttributeWithMetadataName(
            $"{FullRequestStreamHandlerAttributeName}`2", static (node,
                _) =>
            {
                var isClass = node is ClassDeclarationSyntax;

                return isClass;
            },
            static (ctx,
                _) => GetStreamRequestHandlerDetail(ctx));

        var allHandlerDetails = requestHandlerWithResponseDetails.Collect()
            .Combine(requestHandlerWithoutResponseDetails.Collect())
            .Select(static (tuple,
                _) => tuple.Left.AddRange(tuple.Right))
            .Combine(eventHandlerDetails.Collect())
            .Select(static (tuple,
                _) => tuple.Left.AddRange(tuple.Right))
            .Combine(streamRequestDetails.Collect())
            .Select(static (tuple,
                _) => tuple.Left.AddRange(tuple.Right));

        // Collect [PipelineBehavior]-decorated classes
        var behaviorDetails = context.SyntaxProvider.ForAttributeWithMetadataName(
            FullPipelineBehaviorAttributeName,
            static (node, _) => node is ClassDeclarationSyntax,
            static (ctx, _) => GetBehaviorDetail(ctx))
            .Collect();

        // Collect [Validator]-decorated classes
        var validatorDetails = context.SyntaxProvider.ForAttributeWithMetadataName(
            FullValidatorAttributeName,
            static (node, _) => node is ClassDeclarationSyntax,
            static (ctx, _) => GetValidatorDetail(ctx))
            .Collect();

        // Collect behaviors requested globally via [assembly: SynapseGlobalBehavior(typeof(...))]. A runtime
        // fluent call is invisible to the generator, so global registration is expressed as an assembly
        // attribute the generator can see and turn into closed (AOT-safe) registrations.
        var globalBehaviorProvider = compilationProvider
            .Select(static (compilation, _) => ExtractGlobalBehaviors(compilation));

        // Discover every request/event/stream handler target visible in the compilation — including
        // those declared in referenced assemblies — so an assembly's open-generic behaviors can be
        // cross-producted against the whole reference graph (closed, AOT-safe registrations), not just
        // same-assembly handlers. Like ExtractEventInfo, this rides on the compilation and therefore
        // re-runs on every edit; that matches the existing event-dispatcher tradeoff.
        var behaviorTargetsProvider = compilationProvider
            .Select(static (compilation, _) => ExtractAllBehaviorTargets(compilation));

        var crossAssemblyDisabledProvider = compilationProvider
            .Select(static (compilation, _) => compilation.IsCrossAssemblyBehaviorsDisabled());

        // Extract event info here so it can be folded into the RegisterGroup output (RegisterGroup
        // now also implements IEventDispatcherRegistration — no separate file is generated).
        var eventInfoProvider = compilationProvider
            .Select(static (compilation, _) => ExtractEventInfo(compilation));

        // Discover an optional user-declared [RegisterGroup] partial class. When present (and valid) the
        // generated register group is emitted as a partial of that class — its namespace, name and
        // accessibility win over the default `public sealed class RegisterGroup` in the root namespace.
        var registerGroupTargetProvider = context.SyntaxProvider.ForAttributeWithMetadataName(
                FullRegisterGroupAttributeName,
                static (node, _) => node is ClassDeclarationSyntax,
                static (ctx, _) => GetRegisterGroupTarget(ctx))
            .Collect();

        var combinedProvider = allHandlerDetails
            .Combine(rootNamespaceProvider)
            .Combine(behaviorDetails)
            .Combine(globalBehaviorProvider)
            .Combine(behaviorTargetsProvider)
            .Combine(crossAssemblyDisabledProvider)
            .Combine(validatorDetails)
            .Combine(eventInfoProvider)
            .Combine(registerGroupTargetProvider);

        context.RegisterSourceOutput(combinedProvider, static (ctx, tuple) =>
        {
            var ((((((((details, rootNamespace), behaviors), globalBehaviors), behaviorTargets),
                crossAssemblyDisabled), validatorScans), eventInfo), registerGroupTargets) = tuple;

            // Resolve the optional user-declared [RegisterGroup] partial class. A single valid target
            // (top-level, non-generic, partial) redirects the output to a partial of that class; invalid or
            // duplicate targets are reported and suppress emission; no target falls back to the default
            // sealed RegisterGroup in the resolved root namespace.
            var registerGroupTarget = ResolveRegisterGroupTarget(ctx, registerGroupTargets, out var hasTarget);

            ctx.ReportDiagnostic(Diagnostic.Create(
                new DiagnosticDescriptor(
                    "MDG005",
                    "RegisterGroup generation started",
                    "RegisterGroup generation started with {0} handlers and root namespace {1}",
                    "Synapse.Generator",
                    DiagnosticSeverity.Info,
                    true),
                Location.None,
                details.Length, rootNamespace));

            // MDG001 only applies to the fallback path: a valid [RegisterGroup] class supplies its own
            // namespace, so the assembly root namespace is irrelevant there.
            if (registerGroupTarget is null && !hasTarget && string.IsNullOrEmpty(rootNamespace))
            {
                ctx.ReportDiagnostic(Diagnostic.Create(
                    new DiagnosticDescriptor(
                        "MDG001",
                        "Root namespace not found",
                        "Root namespace could not be determined. Please ensure assembly has a root namespace defined.",
                        "Synapse.Generator",
                        DiagnosticSeverity.Error,
                        true),
                    Location.None));
                return;
            }

            if (details.Length == 0)
            {
                ctx.ReportDiagnostic(Diagnostic.Create(
                    new DiagnosticDescriptor(
                        "MDG002",
                        "No handler found",
                        "No handler found in this assembly. Use RequestHandlerAttribute or EventHandlerAttribute to mark a class as a handler.",
                        "Synapse.Generator",
                        DiagnosticSeverity.Info,
                        true),
                    Location.None));
            }
            else
            {
                foreach (var detail in details)
                {
                    if (detail is null)
                    {
                        ctx.ReportDiagnostic(Diagnostic.Create(
                            new DiagnosticDescriptor(
                                "MDG004",
                                "Null handler found",
                                "Null handler found in this assembly. Use RequestHandlerAttribute or EventHandlerAttribute to mark a class as a handler.",
                                "Synapse.Generator",
                                DiagnosticSeverity.Warning,
                                true),
                            Location.None));
                    }
                    else
                    {
                        ctx.ReportDiagnostic(Diagnostic.Create(
                            new DiagnosticDescriptor(
                                "MDG003",
                                "Handler found",
                                $"Handler {detail.Value.ClassName}",
                                "Synapse.Generator",
                                DiagnosticSeverity.Info,
                                true),
                            detail.Value.Location?.ToLocation() ?? Location.None));
                    }
                }
            }

            // Validate behaviors — warn if a [PipelineBehavior] class implements no pipeline interface,
            // and flatten the per-class scans into the list of behaviors to emit. A single class can
            // implement several pipeline interfaces, so each scan may contribute multiple behaviors.
            var behaviorList = ImmutableArray.CreateBuilder<BehaviorDetail>();
            var orderingList = new List<BehaviorOrderingDetail>();
            foreach (var scan in behaviors)
            {
                if (scan is null)
                {
                    continue;
                }

                if (scan.Value.Behaviors.Count == 0)
                {
                    ctx.ReportDiagnostic(Diagnostic.Create(
                        new DiagnosticDescriptor(
                            "MDG008",
                            "Invalid pipeline behavior",
                            "[PipelineBehavior] is applied to a class that does not implement any known pipeline interface. Ensure the class implements IRequestPipelineBehavior<>, IResultPipelineBehavior<,>, IEventPipelineBehavior<>, or IStreamRequestPipelineBehavior<,>.",
                            "Synapse.Generator",
                            DiagnosticSeverity.Warning,
                            true),
                        scan.Value.Location?.ToLocation() ?? Location.None));
                    continue;
                }

                if (scan.Value.Ordering is { } ordering)
                {
                    orderingList.Add(ordering);
                }

                foreach (var behavior in scan.Value.Behaviors)
                {
                    // A class type parameter not bound by the implemented interface cannot be inferred when the
                    // behavior is closed over a handler. Emitting a registration anyway would produce code that
                    // fails to compile (CS0305), so report a clear error and skip this behavior instead.
                    if (behavior.HasUnbindableTypeParameter)
                    {
                        ctx.ReportDiagnostic(Diagnostic.Create(
                            new DiagnosticDescriptor(
                                "MDG010",
                                "Open-generic behavior has uninferable type parameter",
                                $"Open-generic behavior '{behavior.ClassName}' has a type parameter that is not bound by the pipeline interface it implements, so it cannot be closed over a handler. Remove the extra type parameter or bind it through the interface.",
                                "Synapse.Generator",
                                DiagnosticSeverity.Error,
                                true),
                            scan.Value.Location?.ToLocation() ?? Location.None));
                        continue;
                    }

                    behaviorList.Add(behavior);
                }
            }

            // Report diagnostics for [assembly: SynapseGlobalBehavior(typeof(...))] entries that could not be
            // used, then fold the usable global behaviors into the same emit list as [PipelineBehavior] classes
            // (subject to the same MDG010 uninferable-type-parameter guard).
            foreach (var diagnostic in globalBehaviors.Diagnostics)
            {
                var (id, title, message) = diagnostic.Problem switch
                {
                    GlobalBehaviorProblem.NotAType => (
                        "MDG012", "Invalid global behavior",
                        "[SynapseGlobalBehavior] requires a typeof(...) argument naming a pipeline behavior type."),
                    GlobalBehaviorProblem.NoPipelineInterface => (
                        "MDG013", "Invalid global behavior",
                        $"[SynapseGlobalBehavior(typeof({diagnostic.TypeName}))] names a type that implements no known pipeline interface. Ensure it implements IRequestPipelineBehavior<>, IResultPipelineBehavior<,>, IEventPipelineBehavior<>, or IStreamRequestPipelineBehavior<,>."),
                    GlobalBehaviorProblem.Inaccessible => (
                        "MDG014", "Inaccessible global behavior",
                        $"[SynapseGlobalBehavior(typeof({diagnostic.TypeName}))] names a non-public type; the generated registration cannot reference it. Make the behavior type public."),
                    _ => ("MDG012", "Invalid global behavior", "[SynapseGlobalBehavior] entry could not be used.")
                };

                ctx.ReportDiagnostic(Diagnostic.Create(
                    new DiagnosticDescriptor(id, title, message, "Synapse.Generator", DiagnosticSeverity.Error, true),
                    Location.None));
            }

            foreach (var behavior in globalBehaviors.Behaviors)
            {
                if (behavior.HasUnbindableTypeParameter)
                {
                    ctx.ReportDiagnostic(Diagnostic.Create(
                        new DiagnosticDescriptor(
                            "MDG010",
                            "Open-generic behavior has uninferable type parameter",
                            $"Open-generic behavior '{behavior.ClassName}' has a type parameter that is not bound by the pipeline interface it implements, so it cannot be closed over a handler. Remove the extra type parameter or bind it through the interface.",
                            "Synapse.Generator",
                            DiagnosticSeverity.Error,
                            true),
                        Location.None));
                    continue;
                }

                behaviorList.Add(behavior);
            }

            // Stage/Before/After: report what the generator can prove wrong (cycles, constraints that contradict
            // declared stages), then emit one ordering registration per behavior. Constraints that depend on a
            // runtime Order are left to ValidateSynapse.
            orderingList.AddRange(globalBehaviors.Orderings);
            var orderings = BehaviorOrderingAnalysis.Deduplicate(orderingList);
            BehaviorOrderingAnalysis.Report(ctx, orderings);

            // Validate validators — warn if a [Validator] class implements no IRequestValidator<> interface,
            // and collect the rest for emission.
            var validatorList = ImmutableArray.CreateBuilder<ValidatorDetail>();
            foreach (var scan in validatorScans)
            {
                if (scan is null)
                {
                    continue;
                }

                if (scan.Value.Detail is not { } validator)
                {
                    if (scan.Value.AmbiguousResponseRequest is { } ambiguousRequest)
                    {
                        ctx.ReportDiagnostic(Diagnostic.Create(
                            new DiagnosticDescriptor(
                                "MDG011",
                                "Ambiguous validator response type",
                                $"Request '{ambiguousRequest}' implements multiple IRequest<TResponse>; the validator response type cannot be determined unambiguously. Implement a single IRequest<TResponse>.",
                                "Synapse.Generator",
                                DiagnosticSeverity.Error,
                                true),
                            scan.Value.Location?.ToLocation() ?? Location.None));
                        continue;
                    }

                    ctx.ReportDiagnostic(Diagnostic.Create(
                        new DiagnosticDescriptor(
                            "MDG009",
                            "Invalid validator",
                            "[Validator] is applied to a class that does not implement IRequestValidator<>. Ensure the class implements IRequestValidator<TRequest>.",
                            "Synapse.Generator",
                            DiagnosticSeverity.Warning,
                            true),
                        scan.Value.Location?.ToLocation() ?? Location.None));
                    continue;
                }

                validatorList.Add(validator);
            }

            EventNameAnalysis.Report(ctx, eventInfo.Names);

            // Report event-type diagnostics alongside the RegisterGroup output (dispatcher registration
            // is now folded into RegisterGroup; no separate file is generated).
            if (eventInfo.EventTypes.Length == 0)
            {
                ctx.ReportDiagnostic(Diagnostic.Create(
                    new DiagnosticDescriptor(
                        "MDG006",
                        "No event types found",
                        "No IEvent implementations found in this assembly. Event dispatcher registrations will not be generated.",
                        "Synapse.Generator",
                        DiagnosticSeverity.Info,
                        true),
                    Location.None));
            }
            else
            {
                ctx.ReportDiagnostic(Diagnostic.Create(
                    new DiagnosticDescriptor(
                        "MDG007",
                        "Event dispatcher registration included in RegisterGroup",
                        "Generating event dispatcher registrations for {0} event types with {1} handlers (included in RegisterGroup.g.cs)",
                        "Synapse.Generator",
                        DiagnosticSeverity.Info,
                        true),
                    Location.None,
                    eventInfo.EventTypes.Length,
                    eventInfo.HandlerTypes.Length));
            }

            // A [RegisterGroup] class was declared but is invalid (not partial, nested, generic, or more
            // than one) — the diagnostics are already reported; suppress emission rather than emit a
            // conflicting default type in the root namespace.
            if (hasTarget && registerGroupTarget is null)
            {
                return;
            }

            var (emitNamespace, emitClassName) = RegisterGroupNaming.Resolve(rootNamespace,
                registerGroupTarget is { } target ? (target.Namespace, target.ClassName) : null);
            var emitAsPartial = registerGroupTarget is not null;

            ctx.AddSource("RegisterGroup.g.cs",
                RegisterGroupFactory.Create(emitNamespace, emitClassName, emitAsPartial, AbstractionsNamespace,
                    details, behaviorList.ToImmutable(), behaviorTargets, crossAssemblyDisabled,
                    validatorList.ToImmutable(), eventInfo, orderings));
        });
    }

    /// <summary>
    ///     Captures the shape of a class decorated with <c>[RegisterGroup]</c>: its namespace, name and the
    ///     modifiers that determine whether the generator can emit a matching partial (partial, top-level,
    ///     non-generic). Validation and diagnostics are deferred to <see cref="ResolveRegisterGroupTarget" />.
    /// </summary>
    private static RegisterGroupTarget? GetRegisterGroupTarget(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetNode is not ClassDeclarationSyntax classDeclaration)
        {
            return null;
        }

        var className = classDeclaration.Identifier.ValueText;
        var @namespace = classDeclaration.GetNamespace();
        var isPartial = classDeclaration.Modifiers.Any(SyntaxKind.PartialKeyword);
        var isNested = classDeclaration.Parent is TypeDeclarationSyntax;
        var isGeneric = classDeclaration.TypeParameterList is { Parameters.Count: > 0 };
        var location = LocationInfo.CreateFrom(classDeclaration.GetLocation());

        return new RegisterGroupTarget(@namespace, className, isPartial, isNested, isGeneric, location);
    }

    /// <summary>
    ///     Validates the discovered <c>[RegisterGroup]</c> targets and returns the single usable one, or null.
    ///     Reports MDG015 (more than one), MDG016 (not partial) and MDG017 (nested or generic).
    ///     <paramref name="hasTarget" /> is true when at least one <c>[RegisterGroup]</c> class was declared —
    ///     used by the caller to suppress the default fallback output even when the target is unusable.
    /// </summary>
    private static RegisterGroupTarget? ResolveRegisterGroupTarget(SourceProductionContext ctx,
        ImmutableArray<RegisterGroupTarget?> targets, out bool hasTarget)
    {
        var valid = targets.Where(t => t is not null).Select(t => t!.Value).ToArray();
        hasTarget = valid.Length > 0;

        if (valid.Length == 0)
        {
            return null;
        }

        if (valid.Length > 1)
        {
            foreach (var target in valid)
            {
                ctx.ReportDiagnostic(Diagnostic.Create(
                    new DiagnosticDescriptor(
                        "MDG015",
                        "Multiple [RegisterGroup] classes",
                        "More than one class is marked with [RegisterGroup]; declare at most one per assembly.",
                        "Synapse.Generator",
                        DiagnosticSeverity.Error,
                        true),
                    target.Location?.ToLocation() ?? Location.None));
            }

            return null;
        }

        var candidate = valid[0];

        if (candidate.IsNested || candidate.IsGeneric)
        {
            ctx.ReportDiagnostic(Diagnostic.Create(
                new DiagnosticDescriptor(
                    "MDG017",
                    "Invalid [RegisterGroup] class",
                    "A [RegisterGroup] class must be a top-level, non-generic class.",
                    "Synapse.Generator",
                    DiagnosticSeverity.Error,
                    true),
                candidate.Location?.ToLocation() ?? Location.None));
            return null;
        }

        if (!candidate.IsPartial)
        {
            ctx.ReportDiagnostic(Diagnostic.Create(
                new DiagnosticDescriptor(
                    "MDG016",
                    "[RegisterGroup] class must be partial",
                    "A [RegisterGroup] class must be declared 'partial' so the generator can emit its implementation.",
                    "Synapse.Generator",
                    DiagnosticSeverity.Error,
                    true),
                candidate.Location?.ToLocation() ?? Location.None));
            return null;
        }

        return candidate;
    }

    private static HandlerDetail? GetStreamRequestHandlerDetail(GeneratorAttributeSyntaxContext ctx)
    {
        foreach (var attribute in ctx.Attributes)
        {
            if (!(attribute.AttributeClass?.Name is LongRequestStreamHandlerAttributeName
                    or ShortRequestStreamHandlerAttributeName))
                // wrong attribute
            {
                continue;
            }

            if (ctx.TargetNode is not ClassDeclarationSyntax classDeclaration)
                // not a class
            {
                continue;
            }

            var className = classDeclaration.Identifier.ValueText;
            var @namespace = classDeclaration.GetNamespace();
            var (requestType, responseType, requestSatisfying, responseSatisfying, requestShape, responseShape) =
                GetRequestInfo(attribute);
            var location = LocationInfo.CreateFrom(classDeclaration.GetLocation());
            var handlerType = HandlerType.StreamRequestHandler;
            var fullyQualifiedName = GetFullyQualifiedName(ctx, @namespace, className);
            return new HandlerDetail(handlerType, className, @namespace, fullyQualifiedName, requestType, responseType,
                location, requestSatisfying, responseSatisfying, requestShape, responseShape);
        }

        return null;
    }

    private static HandlerDetail? GetRequestHandlerDetail(GeneratorAttributeSyntaxContext ctx)
    {
        foreach (var attribute in ctx.Attributes)
        {
            if (!(attribute.AttributeClass?.Name is LongRequestHandlerAttributeName
                    or ShortRequestHandlerAttributeName))
                // wrong attribute
            {
                continue;
            }

            if (ctx.TargetNode is not ClassDeclarationSyntax classDeclaration)
                // not a class
            {
                continue;
            }

            var className = classDeclaration.Identifier.ValueText;
            var @namespace = classDeclaration.GetNamespace();
            var (requestType, responseType, requestSatisfying, responseSatisfying, requestShape, responseShape) =
                GetRequestInfo(attribute);


            var location = LocationInfo.CreateFrom(classDeclaration.GetLocation());
            var handlerType = HandlerType.RequestHandler;
            var fullyQualifiedName = GetFullyQualifiedName(ctx, @namespace, className);
            return new HandlerDetail(handlerType, className, @namespace, fullyQualifiedName, requestType, responseType,
                location, requestSatisfying, responseSatisfying, requestShape, responseShape);
        }

        return null;
    }

    private static HandlerDetail? GetEventHandlerDetail(GeneratorAttributeSyntaxContext ctx)
    {
        foreach (var attribute in ctx.Attributes)
        {
            if (!(attribute.AttributeClass?.Name is LongEventHandlerAttributeName or ShortEventHandlerAttributeName))
                // wrong attribute
            {
                continue;
            }

            if (ctx.TargetNode is not ClassDeclarationSyntax classDeclaration)
                // not a class
            {
                continue;
            }

            var className = classDeclaration.Identifier.ValueText;
            var @namespace = classDeclaration.GetNamespace();
            var (requestType, responseType, requestSatisfying, responseSatisfying, requestShape, responseShape) =
                GetRequestInfo(attribute);

            var location = LocationInfo.CreateFrom(classDeclaration.GetLocation());

            var fullyQualifiedName = GetFullyQualifiedName(ctx, @namespace, className);
            return new HandlerDetail(HandlerType.EventHandler, className, @namespace, fullyQualifiedName, requestType,
                responseType, location, requestSatisfying, responseSatisfying, requestShape, responseShape);
        }

        return null;
    }

    private static BehaviorScan? GetBehaviorDetail(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetNode is not ClassDeclarationSyntax classDeclaration)
        {
            return null;
        }

        if (ctx.TargetSymbol is not INamedTypeSymbol classSymbol)
        {
            return null;
        }

        var location = LocationInfo.CreateFrom(classDeclaration.GetLocation());

        var ordering = ctx.Attributes.Length > 0
            ? BehaviorOrderingDetail.From(ctx.Attributes[0], classSymbol, ctx.SemanticModel.Compilation, location)
            : null;

        // An empty Behaviors collection signals MDG008 (no known pipeline interface implemented).
        return new BehaviorScan(location, EquatableArray<BehaviorDetail>.From(AnalyzeBehaviorSymbol(classSymbol)),
            ordering);
    }

    /// <summary>
    ///     Symbol-only analysis of a behavior class: walks the implemented pipeline interfaces and produces a
    ///     <see cref="BehaviorDetail" /> for each, capturing arity, constraints, special constraints and the
    ///     closing-type-argument map. Shared by <c>[PipelineBehavior]</c> discovery (which has syntax) and the
    ///     <c>[assembly: SynapseGlobalBehavior(typeof(...))]</c> path (which only has the type symbol, possibly
    ///     from a referenced assembly). A class may implement more than one pipeline interface, so the result
    ///     can hold multiple behaviors; an empty list means no known pipeline interface is implemented.
    /// </summary>
    internal static List<BehaviorDetail> AnalyzeBehaviorSymbol(INamedTypeSymbol classSymbol)
    {
        var isOpenGeneric = classSymbol.IsGenericType;
        var className = classSymbol.Name;
        var @namespace = classSymbol.ContainingNamespace?.ToDisplayString() ?? string.Empty;
        var fullyQualifiedName = classSymbol.ToDisplayString(FullyQualifiedNoGenericsFormat);

        // A class may implement more than one pipeline interface — emit a behavior for each, rather
        // than arbitrarily picking the first one found in AllInterfaces.
        var behaviors = new List<BehaviorDetail>();
        foreach (var iface in classSymbol.AllInterfaces)
        {
            if (!iface.IsGenericType)
            {
                continue;
            }

            var ifaceNamespace = iface.ContainingNamespace?.ToDisplayString() ?? string.Empty;
            var ifaceFullName = $"{ifaceNamespace}.{iface.MetadataName}";

            if (ifaceFullName == $"{RequestPipelineBehaviorInterfaceName}`1" && iface.TypeArguments.Length == 1)
            {
                var requestType = isOpenGeneric
                    ? iface.TypeArguments[0].Name
                    : ToEmitName(iface.TypeArguments[0]);
                behaviors.Add(new BehaviorDetail(className, @namespace, fullyQualifiedName, BehaviorKind.Request,
                    isOpenGeneric, requestType, null, GetConstraintNames(iface.TypeArguments[0]), default,
                    BuildClosingTypeArgumentMap(classSymbol, iface, isOpenGeneric),
                    GetSpecialConstraints(iface.TypeArguments[0])));
            }
            else if (ifaceFullName == $"{RequestPipelineBehaviorInterfaceName}`2" && iface.TypeArguments.Length == 2)
            {
                var requestType = isOpenGeneric
                    ? iface.TypeArguments[0].Name
                    : ToEmitName(iface.TypeArguments[0]);
                var responseType = isOpenGeneric
                    ? iface.TypeArguments[1].Name
                    : ToEmitName(iface.TypeArguments[1]);
                behaviors.Add(new BehaviorDetail(className, @namespace, fullyQualifiedName,
                    BehaviorKind.RequestWithResponse, isOpenGeneric, requestType, responseType,
                    GetConstraintNames(iface.TypeArguments[0]), GetConstraintNames(iface.TypeArguments[1]),
                    BuildClosingTypeArgumentMap(classSymbol, iface, isOpenGeneric),
                    GetSpecialConstraints(iface.TypeArguments[0]), GetSpecialConstraints(iface.TypeArguments[1])));
            }
            else if (ifaceFullName == $"{EventPipelineBehaviorInterfaceName}`1" && iface.TypeArguments.Length == 1)
            {
                var eventType = isOpenGeneric
                    ? iface.TypeArguments[0].Name
                    : ToEmitName(iface.TypeArguments[0]);
                behaviors.Add(new BehaviorDetail(className, @namespace, fullyQualifiedName, BehaviorKind.Event,
                    isOpenGeneric, eventType, null, GetConstraintNames(iface.TypeArguments[0]), default,
                    BuildClosingTypeArgumentMap(classSymbol, iface, isOpenGeneric),
                    GetSpecialConstraints(iface.TypeArguments[0])));
            }
            else if (ifaceFullName == $"{StreamRequestPipelineBehaviorInterfaceName}`2" &&
                     iface.TypeArguments.Length == 2)
            {
                var requestType = isOpenGeneric
                    ? iface.TypeArguments[0].Name
                    : ToEmitName(iface.TypeArguments[0]);
                var itemType = isOpenGeneric
                    ? iface.TypeArguments[1].Name
                    : ToEmitName(iface.TypeArguments[1]);
                behaviors.Add(new BehaviorDetail(className, @namespace, fullyQualifiedName, BehaviorKind.StreamRequest,
                    isOpenGeneric, requestType, itemType, GetConstraintNames(iface.TypeArguments[0]),
                    GetConstraintNames(iface.TypeArguments[1]),
                    BuildClosingTypeArgumentMap(classSymbol, iface, isOpenGeneric),
                    GetSpecialConstraints(iface.TypeArguments[0]), GetSpecialConstraints(iface.TypeArguments[1])));
            }
            else if (ifaceFullName == $"{ResultPipelineBehaviorInterfaceName}`2" && iface.TypeArguments.Length == 2)
            {
                AddResultBehaviors(behaviors, classSymbol, iface, isOpenGeneric, className, @namespace,
                    fullyQualifiedName);
            }
        }

        return behaviors;
    }

    /// <summary>
    ///     Analyzes an <c>IResultPipelineBehavior&lt;TRequest, TResult&gt;</c> implementation. An open
    ///     <c>TResult</c> applies to both request shapes, so it yields one behavior per shape; a concrete
    ///     <c>Result</c> or <c>Result&lt;TResponse&gt;</c> yields only the matching shape.
    /// </summary>
    private static void AddResultBehaviors(List<BehaviorDetail> behaviors,
        INamedTypeSymbol classSymbol,
        INamedTypeSymbol iface,
        bool isOpenGeneric,
        string className,
        string @namespace,
        string fullyQualifiedName)
    {
        var requestArg = iface.TypeArguments[0];
        var resultArg = iface.TypeArguments[1];
        var requestType = isOpenGeneric ? requestArg.Name : ToEmitName(requestArg);
        var map = BuildResultClosingTypeArgumentMap(classSymbol, requestArg, resultArg, isOpenGeneric);

        if (resultArg is ITypeParameterSymbol)
        {
            behaviors.Add(new BehaviorDetail(className, @namespace, fullyQualifiedName, BehaviorKind.ResultRequest,
                isOpenGeneric, requestType, null, GetConstraintNames(requestArg), default, map,
                GetSpecialConstraints(requestArg)));
            behaviors.Add(new BehaviorDetail(className, @namespace, fullyQualifiedName,
                BehaviorKind.ResultRequestWithResponse, isOpenGeneric, requestType, null,
                GetConstraintNames(requestArg), default, map, GetSpecialConstraints(requestArg)));
            return;
        }

        // Any other IResult implementation is not a request result Synapse can close over.
        if (resultArg is not INamedTypeSymbol { Name: "Result" } result
            || result.ContainingNamespace?.ToDisplayString() != FunctionalNamespace)
        {
            return;
        }

        if (result.Arity == 0)
        {
            behaviors.Add(new BehaviorDetail(className, @namespace, fullyQualifiedName, BehaviorKind.ResultRequest,
                isOpenGeneric, requestType, null, GetConstraintNames(requestArg), default, map,
                GetSpecialConstraints(requestArg)));
            return;
        }

        var responseArg = result.TypeArguments[0];
        var responseType = isOpenGeneric && responseArg is ITypeParameterSymbol
            ? responseArg.Name
            : ToEmitName(responseArg);
        behaviors.Add(new BehaviorDetail(className, @namespace, fullyQualifiedName,
            BehaviorKind.ResultRequestWithResponse, isOpenGeneric, requestType, responseType,
            GetConstraintNames(requestArg), GetConstraintNames(responseArg), map,
            GetSpecialConstraints(requestArg), GetSpecialConstraints(responseArg)));
    }

    /// <summary>
    ///     Like <see cref="BuildClosingTypeArgumentMap" /> for a result behavior: the class parameter bound to
    ///     <c>TRequest</c> maps to <c>0</c>, the one bound to <c>TResult</c> to <c>2</c> (the whole result type),
    ///     and the one bound to <c>TResponse</c> inside <c>Result&lt;TResponse&gt;</c> to <c>1</c>.
    /// </summary>
    private static EquatableArray<int> BuildResultClosingTypeArgumentMap(INamedTypeSymbol classSymbol,
        ITypeSymbol requestArg,
        ITypeSymbol resultArg,
        bool isOpenGeneric)
    {
        if (!isOpenGeneric || classSymbol.TypeParameters.Length == 0)
        {
            return default;
        }

        var map = new int[classSymbol.TypeParameters.Length];
        for (var i = 0; i < map.Length; i++)
        {
            map[i] = -1;
        }

        Bind(requestArg, 0);
        Bind(resultArg, 2);
        if (resultArg is INamedTypeSymbol { Arity: 1 } result)
        {
            Bind(result.TypeArguments[0], 1);
        }

        return EquatableArray<int>.From(map);

        void Bind(ITypeSymbol argument, int slot)
        {
            if (argument is ITypeParameterSymbol { TypeParameterKind: TypeParameterKind.Type } typeParameter
                && SymbolEqualityComparer.Default.Equals(typeParameter.ContainingType, classSymbol)
                && typeParameter.Ordinal < map.Length)
            {
                map[typeParameter.Ordinal] = slot;
            }
        }
    }

    private static ValidatorScan? GetValidatorDetail(GeneratorAttributeSyntaxContext ctx)
    {
        if (ctx.TargetNode is not ClassDeclarationSyntax classDeclaration)
        {
            return null;
        }

        if (ctx.TargetSymbol is not INamedTypeSymbol classSymbol)
        {
            return null;
        }

        var className = classDeclaration.Identifier.ValueText;
        var @namespace = classDeclaration.GetNamespace();
        var fullyQualifiedName = classSymbol.ToDisplayString(FullyQualifiedNoGenericsFormat);
        var location = LocationInfo.CreateFrom(classDeclaration.GetLocation());

        foreach (var iface in classSymbol.AllInterfaces)
        {
            if (!iface.IsGenericType || iface.TypeArguments.Length != 1)
            {
                continue;
            }

            var ifaceNamespace = iface.ContainingNamespace?.ToDisplayString() ?? string.Empty;
            var ifaceFullName = $"{ifaceNamespace}.{iface.MetadataName}";

            if (ifaceFullName != $"{RequestValidatorInterfaceName}`1")
            {
                continue;
            }

            var requestSymbol = iface.TypeArguments[0];
            var requestType = ToEmitName(requestSymbol);
            var (responseType, ambiguous) = GetRequestResponseType(requestSymbol);
            if (ambiguous)
            {
                // Request implements multiple IRequest<TResponse>; the response binding is ambiguous —
                // signal MDG011 (null detail + request name) rather than guessing a response type.
                // Use the plain display name for the human-readable diagnostic message, not the
                // global::-prefixed emit name.
                return new ValidatorScan(location, null, requestSymbol.ToDisplayString());
            }

            return new ValidatorScan(location,
                new ValidatorDetail(className, @namespace, fullyQualifiedName, requestType, responseType));
        }

        // No IRequestValidator<> implemented — signal MDG009.
        return new ValidatorScan(location, null);
    }

    /// <summary>
    ///     Returns the fully-qualified response type of a request that implements
    ///     <c>IRequest&lt;TResponse&gt;</c>, or null when the request only implements the no-response
    ///     <c>IRequest</c> marker. <c>Ambiguous</c> is true when the request implements more than one
    ///     <c>IRequest&lt;TResponse&gt;</c> with distinct response types, in which case the response cannot be
    ///     bound deterministically and the caller should report MDG011 instead of emitting a registration.
    /// </summary>
    private static (string? ResponseType, bool Ambiguous) GetRequestResponseType(ITypeSymbol requestSymbol)
    {
        string? found = null;
        var ambiguous = false;
        foreach (var iface in requestSymbol.AllInterfaces)
        {
            if (!iface.IsGenericType || iface.TypeArguments.Length != 1)
            {
                continue;
            }

            var ifaceNamespace = iface.ContainingNamespace?.ToDisplayString() ?? string.Empty;
            if ($"{ifaceNamespace}.{iface.MetadataName}" != $"{RequestInterfaceName}`1")
            {
                continue;
            }

            // Dedupe by emit name: the same response type seen twice (e.g. via interface inheritance)
            // is not ambiguous; only distinct response types are.
            var candidate = ToEmitName(iface.TypeArguments[0]);
            if (found is null)
            {
                found = candidate;
            }
            else if (found != candidate)
            {
                ambiguous = true;
            }
        }

        return (found, ambiguous);
    }

    /// <summary>
    ///     Maps each of the behavior class's type parameters (in declaration order) to the index of the
    ///     implemented interface's type argument that binds it: <c>0</c> for the request/event slot, <c>1</c>
    ///     for the response/item slot, or <c>-1</c> when no interface type argument references the parameter
    ///     (it cannot be inferred when the class is closed). This drives the arity and order of type arguments
    ///     emitted at close time, fixing classes whose own generic arity or parameter order differs from the
    ///     interface they implement. Returns an empty array for closed (non-generic) behaviors.
    /// </summary>
    private static EquatableArray<int> BuildClosingTypeArgumentMap(INamedTypeSymbol classSymbol,
        INamedTypeSymbol iface,
        bool isOpenGeneric)
    {
        if (!isOpenGeneric || classSymbol.TypeParameters.Length == 0)
        {
            return default;
        }

        var map = new int[classSymbol.TypeParameters.Length];
        for (var i = 0; i < map.Length; i++)
        {
            map[i] = -1;
        }

        for (var argIndex = 0; argIndex < iface.TypeArguments.Length; argIndex++)
        {
            if (iface.TypeArguments[argIndex] is ITypeParameterSymbol
                {
                    TypeParameterKind: TypeParameterKind.Type
                } typeParameter
                && SymbolEqualityComparer.Default.Equals(typeParameter.ContainingType, classSymbol)
                && typeParameter.Ordinal < map.Length)
            {
                map[typeParameter.Ordinal] = argIndex;
            }
        }

        return EquatableArray<int>.From(map);
    }

    /// <summary>
    ///     Returns the named-type constraints on an open-generic behavior's type parameter as fully-qualified
    ///     display strings. Closed type arguments (and parameters with no type constraint) yield an empty array.
    /// </summary>
    private static EquatableArray<string> GetConstraintNames(ITypeSymbol typeArgument)
    {
        if (typeArgument is not ITypeParameterSymbol { ConstraintTypes.Length: > 0 } typeParameter)
        {
            return default;
        }

        // Constraints that reference the behavior's own type parameters — such as
        // `where TRequest : ICommand<TResponse>` — cannot be compared against a handler's concrete interfaces
        // verbatim, so they are matched on their unbound generic definition (ICommand<TResponse>), which
        // GetSatisfyingTypeNames also records. This scopes a behavior by a marker interface while the
        // response-type agreement stays the compiler's job.
        // A constraint that is itself a type parameter can never be matched, so it is not recorded and
        // never filters.
        var names = typeParameter.ConstraintTypes
            .Where(c => c is not ITypeParameterSymbol)
            .Select(c => ContainsTypeParameter(c)
                ? c.OriginalDefinition.ToDisplayString()
                : c.ToDisplayString())
            .ToList();

        return names.Count > 0 ? EquatableArray<string>.From(names) : default;
    }

    /// <summary>
    ///     Returns the special (non-type) constraints on an open-generic behavior's type parameter —
    ///     <c>class</c>/<c>struct</c>/<c>unmanaged</c>/<c>notnull</c>/<c>new()</c>. These are flags on the
    ///     type-parameter symbol, not constraint <em>types</em>, so they are invisible to
    ///     <see cref="GetConstraintNames" /> and must be captured separately for the cross-product to honour
    ///     them. Returns <see cref="SpecialConstraints.None" /> for closed type arguments.
    /// </summary>
    private static SpecialConstraints GetSpecialConstraints(ITypeSymbol typeArgument)
    {
        if (typeArgument is not ITypeParameterSymbol typeParameter)
        {
            return SpecialConstraints.None;
        }

        var constraints = SpecialConstraints.None;
        if (typeParameter.HasReferenceTypeConstraint)
        {
            constraints |= SpecialConstraints.ReferenceType;
        }

        if (typeParameter.HasValueTypeConstraint)
        {
            constraints |= SpecialConstraints.ValueType;
        }

        if (typeParameter.HasUnmanagedTypeConstraint)
        {
            // `unmanaged` is a stricter `struct`; record both so a value-type check also passes.
            constraints |= SpecialConstraints.Unmanaged | SpecialConstraints.ValueType;
        }

        if (typeParameter.HasNotNullConstraint)
        {
            constraints |= SpecialConstraints.NotNull;
        }

        if (typeParameter.HasConstructorConstraint)
        {
            constraints |= SpecialConstraints.Constructor;
        }

        return constraints;
    }

    /// <summary>
    ///     Captures the equatable shape of a request/event/response type (reference vs value, unmanaged,
    ///     non-nullable, parameterless-ctor availability) used to evaluate a behavior's special constraints in
    ///     the symbol-free emit stage. Returns <c>default</c> (all false) for a null symbol.
    /// </summary>
    private static TypeShape GetTypeShape(ITypeSymbol? type)
    {
        if (type is null)
        {
            return default;
        }

        // `new()` is satisfied by a value type, or a non-abstract class exposing an accessible
        // parameterless constructor (a class with no declared instance constructors has the implicit one).
        var hasParameterlessCtor = type.IsValueType
                                   || (type is INamedTypeSymbol named
                                       && !named.IsAbstract
                                       && (named.InstanceConstructors.Length == 0
                                           || named.InstanceConstructors.Any(c =>
                                               c.Parameters.Length == 0
                                               && c.DeclaredAccessibility == Accessibility.Public)));

        // `notnull`: value types always satisfy; reference types only when not annotated nullable.
        var isNotNull = type.IsValueType || type.NullableAnnotation != NullableAnnotation.Annotated;

        return new TypeShape(
            type.IsReferenceType,
            type.IsValueType,
            type.IsUnmanagedType,
            isNotNull,
            hasParameterlessCtor);
    }

    private static bool ContainsTypeParameter(ITypeSymbol type)
    {
        switch (type)
        {
            case ITypeParameterSymbol:
                return true;
            case IArrayTypeSymbol array:
                return ContainsTypeParameter(array.ElementType);
            case INamedTypeSymbol named:
                foreach (var typeArgument in named.TypeArguments)
                {
                    if (ContainsTypeParameter(typeArgument))
                    {
                        return true;
                    }
                }

                // A type nested in a generic one carries its outer type parameters in its emitted name even
                // when it declares none of its own: `Outer<T>.Inner` puts `T` at the registration site, where
                // it is not in scope (see known issue 034).
                return named.ContainingType is not null && ContainsTypeParameter(named.ContainingType);
            default:
                return false;
        }
    }

    private static (string RequestType, string? ResponseType, EquatableArray<string> RequestSatisfying,
        EquatableArray<string> ResponseSatisfying, TypeShape RequestShape, TypeShape ResponseShape)
        GetRequestInfo(AttributeData attribute)
    {
        // Get the attribute constructor's type arguments
        var typeArgs = attribute.AttributeClass?.TypeArguments;
        if (typeArgs is null ||
            typeArgs.Value.Length == 0)
        {
            return (string.Empty, null, default, default, default, default);
        }


        // Get the fully qualified name of the request type
        var requestSymbol = typeArgs.Value[0];
        var requestType = ToEmitName(requestSymbol);
        var requestSatisfying = GetSatisfyingTypeNames(requestSymbol);
        var requestShape = GetTypeShape(requestSymbol);

        // Check if there's a response type (generic attribute with 2 type parameters)
        string? responseType = null;
        var responseSatisfying = default(EquatableArray<string>);
        var responseShape = default(TypeShape);
        if (typeArgs.Value.Length > 1)
        {
            var responseSymbol = typeArgs.Value[1];
            responseType = ToEmitName(responseSymbol);
            responseSatisfying = GetSatisfyingTypeNames(responseSymbol);
            responseShape = GetTypeShape(responseSymbol);
        }

        return (requestType, responseType, requestSatisfying, responseSatisfying, requestShape, responseShape);
    }

    /// <summary>
    ///     Returns the type itself plus all of its base types and implemented interfaces as fully-qualified
    ///     display strings — the set a constraint type must be a member of for the type to satisfy it.
    /// </summary>
    private static EquatableArray<string> GetSatisfyingTypeNames(ITypeSymbol? type)
    {
        if (type is null)
        {
            return default;
        }

        var names = new List<string> { type.ToDisplayString() };
        if (type is INamedTypeSymbol { IsGenericType: true } namedSelf)
        {
            names.Add(namedSelf.OriginalDefinition.ToDisplayString());
        }

        foreach (var iface in type.AllInterfaces)
        {
            names.Add(iface.ToDisplayString());
            if (iface.IsGenericType)
            {
                names.Add(iface.OriginalDefinition.ToDisplayString());
            }
        }

        for (var baseType = type.BaseType; baseType is not null; baseType = baseType.BaseType)
        {
            names.Add(baseType.ToDisplayString());
            if (baseType.IsGenericType)
            {
                names.Add(baseType.OriginalDefinition.ToDisplayString());
            }
        }

        return EquatableArray<string>.From(names);
    }

    /// <summary>
    ///     Extracts all types that implement IEvent and IEventHandler from the compilation.
    ///     This is used to generate dispatcher registrations for NativeAOT compatibility.
    /// </summary>
    private static EventInfo ExtractEventInfo(Compilation compilation)
    {
        var eventTypes = new HashSet<string>();
        var handlerTypes = new HashSet<string>();

        var iEventSymbol = compilation.GetTypeByMetadataName($"{AbstractionsNamespace}.IEvent");
        var iEventHandlerSymbol = compilation.GetTypeByMetadataName($"{AbstractionsNamespace}.IEventHandler`1");

        if (iEventSymbol == null)
        {
            return new EventInfo(ImmutableArray<string>.Empty, ImmutableArray<string>.Empty,
                ImmutableArray<EventNameDetail>.Empty);
        }

        // Iterate through all named types in the compilation
        var visitor = new EventInfoSymbolVisitor(compilation, iEventSymbol, iEventHandlerSymbol, eventTypes, handlerTypes);
        visitor.Visit(compilation.GlobalNamespace);

        return new EventInfo(eventTypes.ToImmutableArray(), handlerTypes.ToImmutableArray(),
            visitor.Names.ToImmutable());
    }

    /// <summary>
    ///     Collects every request/event/stream handler target reachable in the compilation — own assembly and
    ///     referenced assemblies alike — as <see cref="HandlerDetail" />s for open-generic behavior cross-product.
    ///     Only the request/response types and their satisfying-type sets are populated; the handler class name
    ///     and location are irrelevant here (the handler itself is registered by its own assembly's RegisterGroup).
    ///     Results are deduplicated by (kind, request type, response type).
    /// </summary>
    private static ImmutableArray<HandlerDetail> ExtractAllBehaviorTargets(Compilation compilation)
    {
        var requestHandler1 = compilation.GetTypeByMetadataName($"{AbstractionsNamespace}.IRequestHandler`1");
        var requestHandler2 = compilation.GetTypeByMetadataName($"{AbstractionsNamespace}.IRequestHandler`2");
        var eventHandler1 = compilation.GetTypeByMetadataName($"{AbstractionsNamespace}.IEventHandler`1");
        var streamHandler2 = compilation.GetTypeByMetadataName($"{AbstractionsNamespace}.IStreamRequestHandler`2");

        if (requestHandler1 is null && requestHandler2 is null && eventHandler1 is null && streamHandler2 is null)
        {
            return ImmutableArray<HandlerDetail>.Empty;
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var targets = ImmutableArray.CreateBuilder<HandlerDetail>();
        var visitor = new BehaviorTargetSymbolVisitor(requestHandler1, requestHandler2, eventHandler1,
            streamHandler2, seen, targets);
        visitor.Visit(compilation.GlobalNamespace);

        return targets.ToImmutable();
    }

    /// <summary>
    ///     Collects the behaviors requested globally via <c>[assembly: SynapseGlobalBehavior(typeof(...))]</c> —
    ///     funnelled through the same open-generic cross-product as <c>[PipelineBehavior]</c> classes, yielding
    ///     closed, AOT-safe registrations. Entries that cannot be used (not a type, no pipeline interface, or not
    ///     public) are recorded as diagnostics rather than silently dropped. Rides on the compilation, so it
    ///     re-runs on every edit — matching the existing event-dispatcher / behavior-target tradeoff.
    /// </summary>
    private static GlobalBehaviorInfo ExtractGlobalBehaviors(Compilation compilation)
    {
        var behaviors = new List<BehaviorDetail>();
        var diagnostics = new List<GlobalBehaviorDiagnostic>();
        var orderings = new List<BehaviorOrderingDetail>();

        foreach (var attr in compilation.Assembly.GetAttributes())
        {
            if (attr.AttributeClass?.Name != GlobalBehaviorAttributeName &&
                attr.AttributeClass?.ToDisplayString() != FullGlobalBehaviorAttributeName)
            {
                continue;
            }

            if (attr.ConstructorArguments.Length == 0 ||
                attr.ConstructorArguments[0].Value is not INamedTypeSymbol typeSymbol)
            {
                diagnostics.Add(new GlobalBehaviorDiagnostic("<unknown>", GlobalBehaviorProblem.NotAType));
                continue;
            }

            // typeof(Foo<>) yields the unbound definition; typeof(Foo<int>) a constructed type. Normalize to
            // the definition so the cross-product closes it over each matching handler.
            var definition = typeSymbol.OriginalDefinition;

            if (definition.DeclaredAccessibility != Accessibility.Public)
            {
                diagnostics.Add(new GlobalBehaviorDiagnostic(definition.ToDisplayString(),
                    GlobalBehaviorProblem.Inaccessible));
                continue;
            }

            var analyzed = AnalyzeBehaviorSymbol(definition);
            if (analyzed.Count == 0)
            {
                diagnostics.Add(new GlobalBehaviorDiagnostic(definition.ToDisplayString(),
                    GlobalBehaviorProblem.NoPipelineInterface));
                continue;
            }

            behaviors.AddRange(analyzed);

            // A packaged behavior can declare its stage on its own [PipelineBehavior]; read it from metadata so the
            // composition root registers that ordering too.
            var behaviorAttribute = definition.GetAttributes().FirstOrDefault(candidate =>
                candidate.AttributeClass?.ToDisplayString() == FullPipelineBehaviorAttributeName);
            if (behaviorAttribute is not null &&
                BehaviorOrderingDetail.From(behaviorAttribute, definition, compilation,
                    LocationInfo.CreateFrom(GetSourceLocation(definition))) is { } ordering)
            {
                orderings.Add(ordering);
            }
        }

        return new GlobalBehaviorInfo(EquatableArray<BehaviorDetail>.From(behaviors),
            EquatableArray<GlobalBehaviorDiagnostic>.From(diagnostics),
            EquatableArray<BehaviorOrderingDetail>.From(orderings));
    }

    private static Location? GetSourceLocation(ISymbol symbol)
    {
        return symbol.Locations.FirstOrDefault(location => location.IsInSource);
    }

    /// <summary>
    ///     Symbol visitor that finds all concrete types implementing a Synapse handler interface and records
    ///     the corresponding behavior target (request/event/stream type + response/item type).
    /// </summary>
    private class BehaviorTargetSymbolVisitor : SymbolVisitor
    {
        private readonly INamedTypeSymbol? _eventHandler1;
        private readonly INamedTypeSymbol? _requestHandler1;
        private readonly INamedTypeSymbol? _requestHandler2;
        private readonly HashSet<string> _seen;
        private readonly INamedTypeSymbol? _streamHandler2;
        private readonly ImmutableArray<HandlerDetail>.Builder _targets;

        public BehaviorTargetSymbolVisitor(
            INamedTypeSymbol? requestHandler1,
            INamedTypeSymbol? requestHandler2,
            INamedTypeSymbol? eventHandler1,
            INamedTypeSymbol? streamHandler2,
            HashSet<string> seen,
            ImmutableArray<HandlerDetail>.Builder targets)
        {
            _requestHandler1 = requestHandler1;
            _requestHandler2 = requestHandler2;
            _eventHandler1 = eventHandler1;
            _streamHandler2 = streamHandler2;
            _seen = seen;
            _targets = targets;
        }

        public override void VisitNamespace(INamespaceSymbol symbol)
        {
            foreach (var member in symbol.GetMembers())
            {
                member.Accept(this);
            }
        }

        public override void VisitNamedType(INamedTypeSymbol symbol)
        {
            if (!symbol.IsAbstract && symbol.TypeKind != TypeKind.Interface)
            {
                foreach (var iface in symbol.AllInterfaces)
                {
                    if (!iface.IsGenericType)
                    {
                        continue;
                    }

                    var definition = iface.ConstructedFrom;
                    if (Matches(definition, _requestHandler2) && iface.TypeArguments.Length == 2)
                    {
                        Add(HandlerType.RequestHandler, iface.TypeArguments[0], iface.TypeArguments[1]);
                    }
                    else if (Matches(definition, _requestHandler1) && iface.TypeArguments.Length == 1)
                    {
                        Add(HandlerType.RequestHandler, iface.TypeArguments[0], null);
                    }
                    else if (Matches(definition, _eventHandler1) && iface.TypeArguments.Length == 1)
                    {
                        Add(HandlerType.EventHandler, iface.TypeArguments[0], null);
                    }
                    else if (Matches(definition, _streamHandler2) && iface.TypeArguments.Length == 2)
                    {
                        Add(HandlerType.StreamRequestHandler, iface.TypeArguments[0], iface.TypeArguments[1]);
                    }
                }
            }

            foreach (var nestedType in symbol.GetTypeMembers())
            {
                nestedType.Accept(this);
            }
        }

        private static bool Matches(INamedTypeSymbol definition, INamedTypeSymbol? target)
        {
            return target is not null && SymbolEqualityComparer.Default.Equals(definition, target);
        }

        private void Add(HandlerType handlerType, ITypeSymbol target, ITypeSymbol? response)
        {
            // Skip open-generic handler definitions (e.g. an adapter implementing
            // IRequestHandler<TRequest, TResponse>): their type arguments are unbound type parameters,
            // not concrete request types, and cannot be closed over.
            if (ContainsTypeParameter(target) || (response is not null && ContainsTypeParameter(response)))
            {
                return;
            }

            var targetType = ToEmitName(target);
            var responseType = response is null ? null : ToEmitName(response);
            var key = $"{handlerType}|{targetType}|{responseType}";
            if (!_seen.Add(key))
            {
                return;
            }

            _targets.Add(new HandlerDetail(handlerType, string.Empty, string.Empty, string.Empty, targetType,
                responseType, null, GetSatisfyingTypeNames(target), GetSatisfyingTypeNames(response),
                GetTypeShape(target), GetTypeShape(response)));
        }
    }

    /// <summary>
    ///     Symbol visitor that finds all types implementing IEvent and IEventHandler.
    /// </summary>
    private class EventInfoSymbolVisitor : SymbolVisitor
    {
        private readonly Compilation _compilation;
        private readonly INamedTypeSymbol? _eventAliasSymbol;
        private readonly INamedTypeSymbol? _eventNameSymbol;
        private readonly HashSet<string> _eventTypes;
        private readonly HashSet<string> _handlerTypes;
        private readonly INamedTypeSymbol? _iEventHandlerSymbol;
        private readonly INamedTypeSymbol _iEventSymbol;

        public EventInfoSymbolVisitor(
            Compilation compilation,
            INamedTypeSymbol iEventSymbol,
            INamedTypeSymbol? iEventHandlerSymbol,
            HashSet<string> eventTypes,
            HashSet<string> handlerTypes)
        {
            _compilation = compilation;
            _iEventSymbol = iEventSymbol;
            _iEventHandlerSymbol = iEventHandlerSymbol;
            _eventTypes = eventTypes;
            _handlerTypes = handlerTypes;
            _eventNameSymbol = compilation.GetTypeByMetadataName($"{AbstractionsNamespace}.EventNameAttribute");
            _eventAliasSymbol = compilation.GetTypeByMetadataName($"{AbstractionsNamespace}.EventAliasAttribute");
        }

        public ImmutableArray<EventNameDetail>.Builder Names { get; } =
            ImmutableArray.CreateBuilder<EventNameDetail>();

        public override void VisitNamespace(INamespaceSymbol symbol)
        {
            foreach (var member in symbol.GetMembers())
            {
                member.Accept(this);
            }
        }

        public override void VisitNamedType(INamedTypeSymbol symbol)
        {
            // A type whose emitted name carries a type parameter has no closed runtime type to dispatch on, and
            // the parameter is not in scope where the registration is emitted, so collecting it produced
            // uncompilable `typeof(Event<T>)` (see known issues 030 and 034). The parameter can come from the
            // type's own arity or from a generic enclosing type, so the whole containing chain is inspected. Closed
            // constructions never reach this visitor — it walks declarations — so such events fall back to
            // runtime dispatch.
            var canEmit = !ContainsTypeParameter(symbol);

            // The walk covers referenced assemblies, whose internal types the generated code cannot name (CS0122).
            // That assembly's own RegisterGroup registers and preserves them.
            // Check if this type implements IEvent
            if (canEmit && ImplementsIEvent(symbol) && IsAccessible(symbol))
            {
                var eventType = ToEmitName(symbol);
                _eventTypes.Add(eventType);
                CollectNames(symbol, eventType);
            }

            // Check if this type implements IEventHandler<T>
            if (canEmit && _iEventHandlerSymbol != null && ImplementsIEventHandler(symbol) && IsAccessible(symbol))
            {
                _handlerTypes.Add(ToEmitName(symbol));
            }

            // Visit nested types
            foreach (var nestedType in symbol.GetTypeMembers())
            {
                nestedType.Accept(this);
            }
        }

        private void CollectNames(INamedTypeSymbol symbol, string eventType)
        {
            foreach (var attribute in symbol.GetAttributes())
            {
                if ((SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, _eventNameSymbol) ||
                     SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, _eventAliasSymbol)) &&
                    attribute.ConstructorArguments.Length == 1 && attribute.ConstructorArguments[0].Value is string name)
                {
                    var syntax = attribute.ApplicationSyntaxReference;
                    Names.Add(new EventNameDetail(name, eventType, syntax is null
                        ? null
                        : LocationInfo.CreateFrom(Location.Create(syntax.SyntaxTree, syntax.Span))));
                }
            }
        }

        private bool IsAccessible(INamedTypeSymbol symbol)
        {
            return _compilation.IsSymbolAccessibleWithin(symbol, _compilation.Assembly);
        }

        private bool ImplementsIEvent(INamedTypeSymbol typeSymbol)
        {
            // Skip abstract types and interfaces
            if (typeSymbol.IsAbstract || typeSymbol.TypeKind == TypeKind.Interface)
            {
                return false;
            }

            // Check all interfaces
            foreach (var @interface in typeSymbol.AllInterfaces)
            {
                if (SymbolEqualityComparer.Default.Equals(@interface, _iEventSymbol))
                {
                    return true;
                }
            }

            return false;
        }

        private bool ImplementsIEventHandler(INamedTypeSymbol typeSymbol)
        {
            // Skip abstract types and interfaces
            if (typeSymbol.IsAbstract || typeSymbol.TypeKind == TypeKind.Interface)
            {
                return false;
            }

            // Check all interfaces
            foreach (var @interface in typeSymbol.AllInterfaces)
            {
                if (@interface.IsGenericType &&
                    SymbolEqualityComparer.Default.Equals(@interface.ConstructedFrom, _iEventHandlerSymbol))
                {
                    return true;
                }
            }

            return false;
        }
    }
}

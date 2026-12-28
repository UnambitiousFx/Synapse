using Microsoft.Extensions.DependencyInjection;
using UnambitiousFx.Functional;
using UnambitiousFx.Synapse.Abstractions;

namespace UnambitiousFx.Synapse.Tests.DependencyInjection;

public sealed class RequestRegistrationVisitorTests
{
    private static readonly (string Kind, Type Request, Type? Response)[] Expected =
    [
        ("void", typeof(VoidRequest), null),
        ("typed", typeof(TypedRequest), typeof(string)),
        ("stream", typeof(StreamRequest), typeof(int))
    ];

    [Fact]
    public void AddRequestRegistrationVisitor_AfterAddSynapse_VisitsEachRegisteredRequest()
    {
        // Arrange (Given)
        var visitor = new RecordingVisitor();
        var services = new ServiceCollection().AddSynapse(RegisterAll);

        // Act (When)
        services.AddRequestRegistrationVisitor(visitor);

        // Assert (Then)
        Assert.Equal(Expected.OrderBy(v => v.Kind), visitor.Visits.OrderBy(v => v.Kind));
    }

    [Fact]
    public void AddRequestRegistrationVisitor_BeforeAddSynapse_VisitsEachRegisteredRequest()
    {
        // Arrange (Given)
        var visitor = new RecordingVisitor();
        var services = new ServiceCollection().AddRequestRegistrationVisitor(visitor);

        // Act (When)
        services.AddSynapse(RegisterAll);

        // Assert (Then)
        Assert.Equal(Expected.OrderBy(v => v.Kind), visitor.Visits.OrderBy(v => v.Kind));
    }

    [Fact]
    public void AddSynapse_SameRequestInTwoCalls_VisitsItOnce()
    {
        // Arrange (Given)
        var visitor = new RecordingVisitor();
        var services = new ServiceCollection().AddRequestRegistrationVisitor(visitor);

        // Act (When)
        services.AddSynapse(cfg => cfg.RegisterRequestHandler<VoidHandler, VoidRequest>());
        services.AddSynapse(cfg => cfg.RegisterRequestHandler<VoidHandler, VoidRequest>());

        // Assert (Then)
        Assert.Single(visitor.Visits);
    }

    [Fact]
    public void AddSynapse_RequestWithTwoHandlerShapes_VisitsEachShape()
    {
        // Arrange (Given)
        var visitor = new RecordingVisitor();
        var services = new ServiceCollection().AddRequestRegistrationVisitor(visitor);

        // Act (When)
        services.AddSynapse(cfg =>
        {
            cfg.RegisterRequestHandler<DualTypedHandler, DualRequest, string>();
            cfg.RegisterStreamRequestHandler<DualStreamHandler, DualRequest, int>();
        });

        // Assert (Then)
        Assert.Equal(
            [("stream", typeof(DualRequest), (Type?)typeof(int)), ("typed", typeof(DualRequest), typeof(string))],
            visitor.Visits.OrderBy(v => v.Kind));
    }

    [Fact]
    public void AddRegisterGroup_RequestRegisteredThroughBuilder_IsVisited()
    {
        // Arrange (Given)
        var visitor = new RecordingVisitor();
        var services = new ServiceCollection().AddRequestRegistrationVisitor(visitor);

        // Act (When)
        services.AddSynapse(cfg => cfg.AddRegisterGroup(new Group()));

        // Assert (Then)
        Assert.Equal([("typed", typeof(TypedRequest), typeof(string))], visitor.Visits);
    }

    [Fact]
    public void RegisterRequestHandlerWhen_FalseCondition_DoesNotVisit()
    {
        // Arrange (Given)
        var visitor = new RecordingVisitor();
        var services = new ServiceCollection().AddRequestRegistrationVisitor(visitor);

        // Act (When)
        services.AddSynapse(cfg => cfg.RegisterRequestHandlerWhen<VoidHandler, VoidRequest>(() => false));

        // Assert (Then)
        Assert.Empty(visitor.Visits);
    }

    [Fact]
    public void RegisterRequestHandlerWhen_BuilderFalseCondition_DoesNotVisit()
    {
        // Arrange (Given)
        var visitor = new RecordingVisitor();
        var services = new ServiceCollection().AddRequestRegistrationVisitor(visitor);

        // Act (When)
        services.AddSynapse(cfg => cfg.AddRegisterGroup(new WhenGroup(false)));

        // Assert (Then)
        Assert.Empty(visitor.Visits);
    }

    [Fact]
    public void RegisterRequestHandlerWhen_TrueCondition_Visits()
    {
        // Arrange (Given)
        var visitor = new RecordingVisitor();
        var services = new ServiceCollection().AddRequestRegistrationVisitor(visitor);

        // Act (When)
        services.AddSynapse(cfg => cfg.RegisterRequestHandlerWhen<VoidHandler, VoidRequest>(() => true));

        // Assert (Then)
        Assert.Equal([("void", typeof(VoidRequest), (Type?)null)], visitor.Visits);
    }

    [Fact]
    public void RegisterRequestHandlerWhen_WithResponseAndTrueCondition_Visits()
    {
        // Arrange (Given)
        var visitor = new RecordingVisitor();
        var services = new ServiceCollection().AddRequestRegistrationVisitor(visitor);

        // Act (When)
        services.AddSynapse(cfg => cfg.RegisterRequestHandlerWhen<TypedHandler, TypedRequest, string>(() => true));

        // Assert (Then)
        Assert.Equal([("typed", typeof(TypedRequest), typeof(string))], visitor.Visits);
    }

    [Fact]
    public void RegisterHandlersWhen_BuilderTrueCondition_VisitsEveryShape()
    {
        // Arrange (Given)
        var visitor = new RecordingVisitor();
        var services = new ServiceCollection().AddRequestRegistrationVisitor(visitor);

        // Act (When)
        services.AddSynapse(cfg => cfg.AddRegisterGroup(new WhenGroup(true)));

        // Assert (Then)
        Assert.Equivalent(new[]
        {
            ("void", typeof(VoidRequest), null),
            ("typed", typeof(TypedRequest), typeof(string)),
            ("stream", typeof(StreamRequest), (Type?)typeof(int))
        }, visitor.Visits, true);
    }

    [Fact]
    public void RegisterStreamRequestHandler_FromAGroup_Visits()
    {
        // Arrange (Given)
        var visitor = new RecordingVisitor();
        var services = new ServiceCollection().AddRequestRegistrationVisitor(visitor);

        // Act (When)
        services.AddSynapse(cfg => cfg.AddRegisterGroup(new StreamGroup()));

        // Assert (Then)
        Assert.Equal([("stream", typeof(StreamRequest), (Type?)typeof(int))], visitor.Visits);
    }

    [Fact]
    public void RegisterEventHandler_IsNotVisited()
    {
        // Arrange (Given)
        var visitor = new RecordingVisitor();
        var services = new ServiceCollection().AddRequestRegistrationVisitor(visitor);

        // Act (When)
        services.AddSynapse(cfg => cfg.RegisterEventHandler<EventHandler, TestEvent>());

        // Assert (Then)
        Assert.Empty(visitor.Visits);
    }

    private static void RegisterAll(ISynapseConfig cfg)
    {
        cfg.RegisterRequestHandler<VoidHandler, VoidRequest>();
        cfg.RegisterRequestHandler<TypedHandler, TypedRequest, string>();
        cfg.RegisterStreamRequestHandler<StreamHandler, StreamRequest, int>();
    }

    private sealed class RecordingVisitor : IRequestRegistrationVisitor
    {
        public List<(string Kind, Type Request, Type? Response)> Visits { get; } = [];

        public void VisitRequest<TRequest>() where TRequest : IRequest
        {
            Visits.Add(("void", typeof(TRequest), null));
        }

        public void VisitRequest<TRequest, TResponse>() where TRequest : IRequest<TResponse> where TResponse : notnull
        {
            Visits.Add(("typed", typeof(TRequest), typeof(TResponse)));
        }

        public void VisitStreamRequest<TRequest, TItem>() where TRequest : IStreamRequest<TItem> where TItem : notnull
        {
            Visits.Add(("stream", typeof(TRequest), typeof(TItem)));
        }
    }

    private sealed class Group : IRegisterGroup
    {
        public void Register(IDependencyInjectionBuilder builder)
        {
            builder.RegisterRequestHandler<TypedHandler, TypedRequest, string>();
        }
    }

    private sealed class WhenGroup(bool condition) : IRegisterGroup
    {
        public void Register(IDependencyInjectionBuilder builder)
        {
            builder.RegisterRequestHandlerWhen<VoidHandler, VoidRequest>(() => condition);
            builder.RegisterRequestHandlerWhen<TypedHandler, TypedRequest, string>(() => condition);
            builder.RegisterStreamRequestHandlerWhen<StreamHandler, StreamRequest, int>(() => condition);
        }
    }

    private sealed class StreamGroup : IRegisterGroup
    {
        public void Register(IDependencyInjectionBuilder builder)
        {
            builder.RegisterStreamRequestHandler<StreamHandler, StreamRequest, int>();
        }
    }

    private sealed record VoidRequest : IRequest;

    private sealed record TypedRequest : IRequest<string>;

    private sealed record StreamRequest : IStreamRequest<int>;

    private sealed record DualRequest : IRequest<string>, IStreamRequest<int>;

    private sealed class DualTypedHandler : IRequestHandler<DualRequest, string>
    {
        public ValueTask<Result<string>> HandleAsync(DualRequest request, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(Result.Success("x"));
        }
    }

    private sealed class DualStreamHandler : IStreamRequestHandler<DualRequest, int>
    {
        public async IAsyncEnumerable<Result<int>> HandleAsync(DualRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield return Result.Success(1);
        }
    }

    private sealed record TestEvent : IEvent;

    private sealed class VoidHandler : IRequestHandler<VoidRequest>
    {
        public ValueTask<Result> HandleAsync(VoidRequest request, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(Result.Success());
        }
    }

    private sealed class TypedHandler : IRequestHandler<TypedRequest, string>
    {
        public ValueTask<Result<string>> HandleAsync(TypedRequest request, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(Result.Success("x"));
        }
    }

    private sealed class StreamHandler : IStreamRequestHandler<StreamRequest, int>
    {
        public async IAsyncEnumerable<Result<int>> HandleAsync(StreamRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield return Result.Success(1);
        }
    }

    private sealed class EventHandler : IEventHandler<TestEvent>
    {
        public ValueTask<Result> HandleAsync(TestEvent @event, CancellationToken cancellationToken = default)
        {
            return ValueTask.FromResult(Result.Success());
        }
    }
}

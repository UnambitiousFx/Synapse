using JetBrains.Annotations;
using Microsoft.Extensions.DependencyInjection;
using UnambitiousFx.Functional;
using UnambitiousFx.Synapse.Abstractions;
using UnambitiousFx.Synapse.Abstractions.Exceptions;
using UnambitiousFx.Synapse.Pipelines;

namespace UnambitiousFx.Synapse.Tests.Pipelines;

/// <summary>
///     Where the built-in validation runs in a composed pipeline (#257): before the transaction by default, inside
///     it when the application asks for the <see cref="PipelineStage.Handler" /> stage.
/// </summary>
[TestSubject(typeof(RequestValidationBehavior<,>))]
public sealed class RequestValidationPositionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvokeAsync_WithAnInvalidTransactionalCommand_OpensNoTransaction(bool withResponse)
    {
        // Arrange (Given)
        var log = new Log();
        await using var provider = Build(log);

        // Act (When)
        var succeeded = await InvokeAsync(provider, withResponse, valid: false);

        // Assert (Then)
        Assert.False(succeeded);
        Assert.Equal(["validate"], log.Steps);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvokeAsync_WithAValidTransactionalCommand_ValidatesThenRunsTheHandlerInTheTransaction(
        bool withResponse)
    {
        // Arrange (Given)
        var log = new Log();
        await using var provider = Build(log);

        // Act (When)
        var succeeded = await InvokeAsync(provider, withResponse, valid: true);

        // Assert (Then)
        Assert.True(succeeded);
        Assert.Equal(["validate", "begin", "handle", "commit", "end"], log.Steps);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvokeAsync_WithValidationMovedToTheHandlerStage_ValidatesInsideTheTransaction(bool withResponse)
    {
        // Arrange (Given)
        var log = new Log();
        await using var provider = Build(log, RunValidationInTheHandlerStage);

        // Act (When)
        var succeeded = await InvokeAsync(provider, withResponse, valid: false);

        // Assert (Then) — no commit: the scope rolls back
        Assert.False(succeeded);
        Assert.Equal(["begin", "validate", "end"], log.Steps);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvokeAsync_WithBehaviorsAroundTheValidationStage_ValidatesBetweenThem(bool withResponse)
    {
        // Arrange (Given) — the last Order before the stage, one inside it, and a behavior that declares none
        var log = new Log();
        await using var provider = Build(log, cfg =>
        {
            cfg.AddOpenGenericResultPipelineBehavior(typeof(UnorderedBehavior<,>));
            cfg.AddOpenGenericResultPipelineBehavior(typeof(MiddleBehavior<,>));
            cfg.AddOpenGenericResultPipelineBehavior(typeof(EndOfAuthorizationBehavior<,>));
        });

        // Act (When)
        await InvokeAsync(provider, withResponse, valid: true);

        // Assert (Then)
        Assert.Equal(["end-of-authorization", "validate", "middle", "begin", "unordered", "handle", "commit", "end"],
            log.Steps);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvokeAsync_WithValidationInTheHandlerStageAfterAnUnorderedBehavior_ValidatesClosestToTheHandler(
        bool withResponse)
    {
        // Arrange (Given) — the stage alone puts validation at its start, so the exact old position needs After
        var log = new Log();
        await using var provider = Build(log, cfg =>
        {
            cfg.AddOpenGenericResultPipelineBehavior(typeof(UnorderedBehavior<,>));
            cfg.ConfigureBehaviorOrdering(typeof(RequestValidationBehavior<>), PipelineStage.Handler,
                after: typeof(UnorderedBehavior<,>));
            cfg.ConfigureBehaviorOrdering(typeof(RequestValidationBehavior<,>), PipelineStage.Handler,
                after: typeof(UnorderedBehavior<,>));
        });

        // Act (When)
        await InvokeAsync(provider, withResponse, valid: true);

        // Assert (Then)
        Assert.Equal(["begin", "unordered", "validate", "handle", "commit", "end"], log.Steps);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvokeAsync_WithAnUnorderedBehaviorMovedToAnEarlierStage_RunsItBeforeValidation(
        bool withResponse)
    {
        // Arrange (Given)
        var log = new Log();
        await using var provider = Build(log, cfg =>
        {
            cfg.AddOpenGenericResultPipelineBehavior(typeof(UnorderedBehavior<,>));
            cfg.ConfigureBehaviorOrdering(typeof(UnorderedBehavior<,>), PipelineStage.Authorization);
        });

        // Act (When)
        await InvokeAsync(provider, withResponse, valid: false);

        // Assert (Then)
        Assert.Equal(["unordered", "validate"], log.Steps);
    }

    [Fact]
    public async Task InvokeAsync_WithAnUnorderedBehaviorDeclaredBeforeValidation_ThrowsPipelineOrderingException()
    {
        // Arrange (Given) — the behavior belongs to the Handler stage, which now runs after validation
        await using var provider = Build(new Log(), cfg =>
        {
            cfg.AddOpenGenericResultPipelineBehavior(typeof(UnorderedBehavior<,>));
            cfg.ConfigureBehaviorOrdering(typeof(UnorderedBehavior<,>), before: typeof(RequestValidationBehavior<>));
        });

        // Act (When)
        var exception = await Record.ExceptionAsync(() => InvokeAsync(provider, withResponse: false, valid: true));

        // Assert (Then)
        Assert.IsType<PipelineOrderingException>(exception);
    }

    // ── Fixtures ─────────────────────────────────────────────────────────────

    private static void RunValidationInTheHandlerStage(ISynapseConfig cfg)
    {
        cfg.ConfigureBehaviorOrdering(typeof(RequestValidationBehavior<>), PipelineStage.Handler);
        cfg.ConfigureBehaviorOrdering(typeof(RequestValidationBehavior<,>), PipelineStage.Handler);
    }

    private static ServiceProvider Build(Log log, Action<ISynapseConfig>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(log);
        services.AddSynapse(cfg =>
        {
            cfg.RegisterRequestHandler<VoidHandler, VoidCommand>();
            cfg.RegisterRequestHandler<ResponseHandler, ResponseCommand, int>();
            cfg.AddValidator<VoidValidator, VoidCommand>();
            cfg.AddValidator<ResponseValidator, ResponseCommand, int>();
            cfg.AddTransactions<LoggingTransactionManager>();
            configure?.Invoke(cfg);
        });
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static async Task<bool> InvokeAsync(ServiceProvider provider, bool withResponse, bool valid)
    {
        await using var scope = provider.CreateAsyncScope();
        var invoker = scope.ServiceProvider.GetRequiredService<IInvoker>();
        return withResponse
            ? (await invoker.InvokeAsync(new ResponseCommand(valid), TestContext.Current.CancellationToken)).IsSuccess
            : (await invoker.InvokeAsync(new VoidCommand(valid), TestContext.Current.CancellationToken)).IsSuccess;
    }

    private sealed class Log
    {
        public List<string> Steps { get; } = [];
    }

    private sealed record VoidCommand(bool Valid) : ICommand, ITransactional;

    private sealed record ResponseCommand(bool Valid) : ICommand<int>, ITransactional;

    private sealed class VoidValidator(Log log) : IRequestValidator<VoidCommand>
    {
        public ValueTask<Result> ValidateAsync(VoidCommand request, CancellationToken cancellationToken = default)
        {
            log.Steps.Add("validate");
            return new ValueTask<Result>(request.Valid ? Result.Success() : Result.Failure("invalid"));
        }
    }

    private sealed class ResponseValidator(Log log) : IRequestValidator<ResponseCommand>
    {
        public ValueTask<Result> ValidateAsync(ResponseCommand request, CancellationToken cancellationToken = default)
        {
            log.Steps.Add("validate");
            return new ValueTask<Result>(request.Valid ? Result.Success() : Result.Failure("invalid"));
        }
    }

    private sealed class VoidHandler(Log log) : IRequestHandler<VoidCommand>
    {
        public ValueTask<Result> HandleAsync(VoidCommand request, CancellationToken cancellationToken = default)
        {
            log.Steps.Add("handle");
            return new ValueTask<Result>(Result.Success());
        }
    }

    private sealed class ResponseHandler(Log log) : IRequestHandler<ResponseCommand, int>
    {
        public ValueTask<Result<int>> HandleAsync(ResponseCommand request,
            CancellationToken cancellationToken = default)
        {
            log.Steps.Add("handle");
            return new ValueTask<Result<int>>(Result.Success(1));
        }
    }

    private sealed class LoggingTransactionManager(Log log) : ITransactionManager
    {
        public ValueTask<ITransactionScope> BeginAsync(CancellationToken cancellationToken = default)
        {
            log.Steps.Add("begin");
            return new ValueTask<ITransactionScope>(new LoggingTransactionScope(log));
        }
    }

    private sealed class LoggingTransactionScope(Log log) : ITransactionScope
    {
        public ValueTask CommitAsync(CancellationToken cancellationToken = default)
        {
            log.Steps.Add("commit");
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            log.Steps.Add("end");
            return ValueTask.CompletedTask;
        }
    }

    private abstract class LoggingBehavior<TRequest, TResult>(Log log, string step)
        : IResultPipelineBehavior<TRequest, TResult>
        where TResult : IResult
    {
        public ValueTask<TResult> HandleAsync(TRequest request,
            RequestNext<TRequest, TResult> next,
            CancellationToken cancellationToken = default)
        {
            log.Steps.Add(step);
            return next.InvokeAsync(request, cancellationToken);
        }
    }

    private sealed class UnorderedBehavior<TRequest, TResult>(Log log)
        : LoggingBehavior<TRequest, TResult>(log, "unordered")
        where TResult : IResult;

    private sealed class MiddleBehavior<TRequest, TResult>(Log log)
        : LoggingBehavior<TRequest, TResult>(log, "middle"), IOrderedPipelineBehavior
        where TResult : IResult
    {
        public uint Order => IOrderedPipelineBehavior.Middle;
    }

    private sealed class EndOfAuthorizationBehavior<TRequest, TResult>(Log log)
        : LoggingBehavior<TRequest, TResult>(log, "end-of-authorization"), IOrderedPipelineBehavior
        where TResult : IResult
    {
        public uint Order => PipelineStages.StartOf(PipelineStage.Validation) - 1;
    }
}

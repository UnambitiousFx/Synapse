using JetBrains.Annotations;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using UnambitiousFx.Functional;
using UnambitiousFx.Functional.Failures;
using UnambitiousFx.Synapse.Abstractions;
using UnambitiousFx.Synapse.Outbox.EntityFrameworkCore.Tests.Support;

namespace UnambitiousFx.Synapse.Outbox.EntityFrameworkCore.Tests;

/// <summary>
///     <see cref="IAfterCommit" /> end to end, through <c>AddTransactions&lt;EfCoreTransactionManager&gt;()</c>. Every
///     test records what ran, in order, in a log; the outbox flush adds "flush" to it.
/// </summary>
[TestSubject(typeof(EfCoreTransactionManager))]
public sealed class EfCoreAfterCommitTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Register_WhenTheTransactionCommits_RunsTheActionsInOrderAfterTheCommitAndBeforeTheFlush()
    {
        // Arrange (Given)
        await using var fixture = await Fixture.CreateAsync();
        List<string>? committedWhenRun = null;

        // Act (When)
        var result = await fixture.InvokeAsync(async (services, ct) =>
        {
            var afterCommit = services.GetRequiredService<IAfterCommit>();
            afterCommit.Register(async _ =>
            {
                committedWhenRun = await fixture.Database.CommittedRecordsAsync(Ct);
                fixture.Log.Add("first");
            });
            afterCommit.Register(fixture.Append("second"));
            await AddRecordAsync(services, "envelope", ct);
            fixture.Log.Add("handled");
            return Result.Success();
        });

        // Assert (Then)
        Assert.True(result.IsSuccess);
        Assert.Equal(["handled", "first", "second", "flush"], fixture.Log);
        Assert.Equal(["envelope"], committedWhenRun);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Register_WhenTheTransactionRollsBack_NeverRunsTheAction(bool throws)
    {
        // Arrange (Given)
        await using var fixture = await Fixture.CreateAsync();

        // Act (When) — a later command in the same scope commits
        var exception = await Record.ExceptionAsync(async () => await fixture.InvokeAsync((services, _) =>
        {
            services.GetRequiredService<IAfterCommit>().Register(fixture.Append("dropped"));
            return throws
                ? throw new TimeoutException()
                : ValueTask.FromResult(Result.Failure(new Failure("rejected")));
        }));
        await fixture.InvokeAsync((_, _) => ValueTask.FromResult(Result.Success()));

        // Assert (Then)
        Assert.Equal(throws, exception is TimeoutException);
        Assert.Equal(["flush"], fixture.Log);
    }

    [Fact]
    public async Task Register_WhenTheCommitThrows_NeverRunsTheAction()
    {
        // Arrange (Given)
        await using var fixture = await Fixture.CreateAsync();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        // Act (When) — the commit observes a token canceled at the end of the handler
        var exception = await Record.ExceptionAsync(async () => await fixture.InvokeAsync((services, _) =>
        {
            services.GetRequiredService<IAfterCommit>().Register(fixture.Append("dropped"));
            request.Cancel();
            return ValueTask.FromResult(Result.Success());
        }, request.Token));
        await fixture.InvokeAsync((_, _) => ValueTask.FromResult(Result.Success()));

        // Assert (Then)
        Assert.IsAssignableFrom<OperationCanceledException>(exception);
        Assert.Equal(["flush"], fixture.Log);
    }

    [Fact]
    public async Task Register_InANestedCommandThatCommits_RunsAfterTheOutermostCommitInRegistrationOrder()
    {
        // Arrange (Given)
        await using var fixture = await Fixture.CreateAsync();

        // Act (When)
        await fixture.InvokeAsync(async (services, ct) =>
        {
            var afterCommit = services.GetRequiredService<IAfterCommit>();
            afterCommit.Register(fixture.Append("outer-before"));
            await NestAsync(services, fixture.Append("inner"), ct);
            afterCommit.Register(fixture.Append("outer-after"));
            fixture.Log.Add("handled");
            return Result.Success();
        });

        // Assert (Then)
        Assert.Equal(["handled", "outer-before", "inner", "outer-after", "flush"], fixture.Log);
    }

    [Fact]
    public async Task Register_InANestedCommandThatRollsBack_DropsOnlyTheActionsOfThatCommand()
    {
        // Arrange (Given)
        await using var fixture = await Fixture.CreateAsync();

        // Act (When) — the failing command contains one that committed into it, which must be dropped too
        await fixture.InvokeAsync(async (services, ct) =>
        {
            var afterCommit = services.GetRequiredService<IAfterCommit>();
            afterCommit.Register(fixture.Append("outer-before"));
            await services.GetRequiredService<IInvoker>().InvokeAsync(new Run(async (inner, innerCt) =>
            {
                inner.GetRequiredService<IAfterCommit>().Register(fixture.Append("inner"));
                await NestAsync(inner, fixture.Append("innermost"), innerCt);
                return Result.Failure(new Failure("rejected"));
            }), ct);
            afterCommit.Register(fixture.Append("outer-after"));
            return Result.Success();
        });

        // Assert (Then)
        Assert.Equal(["outer-before", "outer-after", "flush"], fixture.Log);
    }

    [Fact]
    public async Task Register_InANestedCommandThatCommitsButTheOuterOneFails_NeverRunsTheAction()
    {
        // Arrange (Given)
        await using var fixture = await Fixture.CreateAsync();

        // Act (When)
        await fixture.InvokeAsync(async (services, ct) =>
        {
            await NestAsync(services, fixture.Append("inner"), ct);
            return Result.Failure(new Failure("rejected"));
        });

        // Assert (Then)
        Assert.Empty(fixture.Log);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Register_WhenAnActionFails_LogsItAndKeepsTheResultAndTheOtherActions(bool synchronously)
    {
        // Arrange (Given)
        await using var fixture = await Fixture.CreateAsync();
        var failure = new IOException("disk gone");

        // Act (When)
        var result = await fixture.InvokeAsync((services, _) =>
        {
            var afterCommit = services.GetRequiredService<IAfterCommit>();
            afterCommit.Register(_ => synchronously ? throw failure : ValueTask.FromException(failure));
            afterCommit.Register(fixture.Append("next"));
            return ValueTask.FromResult(Result.Success());
        });

        // Assert (Then)
        Assert.True(result.IsSuccess);
        Assert.Equal(["next", "flush"], fixture.Log);
        Assert.Same(failure, Assert.Single(fixture.LoggedErrors));
    }

    [Fact]
    public async Task Register_WhenTheRequestIsCanceledAfterTheCommit_StillRunsEveryActionWithALiveToken()
    {
        // Arrange (Given)
        await using var fixture = await Fixture.CreateAsync();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        CancellationToken? received = null;

        // Act (When)
        var result = await fixture.InvokeAsync((services, _) =>
        {
            var afterCommit = services.GetRequiredService<IAfterCommit>();
            afterCommit.Register(_ =>
            {
                request.Cancel();
                return ValueTask.CompletedTask;
            });
            afterCommit.Register(token =>
            {
                received = token;
                return ValueTask.CompletedTask;
            });
            return ValueTask.FromResult(Result.Success());
        }, request.Token);

        // Assert (Then)
        Assert.True(result.IsSuccess);
        Assert.Equal(CancellationToken.None, received);
    }

    [Fact]
    public async Task Register_WithoutATransaction_Throws()
    {
        // Arrange (Given)
        await using var fixture = await Fixture.CreateAsync();
        var afterCommit = fixture.Services.GetRequiredService<IAfterCommit>();

        // Act (When)
        var exception = Record.Exception(() => afterCommit.Register(fixture.Append("never")));

        // Assert (Then)
        Assert.Contains("ITransactional", Assert.IsType<InvalidOperationException>(exception).Message);
    }

    [Fact]
    public async Task Register_InATransactionTheApplicationOpened_ThrowsAndRollsBackToTheSavepoint()
    {
        // Arrange (Given)
        await using var fixture = await Fixture.CreateAsync();
        var business = fixture.Services.GetRequiredService<BusinessDbContext>();
        await using var applicationTransaction = await business.Database.BeginTransactionAsync(Ct);

        // Act (When)
        var exception = await Record.ExceptionAsync(async () => await fixture.InvokeAsync(async (services, ct) =>
        {
            await AddRecordAsync(services, "envelope", ct);
            services.GetRequiredService<IAfterCommit>().Register(fixture.Append("never"));
            return Result.Success();
        }));
        await applicationTransaction.CommitAsync(Ct);

        // Assert (Then)
        Assert.Contains("opened by the application", Assert.IsType<InvalidOperationException>(exception).Message);
        Assert.Empty(await fixture.Database.CommittedRecordsAsync(Ct));
        Assert.Empty(fixture.Log);
    }

    [Fact]
    public async Task Register_FromARunningAction_FailsThatActionOnly()
    {
        // Arrange (Given)
        await using var fixture = await Fixture.CreateAsync();

        // Act (When)
        var result = await fixture.InvokeAsync((services, _) =>
        {
            var afterCommit = services.GetRequiredService<IAfterCommit>();
            afterCommit.Register(_ =>
            {
                afterCommit.Register(fixture.Append("never"));
                return ValueTask.CompletedTask;
            });
            afterCommit.Register(fixture.Append("next"));
            return ValueTask.FromResult(Result.Success());
        });

        // Assert (Then)
        Assert.True(result.IsSuccess);
        Assert.Equal(["next", "flush"], fixture.Log);
        Assert.IsType<InvalidOperationException>(Assert.Single(fixture.LoggedErrors));
    }

    [Fact]
    public async Task Register_WhenAnActionInvokesATransactionalCommand_CommitsItAndFlushesForBothAfterEveryAction()
    {
        // Arrange (Given)
        await using var fixture = await Fixture.CreateAsync();

        // Act (When)
        await fixture.InvokeAsync((services, _) =>
        {
            var afterCommit = services.GetRequiredService<IAfterCommit>();
            afterCommit.Register(async token =>
            {
                await services.GetRequiredService<IInvoker>().InvokeAsync(new Run(async (inner, ct) =>
                {
                    await AddRecordAsync(inner, "follow-up", ct);
                    inner.GetRequiredService<IAfterCommit>().Register(fixture.Append("follow-up"));
                    return Result.Success();
                }), token);
            });
            afterCommit.Register(fixture.Append("next"));
            return ValueTask.FromResult(Result.Success());
        });

        // Assert (Then) — one flush per commit, because each flush is limited to one batch
        Assert.Equal(["follow-up", "next", "flush", "flush"], fixture.Log);
        Assert.Equal(["follow-up"], await fixture.Database.CommittedRecordsAsync(Ct));
        Assert.Empty(fixture.LoggedErrors);
    }

    private static async Task NestAsync(IServiceProvider services,
        Func<CancellationToken, ValueTask> action,
        CancellationToken ct)
    {
        await services.GetRequiredService<IInvoker>().InvokeAsync(new Run((inner, _) =>
        {
            inner.GetRequiredService<IAfterCommit>().Register(action);
            return ValueTask.FromResult(Result.Success());
        }), ct);
    }

    private static async Task AddRecordAsync(IServiceProvider services, string name, CancellationToken ct)
    {
        var context = services.GetRequiredService<BusinessDbContext>();
        context.Records.Add(new BusinessRecord { Id = Guid.NewGuid(), Name = name });
        await context.SaveChangesAsync(ct);
    }

    /// <summary>A transactional command whose handler is the delegate, given the handler's own scope.</summary>
    public sealed record Run(Func<IServiceProvider, CancellationToken, ValueTask<Result>> Body)
        : ICommand, ITransactional;

    private sealed class RunHandler(IServiceProvider services) : IRequestHandler<Run>
    {
        public ValueTask<Result> HandleAsync(Run request, CancellationToken cancellationToken = default)
        {
            return request.Body(services, cancellationToken);
        }
    }

    private sealed class LoggingOutboxCommit(List<string> log) : IOutboxCommit
    {
        public ValueTask<Result> CommitAsync(CancellationToken cancellationToken = default)
        {
            log.Add("flush");
            return ValueTask.FromResult(Result.Success());
        }
    }

    private sealed class ErrorCapture : ILoggerProvider, ILogger
    {
        public List<Exception?> Errors { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error;

        public void Log<TState>(LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                Errors.Add(exception);
            }
        }

        public void Dispose()
        {
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly ErrorCapture _errors = new();
        private readonly ServiceProvider _provider;
        private readonly AsyncServiceScope _scope;

        private Fixture(TransactionTestDatabase database)
        {
            Database = database;
            var services = new ServiceCollection();
            services.AddLogging(logging => logging.AddProvider(_errors));
            database.AddContexts(services);
            services.AddSynapse(cfg =>
            {
                cfg.AddTransactions<EfCoreTransactionManager>();
                cfg.RegisterRequestHandler<RunHandler, Run>();
            });
            services.Replace(ServiceDescriptor.Scoped<IOutboxCommit>(_ => new LoggingOutboxCommit(Log)));
            _provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
            _scope = _provider.CreateAsyncScope();
        }

        public TransactionTestDatabase Database { get; }

        public List<string> Log { get; } = [];

        public IReadOnlyList<Exception?> LoggedErrors => _errors.Errors;

        public IServiceProvider Services => _scope.ServiceProvider;

        public static async Task<Fixture> CreateAsync()
        {
            return new Fixture(await TransactionTestDatabase.CreateAsync(Ct));
        }

        public Func<CancellationToken, ValueTask> Append(string entry)
        {
            return _ =>
            {
                Log.Add(entry);
                return ValueTask.CompletedTask;
            };
        }

        public ValueTask<Result> InvokeAsync(Func<IServiceProvider, CancellationToken, ValueTask<Result>> body,
            CancellationToken? cancellationToken = null)
        {
            return Services.GetRequiredService<IInvoker>().InvokeAsync(new Run(body), cancellationToken ?? Ct);
        }

        public async ValueTask DisposeAsync()
        {
            await _scope.DisposeAsync();
            await _provider.DisposeAsync();
            await Database.DisposeAsync();
        }
    }
}

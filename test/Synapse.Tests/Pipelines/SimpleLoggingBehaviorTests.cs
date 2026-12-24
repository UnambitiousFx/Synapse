using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using UnambitiousFx.Functional;
using UnambitiousFx.Synapse.Abstractions;
using UnambitiousFx.Synapse.Pipelines;

namespace UnambitiousFx.Synapse.Tests.Pipelines;

public sealed class SimpleLoggingBehaviorTests
{
    [Fact]
    public async Task HandleAsync_Event_Success_ReturnsSuccess()
    {
        // Arrange (Given)
        var behavior = new SimpleLoggingEventBehavior<TestEvent>(NullLogger<SimpleLoggingEventBehavior<TestEvent>>.Instance);

        // Act (When)
        var result = await behavior.HandleAsync(new TestEvent(),
            (_, _) => ValueTask.FromResult(Result.Success()),
            TestContext.Current.CancellationToken);

        // Assert (Then)
        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task HandleAsync_Event_Failure_ReturnsFailure()
    {
        // Arrange (Given)
        var behavior = new SimpleLoggingEventBehavior<TestEvent>(NullLogger<SimpleLoggingEventBehavior<TestEvent>>.Instance);

        // Act (When)
        var result = await behavior.HandleAsync(new TestEvent(),
            (_, _) => ValueTask.FromResult(Result.Failure("event failure")),
            TestContext.Current.CancellationToken);

        // Assert (Then)
        Assert.False(result.IsSuccess);
    }

    [Fact]
    public async Task HandleAsync_RequestWithoutResponse_Success_ReturnsSuccess()
    {
        // Arrange (Given)
        var behavior = new SimpleLoggingBehavior<RequestWithoutResponse>(NullLogger<SimpleLoggingBehavior<RequestWithoutResponse>>.Instance);

        // Act (When)
        var result = await behavior.HandleAsync(new RequestWithoutResponse(),
            (_, _) => ValueTask.FromResult(Result.Success()),
            TestContext.Current.CancellationToken);

        // Assert (Then)
        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task HandleAsync_RequestWithoutResponse_Failure_ReturnsFailure()
    {
        // Arrange (Given)
        var behavior = new SimpleLoggingBehavior<RequestWithoutResponse>(NullLogger<SimpleLoggingBehavior<RequestWithoutResponse>>.Instance);

        // Act (When)
        var result = await behavior.HandleAsync(new RequestWithoutResponse(),
            (_, _) => ValueTask.FromResult(Result.Failure("request failure")),
            TestContext.Current.CancellationToken);

        // Assert (Then)
        Assert.False(result.IsSuccess);
    }

    [Fact]
    public async Task HandleAsync_RequestWithResponse_Success_ReturnsSuccessResult()
    {
        // Arrange (Given)
        var behavior = new SimpleLoggingBehavior<RequestWithResponse, int>(NullLogger<SimpleLoggingBehavior<RequestWithResponse, int>>.Instance);

        // Act (When)
        var result = await behavior.HandleAsync(new RequestWithResponse(),
            (_, _) => ValueTask.FromResult(Result.Success(7)),
            TestContext.Current.CancellationToken);

        // Assert (Then)
        Assert.True(result.IsSuccess);
    }

    [Fact]
    public async Task HandleAsync_RequestWithResponse_Failure_ReturnsFailureResult()
    {
        // Arrange (Given)
        var behavior = new SimpleLoggingBehavior<RequestWithResponse, int>(NullLogger<SimpleLoggingBehavior<RequestWithResponse, int>>.Instance);

        // Act (When)
        var result = await behavior.HandleAsync(new RequestWithResponse(),
            (_, _) => ValueTask.FromResult(Result.Failure<int>("typed request failure")),
            TestContext.Current.CancellationToken);

        // Assert (Then)
        Assert.False(result.IsSuccess);
    }

    [Fact]
    public async Task HandleAsync_Event_HandlerThrows_LogsErrorAndRethrows()
    {
        // Arrange (Given)
        var logger = new CapturingLogger<SimpleLoggingEventBehavior<TestEvent>>();
        var behavior = new SimpleLoggingEventBehavior<TestEvent>(logger);
        var exception = new InvalidOperationException("boom");

        // Act (When)
        var thrown = await Record.ExceptionAsync(async () => await behavior.HandleAsync(new TestEvent(),
            (_, _) => throw exception,
            TestContext.Current.CancellationToken));

        // Assert (Then)
        Assert.Same(exception, thrown);
        AssertSingleEntry(logger.Entries, LogLevel.Error, exception, nameof(TestEvent));
    }

    [Fact]
    public async Task HandleAsync_Event_CanceledByToken_LogsInformationAndRethrows()
    {
        // Arrange (Given)
        var logger = new CapturingLogger<SimpleLoggingEventBehavior<TestEvent>>();
        var behavior = new SimpleLoggingEventBehavior<TestEvent>(logger);
        var exception = new OperationCanceledException();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        // Act (When)
        var thrown = await Record.ExceptionAsync(async () => await behavior.HandleAsync(new TestEvent(),
            (_, _) => throw exception,
            cancellation.Token));

        // Assert (Then)
        Assert.Same(exception, thrown);
        AssertSingleEntry(logger.Entries, LogLevel.Information, null, nameof(TestEvent));
    }

    [Fact]
    public async Task HandleAsync_Event_CanceledWithoutToken_LogsErrorAndRethrows()
    {
        // Arrange (Given)
        var logger = new CapturingLogger<SimpleLoggingEventBehavior<TestEvent>>();
        var behavior = new SimpleLoggingEventBehavior<TestEvent>(logger);
        var exception = new OperationCanceledException();

        // Act (When)
        var thrown = await Record.ExceptionAsync(async () => await behavior.HandleAsync(new TestEvent(),
            (_, _) => throw exception,
            TestContext.Current.CancellationToken));

        // Assert (Then)
        Assert.Same(exception, thrown);
        AssertSingleEntry(logger.Entries, LogLevel.Error, exception, nameof(TestEvent));
    }

    [Fact]
    public async Task HandleAsync_RequestWithoutResponse_HandlerThrows_LogsErrorAndRethrows()
    {
        // Arrange (Given)
        var logger = new CapturingLogger<SimpleLoggingBehavior<RequestWithoutResponse>>();
        var behavior = new SimpleLoggingBehavior<RequestWithoutResponse>(logger);
        var exception = new InvalidOperationException("boom");

        // Act (When)
        var thrown = await Record.ExceptionAsync(async () => await behavior.HandleAsync(new RequestWithoutResponse(),
            (_, _) => throw exception,
            TestContext.Current.CancellationToken));

        // Assert (Then)
        Assert.Same(exception, thrown);
        AssertSingleEntry(logger.Entries, LogLevel.Error, exception, nameof(RequestWithoutResponse));
    }

    [Fact]
    public async Task HandleAsync_RequestWithoutResponse_CanceledByToken_LogsInformationAndRethrows()
    {
        // Arrange (Given)
        var logger = new CapturingLogger<SimpleLoggingBehavior<RequestWithoutResponse>>();
        var behavior = new SimpleLoggingBehavior<RequestWithoutResponse>(logger);
        var exception = new OperationCanceledException();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        // Act (When)
        var thrown = await Record.ExceptionAsync(async () => await behavior.HandleAsync(new RequestWithoutResponse(),
            (_, _) => throw exception,
            cancellation.Token));

        // Assert (Then)
        Assert.Same(exception, thrown);
        AssertSingleEntry(logger.Entries, LogLevel.Information, null, nameof(RequestWithoutResponse));
    }

    [Fact]
    public async Task HandleAsync_RequestWithoutResponse_CanceledWithoutToken_LogsErrorAndRethrows()
    {
        // Arrange (Given)
        var logger = new CapturingLogger<SimpleLoggingBehavior<RequestWithoutResponse>>();
        var behavior = new SimpleLoggingBehavior<RequestWithoutResponse>(logger);
        var exception = new OperationCanceledException();

        // Act (When)
        var thrown = await Record.ExceptionAsync(async () => await behavior.HandleAsync(new RequestWithoutResponse(),
            (_, _) => throw exception,
            TestContext.Current.CancellationToken));

        // Assert (Then)
        Assert.Same(exception, thrown);
        AssertSingleEntry(logger.Entries, LogLevel.Error, exception, nameof(RequestWithoutResponse));
    }

    [Fact]
    public async Task HandleAsync_RequestWithResponse_HandlerThrows_LogsErrorAndRethrows()
    {
        // Arrange (Given)
        var logger = new CapturingLogger<SimpleLoggingBehavior<RequestWithResponse, int>>();
        var behavior = new SimpleLoggingBehavior<RequestWithResponse, int>(logger);
        var exception = new InvalidOperationException("boom");

        // Act (When)
        var thrown = await Record.ExceptionAsync(async () => await behavior.HandleAsync(new RequestWithResponse(),
            (_, _) => throw exception,
            TestContext.Current.CancellationToken));

        // Assert (Then)
        Assert.Same(exception, thrown);
        AssertSingleEntry(logger.Entries, LogLevel.Error, exception, nameof(RequestWithResponse));
    }

    [Fact]
    public async Task HandleAsync_RequestWithResponse_CanceledByToken_LogsInformationAndRethrows()
    {
        // Arrange (Given)
        var logger = new CapturingLogger<SimpleLoggingBehavior<RequestWithResponse, int>>();
        var behavior = new SimpleLoggingBehavior<RequestWithResponse, int>(logger);
        var exception = new OperationCanceledException();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        // Act (When)
        var thrown = await Record.ExceptionAsync(async () => await behavior.HandleAsync(new RequestWithResponse(),
            (_, _) => throw exception,
            cancellation.Token));

        // Assert (Then)
        Assert.Same(exception, thrown);
        AssertSingleEntry(logger.Entries, LogLevel.Information, null, nameof(RequestWithResponse));
    }

    [Fact]
    public async Task HandleAsync_RequestWithResponse_CanceledWithoutToken_LogsErrorAndRethrows()
    {
        // Arrange (Given)
        var logger = new CapturingLogger<SimpleLoggingBehavior<RequestWithResponse, int>>();
        var behavior = new SimpleLoggingBehavior<RequestWithResponse, int>(logger);
        var exception = new OperationCanceledException();

        // Act (When)
        var thrown = await Record.ExceptionAsync(async () => await behavior.HandleAsync(new RequestWithResponse(),
            (_, _) => throw exception,
            TestContext.Current.CancellationToken));

        // Assert (Then)
        Assert.Same(exception, thrown);
        AssertSingleEntry(logger.Entries, LogLevel.Error, exception, nameof(RequestWithResponse));
    }

    private static void AssertSingleEntry(List<LogEntry> entries, LogLevel level, Exception? exception, string name)
    {
        var entry = Assert.Single(entries);
        Assert.Equal(level, entry.Level);
        Assert.Same(exception, entry.Exception);
        Assert.Contains(name, entry.State.Values);
        Assert.IsType<TimeSpan>(entry.State["ElapsedTime"]);
    }

    private sealed record TestEvent : IEvent;
    private sealed record RequestWithoutResponse : IRequest;
    private sealed record RequestWithResponse : IRequest<int>;

    private sealed record LogEntry(LogLevel Level, Exception? Exception, Dictionary<string, object?> State);

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<LogEntry> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var values = Assert.IsAssignableFrom<IEnumerable<KeyValuePair<string, object?>>>(state);
            Entries.Add(new LogEntry(logLevel, exception, values.ToDictionary()));
        }
    }
}

using System.Collections.Concurrent;
using UnambitiousFx.Functional;
using UnambitiousFx.Functional.Failures;
using UnambitiousFx.Synapse.Abstractions;

namespace UnambitiousFx.Synapse.Testing;

/// <summary>
///     An <see cref="IInvoker" /> for tests: it records every request and gives the answer configured for its type,
///     without calling any handler. A request without an answer throws an <see cref="InvalidOperationException" />.
/// </summary>
/// <remarks>
///     As with the real invoker, the answer is looked up by the exact runtime type of the request. The last answer
///     configured for a type wins. Streaming requests are not supported.
/// </remarks>
public sealed class StubInvoker : IInvoker
{
    private readonly Dictionary<Type, (object? Value, Failure? Failure)> _answers = [];
    private readonly ConcurrentQueue<object> _requests = new();

    /// <summary>
    ///     Gets a snapshot of every request received, in order, whatever its answer.
    /// </summary>
    public IReadOnlyList<object> Requests => [.. _requests];

    /// <summary>
    ///     Gets a snapshot of the received requests that are of type <typeparamref name="TRequest" /> or derive from it,
    ///     in order.
    /// </summary>
    /// <typeparam name="TRequest">The type of the requests to return.</typeparam>
    /// <returns>The matching requests, empty when there are none.</returns>
    public IReadOnlyList<TRequest> Sent<TRequest>()
        where TRequest : notnull
    {
        return [.. _requests.OfType<TRequest>()];
    }

    /// <summary>
    ///     Answers requests of type <typeparamref name="TRequest" /> with a value.
    /// </summary>
    /// <typeparam name="TRequest">The type of the request.</typeparam>
    /// <typeparam name="TResponse">The type of the response.</typeparam>
    /// <param name="value">The value to return.</param>
    /// <returns>The same invoker, for chaining.</returns>
    public StubInvoker Returns<TRequest, TResponse>(TResponse value)
        where TRequest : IRequest<TResponse>
        where TResponse : notnull
    {
        ArgumentNullException.ThrowIfNull(value);
        _answers[typeof(TRequest)] = (value, null);
        return this;
    }

    /// <summary>
    ///     Answers requests of type <typeparamref name="TRequest" />, which have no response, with a success.
    /// </summary>
    /// <typeparam name="TRequest">The type of the request.</typeparam>
    /// <returns>The same invoker, for chaining.</returns>
    public StubInvoker Succeeds<TRequest>()
        where TRequest : IRequest
    {
        _answers[typeof(TRequest)] = (null, null);
        return this;
    }

    /// <summary>
    ///     Answers requests of type <typeparamref name="TRequest" />, with or without a response, with a failure.
    /// </summary>
    /// <typeparam name="TRequest">The type of the request.</typeparam>
    /// <param name="failure">The failure to return.</param>
    /// <returns>The same invoker, for chaining.</returns>
    public StubInvoker Fails<TRequest>(Failure failure)
        where TRequest : notnull
    {
        ArgumentNullException.ThrowIfNull(failure);
        _answers[typeof(TRequest)] = (null, failure);
        return this;
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">No answer is configured for the type of the request.</exception>
    public ValueTask<Result<TResponse>> InvokeAsync<TResponse>(IRequest<TResponse> request,
        CancellationToken cancellationToken = default)
        where TResponse : notnull
    {
        return Answer(request) switch
        {
            { Failure: { } failure } => ValueTask.FromResult(Result.Failure<TResponse>(failure)),
            { Value: TResponse value } => ValueTask.FromResult(Result.Success(value)),
            _ => throw NoAnswer(request, $"Returns<{request.GetType().Name}, {typeof(TResponse).Name}>(value)")
        };
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">No answer is configured for the type of the request.</exception>
    public ValueTask<Result> InvokeAsync<TRequest>(TRequest request,
        CancellationToken cancellationToken = default)
        where TRequest : IRequest
    {
        return Answer(request) switch
        {
            { Failure: { } failure } => ValueTask.FromResult(Result.Failure(failure)),
            { Value: null } => ValueTask.FromResult(Result.Success()),
            _ => throw NoAnswer(request, $"Succeeds<{request.GetType().Name}>()")
        };
    }

    /// <summary>
    ///     Not supported: always throws.
    /// </summary>
    /// <inheritdoc />
    /// <exception cref="NotSupportedException">Always.</exception>
    public IAsyncEnumerable<Result<TItem>> InvokeStreamAsync<TItem>(IStreamRequest<TItem> request,
        CancellationToken cancellationToken = default)
        where TItem : notnull
    {
        throw new NotSupportedException(
            $"{nameof(StubInvoker)} does not support streaming requests, but received '{request.GetType().Name}'.");
    }

    private (object? Value, Failure? Failure)? Answer(object request)
    {
        ArgumentNullException.ThrowIfNull(request);
        _requests.Enqueue(request);
        return _answers.TryGetValue(request.GetType(), out var answer) ? answer : null;
    }

    private static InvalidOperationException NoAnswer(object request, string configuration)
    {
        var requestType = request.GetType().Name;
        return new InvalidOperationException(
            $"No answer configured for request type '{requestType}'. " +
            $"Call {configuration} or Fails<{requestType}>(failure) on the {nameof(StubInvoker)}.");
    }
}

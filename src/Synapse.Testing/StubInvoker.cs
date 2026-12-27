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
///     configured for a type wins; a type with and without a response has one for each. Streaming requests are not supported.
/// </remarks>
public sealed class StubInvoker : IInvoker
{
    private readonly Dictionary<Type, (object? Value, Failure? Failure)> _answers = [];
    private readonly ConcurrentQueue<object> _requests = new();

    // Separate, as in the real invoker: a type can implement both IRequest and IRequest<TResponse>. Null is a success.
    private readonly Dictionary<Type, Failure?> _voidAnswers = [];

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
        _voidAnswers[typeof(TRequest)] = null;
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
        _voidAnswers[typeof(TRequest)] = failure;
        return this;
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">No answer is configured for the type of the request.</exception>
    public ValueTask<Result<TResponse>> InvokeAsync<TResponse>(IRequest<TResponse> request,
        CancellationToken cancellationToken = default)
        where TResponse : notnull
    {
        Record(request);
        return _answers.GetValueOrDefault(request.GetType()) switch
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
        Record(request);
        if (!_voidAnswers.TryGetValue(request.GetType(), out var failure))
        {
            throw NoAnswer(request, $"Succeeds<{request.GetType().Name}>()");
        }

        return ValueTask.FromResult(failure is null ? Result.Success() : Result.Failure(failure));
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

    private void Record(object request)
    {
        ArgumentNullException.ThrowIfNull(request);
        _requests.Enqueue(request);
    }

    private static InvalidOperationException NoAnswer(object request, string configuration)
    {
        var requestType = request.GetType().Name;
        return new InvalidOperationException(
            $"No answer configured for request type '{requestType}'. " +
            $"Call {configuration} or Fails<{requestType}>(failure) on the {nameof(StubInvoker)}.");
    }
}

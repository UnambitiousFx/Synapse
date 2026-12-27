// The page shows no cancellation token: its example is not tied to a test framework.
#pragma warning disable xUnit1051

using UnambitiousFx.Functional;
using UnambitiousFx.Functional.Failures;
using UnambitiousFx.Synapse.Abstractions;

namespace UnambitiousFx.Synapse.Testing.Tests;

/// <summary>
///     The example of <c>docs/docs/testing.mdx</c>: keep both in sync.
/// </summary>
public sealed class DocumentationExampleTests
{
    [Fact]
    public async Task Adding_a_book_announces_it()
    {
        var emitter = new RecordingEmitter();
        var invoker = new StubInvoker()
            .Returns<CountBooks, int>(3)
            .Fails<ReserveBook>(new ConflictFailure("Already reserved."));

        var result = await new AddBookHandler(emitter, invoker).HandleAsync(new AddBook("Dune"));

        Assert.True(result.IsSuccess);
        var added = Assert.Single(emitter.Emitted<BookAdded>());
        Assert.Equal("Dune", added.Title);
    }

    public sealed record AddBook(string Title) : ICommand;

    public sealed record CountBooks : IQuery<int>;

    public sealed record ReserveBook(string Title) : ICommand;

    public sealed record BookAdded(string Title, int Position, bool Reserved) : IEvent;

    public sealed class AddBookHandler(IEmitter emitter, IInvoker invoker) : ICommandHandler<AddBook>
    {
        public async ValueTask<Result> HandleAsync(AddBook command, CancellationToken cancellationToken = default)
        {
            var count = await invoker.InvokeAsync(new CountBooks(), cancellationToken);
            if (!count.TryGet(out var books, out var failure))
            {
                return Result.Failure(failure);
            }

            // A book that cannot be reserved is still added.
            var reservation = await invoker.InvokeAsync(new ReserveBook(command.Title), cancellationToken);

            return await emitter.EmitAsync(
                new BookAdded(command.Title, books + 1, reservation.IsSuccess), cancellationToken);
        }
    }
}

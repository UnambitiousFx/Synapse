using System.Text.Json.Serialization;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
using Microsoft.Extensions.DependencyInjection;
using UnambitiousFx.Examples.DynamoDbOutboxAot;
using UnambitiousFx.Functional;
using UnambitiousFx.Synapse;
using UnambitiousFx.Synapse.Abstractions;
using UnambitiousFx.Synapse.Outbox.DynamoDb;

// Stores, dispatches and dead-letters events under Native AOT, against the DynamoDB Local whose URL is the argument.
if (args is not [var endpoint])
{
    Console.WriteLine("Usage: DynamoDbOutboxAot <DynamoDB Local URL>");
    return 2;
}

var tableName = $"bookshop_{Guid.NewGuid():N}";
await using var services = new ServiceCollection()
    .AddLogging()
    .AddSingleton<IAmazonDynamoDB>(new AmazonDynamoDBClient(new BasicAWSCredentials("test", "test"),
        new AmazonDynamoDBConfig { ServiceURL = endpoint, AuthenticationRegion = "eu-west-1" }))
    .AddDynamoDbEventOutbox(o => o.TableName = tableName)
    .AddSynapse(cfg =>
    {
        cfg.AddRegisterGroup(new RegisterGroup());
        cfg.SetEventOutboxStorage<DynamoDbEventOutboxStorage>();
        cfg.ConfigureOutbox(o => o.MaxRetryAttempts = 1);
        cfg.ConfigureOutboxSerialization(o => o.TypeInfoResolverChain.Add(EventsJsonContext.Default));
    })
    .BuildServiceProvider();
await using var scope = services.CreateAsyncScope();
var client = scope.ServiceProvider.GetRequiredService<IAmazonDynamoDB>();
var storage = scope.ServiceProvider.GetRequiredService<IEventOutboxStorage>();
var emitter = scope.ServiceProvider.GetRequiredService<IEmitter>();

await client.CreateTableAsync(new DynamoDbOutboxOptions { TableName = tableName }.GetCreateTableRequest());
try
{
    var items = new List<TransactWriteItem>
    {
        new()
        {
            Put = new Put
            {
                TableName = tableName,
                Item = new Dictionary<string, AttributeValue>
                {
                    ["PK"] = new() { S = "BOOK#dune" },
                    ["SK"] = new() { S = "BOOK#dune" }
                }
            }
        }
    };
    using (scope.ServiceProvider.GetRequiredService<DynamoDbOutboxTransaction>().Enlist(items))
    {
        await emitter.EmitAsync(new BookAdded("Dune"), EmitMode.Outbox);
        await emitter.EmitAsync(new BookAdded(BookAddedHandler.Rejected), EmitMode.Outbox);
    }

    await client.TransactWriteItemsAsync(new TransactWriteItemsRequest { TransactItems = items });
    var stored = await storage.GetPendingCountAsync();
    await scope.ServiceProvider.GetRequiredService<IOutboxCommit>().CommitAsync();
    var pending = await storage.GetPendingCountAsync();
    var dead = await storage.GetDeadLetterEventsAsync();

    var ok = Check("both events stored with the book", stored == 2);
    ok &= Check("event dispatched", BookAddedHandler.Received is ["Dune"]);
    ok &= Check("nothing left pending", pending == 0);
    ok &= Check("rejected event dead-lettered", dead is [{ Event: BookAdded { Title: BookAddedHandler.Rejected } }]);
    return ok ? 0 : 1;
}
finally
{
    await client.DeleteTableAsync(tableName);
}

static bool Check(string name, bool ok)
{
    Console.WriteLine($"{(ok ? "OK  " : "FAIL")} {name}");
    return ok;
}

namespace UnambitiousFx.Examples.DynamoDbOutboxAot
{
    [EventName("smoke.book-added")]
    public sealed record BookAdded(string Title) : IEvent;

    [JsonSerializable(typeof(BookAdded))]
    internal sealed partial class EventsJsonContext : JsonSerializerContext;

    [EventHandler<BookAdded>]
    public sealed class BookAddedHandler : IEventHandler<BookAdded>
    {
        public const string Rejected = "rejected";

        public static List<string> Received { get; } = [];

        public ValueTask<Result> HandleAsync(BookAdded @event, CancellationToken cancellationToken = default)
        {
            if (@event.Title == Rejected)
            {
                return ValueTask.FromResult(Result.Failure("rejected"));
            }

            Received.Add(@event.Title);
            return ValueTask.FromResult(Result.Success());
        }
    }
}

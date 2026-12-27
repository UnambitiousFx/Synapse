using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
using Microsoft.Extensions.Logging;
using UnambitiousFx.Synapse.Abstractions;

namespace UnambitiousFx.Synapse.Outbox.DynamoDb.Tests.Support;

/// <summary>
///     A throwaway table on DynamoDB Local, created for one test and deleted after it.
/// </summary>
/// <remarks>
///     The endpoint comes from <c>SYNAPSE_TEST_DYNAMODB</c>. Without it the test is skipped, unless
///     <c>SYNAPSE_REQUIRE_DB_TESTS=1</c> makes that a failure, as in the CI job that provides the database.
/// </remarks>
public sealed class TestTable : IAsyncDisposable
{
    private TestTable(IAmazonDynamoDB client, DynamoDbOutboxOptions options)
    {
        Client = client;
        Options = options;
    }

    public IAmazonDynamoDB Client { get; }

    public DynamoDbOutboxOptions Options { get; }

    public static async Task<TestTable> CreateAsync(CancellationToken cancellationToken,
        Action<DynamoDbOutboxOptions>? configure = null)
    {
        const string variable = "SYNAPSE_TEST_DYNAMODB";
        var endpoint = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            var required = Environment.GetEnvironmentVariable("SYNAPSE_REQUIRE_DB_TESTS") == "1";
            Assert.False(required, $"{variable} must be set when SYNAPSE_REQUIRE_DB_TESTS=1.");
            Assert.Skip($"{variable} is not set.");
        }

        var client = new AmazonDynamoDBClient(new BasicAWSCredentials("test", "test"),
            new AmazonDynamoDBConfig { ServiceURL = endpoint, AuthenticationRegion = "eu-west-1" });
        var options = new DynamoDbOutboxOptions { TableName = $"outbox_{Guid.NewGuid():N}" };
        configure?.Invoke(options);
        await client.CreateTableAsync(options.GetCreateTableRequest(), cancellationToken);
        return new TestTable(client, options);
    }

    public DynamoDbEventOutboxStorage CreateStorage(ILogger<DynamoDbEventOutboxStorage>? logger = null,
        DynamoDbOutboxTransaction? transaction = null)
    {
        return new DynamoDbEventOutboxStorage(Client, transaction ?? new DynamoDbOutboxTransaction(), Options,
            OutboxEventSerializer.Default, logger);
    }

    /// <summary>Reads every item of the table, whatever its partition.</summary>
    public async Task<List<Dictionary<string, AttributeValue>>> ReadItemsAsync(CancellationToken cancellationToken)
    {
        var response = await Client.ScanAsync(
            new ScanRequest { TableName = Options.TableName, ConsistentRead = true }, cancellationToken);
        return response.Items ?? [];
    }

    public async Task<Dictionary<string, AttributeValue>> ReadItemAsync(Guid id, CancellationToken cancellationToken)
    {
        return Assert.Single(await ReadItemsAsync(cancellationToken),
            item => item[Options.SortKeyName].S == id.ToString());
    }

    /// <summary>Overwrites one attribute of an item, or removes it when <paramref name="value" /> is null.</summary>
    public async Task SetAsync(Dictionary<string, AttributeValue> item, string attribute, AttributeValue? value)
    {
        if (value is null)
        {
            item.Remove(attribute);
        }
        else
        {
            item[attribute] = value;
        }

        await Client.PutItemAsync(Options.TableName, item);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Client.DeleteTableAsync(Options.TableName);
        }
        catch (ResourceNotFoundException)
        {
            // The test deleted it.
        }
        finally
        {
            Client.Dispose();
        }
    }
}

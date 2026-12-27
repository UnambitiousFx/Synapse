using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;

namespace UnambitiousFx.Synapse.Outbox.DynamoDb;

/// <summary>
///     Configures where <see cref="DynamoDbEventOutboxStorage" /> keeps its entries.
/// </summary>
/// <remarks>
///     The table can be the application's own: it needs a partition key and a sort key of type string, and no index.
/// </remarks>
public sealed class DynamoDbOutboxOptions
{
    /// <summary>
    ///     The table that holds the entries. Required.
    /// </summary>
    public string TableName { get; set; } = string.Empty;

    /// <summary>
    ///     The name of the table's partition key. Defaults to <c>"PK"</c>.
    /// </summary>
    public string PartitionKeyName { get; set; } = "PK";

    /// <summary>
    ///     The name of the table's sort key. Defaults to <c>"SK"</c>.
    /// </summary>
    public string SortKeyName { get; set; } = "SK";

    /// <summary>
    ///     What the partition key of every entry starts with, followed by <c>#</c>. Defaults to <c>"OUTBOX"</c>. No
    ///     other item of the table may use it.
    /// </summary>
    public string PartitionPrefix { get; set; } = "OUTBOX";

    /// <summary>
    ///     How many partitions the entries are spread over, from 1 to 256. Defaults to 1.
    /// </summary>
    /// <remarks>
    ///     DynamoDB accepts 1,000 write units per second on a partition, and an event of up to 1 KB consumes about four
    ///     from its storage to its completion. Every poll queries each shard. The number can be raised at any time.
    ///     Before lowering it, let the outbox drain: the entries of a removed shard are no longer read.
    /// </remarks>
    public int Shards { get; set; } = 1;

    /// <summary>
    ///     How long dead-lettered entries are kept, or <see langword="null" />, the default, to keep them until they are
    ///     removed by hand.
    /// </summary>
    /// <remarks>
    ///     DynamoDB deletes them only if Time to Live is enabled on the table for
    ///     <see cref="TimeToLiveAttributeName" />.
    /// </remarks>
    public TimeSpan? DeadLetterRetention { get; set; }

    /// <summary>
    ///     The Time to Live attribute of the table, of which there can be only one. Defaults to <c>"ttl"</c>. Only
    ///     written when <see cref="DeadLetterRetention" /> is set.
    /// </summary>
    public string TimeToLiveAttributeName { get; set; } = "ttl";

    /// <summary>
    ///     Returns the request that creates an on-demand table for these options, for tests or for an application that
    ///     gives the outbox a table of its own. It does not enable Time to Live, which DynamoDB only accepts on an
    ///     existing table.
    /// </summary>
    /// <returns>The request to pass to <see cref="IAmazonDynamoDB" />.</returns>
    /// <exception cref="InvalidOperationException">An option is not valid.</exception>
    public CreateTableRequest GetCreateTableRequest()
    {
        Validate();
        return new CreateTableRequest
        {
            TableName = TableName,
            BillingMode = BillingMode.PAY_PER_REQUEST,
            AttributeDefinitions =
            [
                new AttributeDefinition(PartitionKeyName, ScalarAttributeType.S),
                new AttributeDefinition(SortKeyName, ScalarAttributeType.S)
            ],
            KeySchema =
            [
                new KeySchemaElement(PartitionKeyName, KeyType.HASH),
                new KeySchemaElement(SortKeyName, KeyType.RANGE)
            ]
        };
    }

    internal void Validate()
    {
        Require(!string.IsNullOrWhiteSpace(TableName), nameof(TableName), "must be set");
        Require(!string.IsNullOrWhiteSpace(PartitionKeyName), nameof(PartitionKeyName), "must be set");
        Require(!string.IsNullOrWhiteSpace(SortKeyName), nameof(SortKeyName), "must be set");
        Require(SortKeyName != PartitionKeyName, nameof(SortKeyName), "must differ from the partition key");
        Require(!string.IsNullOrWhiteSpace(PartitionPrefix), nameof(PartitionPrefix), "must be set");
        Require(Shards is >= 1 and <= 256, nameof(Shards), $"must be between 1 and 256, but was {Shards}");
        Require(DeadLetterRetention is null || DeadLetterRetention > TimeSpan.Zero, nameof(DeadLetterRetention),
            $"must be positive, but was {DeadLetterRetention}");
        Require(!string.IsNullOrWhiteSpace(TimeToLiveAttributeName), nameof(TimeToLiveAttributeName), "must be set");
        Require(TimeToLiveAttributeName != PartitionKeyName && TimeToLiveAttributeName != SortKeyName,
            nameof(TimeToLiveAttributeName), "must differ from the keys of the table");
    }

    private static void Require(bool valid, string name, string rule)
    {
        if (!valid)
        {
            throw new InvalidOperationException($"{nameof(DynamoDbOutboxOptions)}.{name} {rule}.");
        }
    }
}

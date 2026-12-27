using Amazon.DynamoDBv2;
using JetBrains.Annotations;
using Microsoft.Extensions.DependencyInjection;

namespace UnambitiousFx.Synapse.Outbox.DynamoDb.Tests;

[TestSubject(typeof(DynamoDbOutboxOptions))]
public sealed class DynamoDbOutboxOptionsTests
{
    [Fact]
    public void GetCreateTableRequest_WithCustomKeyNames_DescribesAnOnDemandTableWithTextKeys()
    {
        // Arrange (Given)
        var options = new DynamoDbOutboxOptions
        {
            TableName = "bookshop",
            PartitionKeyName = "pk1",
            SortKeyName = "sk1"
        };

        // Act (When)
        var request = options.GetCreateTableRequest();

        // Assert (Then)
        Assert.Equal("bookshop", request.TableName);
        Assert.Equal(BillingMode.PAY_PER_REQUEST, request.BillingMode);
        Assert.Equal([("pk1", KeyType.HASH), ("sk1", KeyType.RANGE)],
            request.KeySchema.Select(k => (k.AttributeName, k.KeyType)));
        Assert.All(request.AttributeDefinitions, a => Assert.Equal(ScalarAttributeType.S, a.AttributeType));
    }

    public static TheoryData<string, Action<DynamoDbOutboxOptions>> InvalidOptions()
    {
        return new TheoryData<string, Action<DynamoDbOutboxOptions>>
        {
            { nameof(DynamoDbOutboxOptions.TableName), o => o.TableName = " " },
            { nameof(DynamoDbOutboxOptions.PartitionKeyName), o => o.PartitionKeyName = "" },
            { nameof(DynamoDbOutboxOptions.SortKeyName), o => o.SortKeyName = "" },
            { nameof(DynamoDbOutboxOptions.SortKeyName), o => o.SortKeyName = o.PartitionKeyName },
            { nameof(DynamoDbOutboxOptions.PartitionPrefix), o => o.PartitionPrefix = "" },
            { nameof(DynamoDbOutboxOptions.TimeToLiveAttributeName), o => o.TimeToLiveAttributeName = "" },
            { nameof(DynamoDbOutboxOptions.TimeToLiveAttributeName), o => o.TimeToLiveAttributeName = "PK" },
            { nameof(DynamoDbOutboxOptions.Shards), o => o.Shards = 0 },
            { nameof(DynamoDbOutboxOptions.Shards), o => o.Shards = 257 },
            { nameof(DynamoDbOutboxOptions.DeadLetterRetention), o => o.DeadLetterRetention = TimeSpan.Zero }
        };
    }

    [Theory]
    [MemberData(nameof(InvalidOptions))]
    public void AddDynamoDbEventOutbox_WithAnInvalidOption_ThrowsAndNamesIt(string name,
        Action<DynamoDbOutboxOptions> configure)
    {
        // Arrange (Given)
        var services = new ServiceCollection();

        // Act (When)
        var act = () => services.AddDynamoDbEventOutbox(o =>
        {
            o.TableName = "bookshop";
            configure(o);
        });

        // Assert (Then)
        Assert.Contains(name, Assert.Throws<InvalidOperationException>(act).Message);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(256)]
    public void AddDynamoDbEventOutbox_WithTheShardLimits_RegistersTheStorage(int shards)
    {
        // Arrange (Given)
        var services = new ServiceCollection();

        // Act (When)
        services.AddDynamoDbEventOutbox(o =>
        {
            o.TableName = "bookshop";
            o.Shards = shards;
        });

        // Assert (Then)
        Assert.Contains(services, d => d.ServiceType == typeof(DynamoDbEventOutboxStorage) &&
                                       d.Lifetime == ServiceLifetime.Scoped);
    }
}

using JetBrains.Annotations;

namespace UnambitiousFx.Synapse.Outbox.DynamoDb.Tests;

[TestSubject(typeof(OutboxId))]
public sealed class OutboxIdTests
{
    private static readonly DateTimeOffset Now = new(2026, 3, 4, 5, 6, 7, 89, TimeSpan.Zero);

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    [InlineData(255)]
    public void Create_WithAShard_CarriesTheShardAndTheCreationTime(int shard)
    {
        // Arrange (Given)
        // Act (When)
        var id = OutboxId.Create(Now, shard);

        // Assert (Then)
        Assert.Equal(shard, OutboxId.GetShard(id));
        Assert.Equal(Now, OutboxId.GetCreatedAt(id));
    }

    [Fact]
    public void Create_ReturnsAVersion7Uuid()
    {
        // Arrange (Given)
        // Act (When)
        var text = OutboxId.Create(Now, 255).ToString();

        // Assert (Then)
        Assert.Equal('7', text[14]);
        Assert.Contains(text[19], "89ab");
    }

    [Fact]
    public void Create_AtLaterTimesWithinOneMillisecond_SortsAsText()
    {
        // Arrange (Given) — events of one request are often stored within the same millisecond
        var times = Enumerable.Range(0, 100).Select(i => Now.AddMicroseconds(i * 9)).ToArray();

        // Act (When)
        var ids = times.Select(time => OutboxId.Create(time, 0).ToString()).ToArray();

        // Assert (Then)
        Assert.Equal(ids.Order(StringComparer.Ordinal), ids);
    }

    [Fact]
    public void Create_AtTheSameTime_ReturnsDistinctIds()
    {
        // Arrange (Given)
        // Act (When)
        var ids = Enumerable.Range(0, 1000).Select(_ => OutboxId.Create(Now, 0)).ToHashSet();

        // Assert (Then)
        Assert.Equal(1000, ids.Count);
    }
}

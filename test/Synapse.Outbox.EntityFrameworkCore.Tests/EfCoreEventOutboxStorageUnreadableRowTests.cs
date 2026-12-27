using System.Data.Common;
using System.Text.Json;
using JetBrains.Annotations;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using UnambitiousFx.Synapse.Abstractions;
using UnambitiousFx.Synapse.Outbox.EntityFrameworkCore.Tests.Support;

namespace UnambitiousFx.Synapse.Outbox.EntityFrameworkCore.Tests;

[TestSubject(typeof(EfCoreEventOutboxStorage<OutboxDbContext>))]
public sealed class EfCoreEventOutboxStorageUnreadableRowTests
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    private static readonly IReadOnlyDictionary<string, string> NoHeaders =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>Whether to claim, the stored values, and what the recorded reason must name.</summary>
    public static TheoryData<bool, string?, string?, string?, string> UnreadableRows()
    {
        var data = new TheoryData<bool, string?, string?, string?, string>();
        foreach (var claim in new[] { true, false })
        {
            data.Add(claim, "Gone.OrderShipped, Gone.Assembly", null, null, "Gone.OrderShipped");
            data.Add(claim, "System.String, System.Private.CoreLib", null, null, "does not implement IEvent");
            data.Add(claim, null, "{not json", null, "payload");
            data.Add(claim, null, "null", null, "payload");
            data.Add(claim, null, null, "[]", "headers");
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(UnreadableRows))]
    public async Task ReadingABatch_WithAnUnreadableRow_ReturnsTheOthersAndDeadLettersItWithItsReason(bool claim,
        string? eventType,
        string? payload,
        string? headers,
        string expectedReason)
    {
        // Arrange (Given)
        await using var database = await SqliteInMemoryDatabase.CreateAsync(Token);
        var unreadable = CreateRow("unreadable", 1);
        unreadable.EventType = eventType ?? unreadable.EventType;
        unreadable.Payload = payload ?? unreadable.Payload;
        unreadable.Headers = headers ?? unreadable.Headers;
        await SeedAsync(database, CreateRow("first", 0), unreadable, CreateRow("last", 2));
        await using var context = database.CreateContext();
        var storage = new EfCoreEventOutboxStorage<OutboxDbContext>(context);

        // Act (When)
        var entries = claim
            ? await storage.ClaimPendingEventsAsync(null, Lease, Token)
            : await storage.GetPendingEventsAsync(Token);

        // Assert (Then)
        Assert.Equal(["first", "last"], entries.Select(e => Assert.IsType<OutboxTestEvent>(e.Event).Name));
        var row = await ReadRowAsync(database, unreadable.Id);
        Assert.True(row.DeadLetter);
        Assert.Contains(expectedReason, row.LastError);
        Assert.Equal(1, row.Attempts);
        Assert.Null(row.ClaimedUntil);
        Assert.Null(row.ClaimToken);
        Assert.Equal(2, await storage.GetPendingCountAsync(Token));
    }

    [Fact]
    public async Task ClaimPendingEventsAsync_WithMaxCountAndUnreadableRowsFirst_FillsTheBatchWithReadableOnes()
    {
        // Arrange (Given) — a batch cut short would make the dispatcher wait a full polling interval
        await using var database = await SqliteInMemoryDatabase.CreateAsync(Token);
        await SeedAsync(database, CreateUnreadableRow(), CreateUnreadableRow(), CreateUnreadableRow(),
            CreateRow("first", 1), CreateRow("second", 2), CreateRow("third", 3));
        await using var context = database.CreateContext();
        var storage = new EfCoreEventOutboxStorage<OutboxDbContext>(context);

        // Act (When)
        var claimed = await storage.ClaimPendingEventsAsync(2, Lease, Token);

        // Assert (Then) — and no more than asked for, so the third stays claimable
        Assert.Equal(["first", "second"], claimed.Select(e => ((OutboxTestEvent)e.Event).Name));
        Assert.Equal(3, await storage.GetDeadLetterCountAsync(Token));
        Assert.Single(await storage.GetPendingEventsAsync(Token));
    }

    [Fact]
    public async Task ClaimPendingEventsAsync_WithAZeroLeaseAndAnUnreadableRow_ReturnsEachEntryOnce()
    {
        // Arrange (Given) — a lease that is already over leaves the readable entry claimable by the same call
        await using var database = await SqliteInMemoryDatabase.CreateAsync(Token);
        await SeedAsync(database, CreateRow("readable", -1), CreateUnreadableRow());
        await using var context = database.CreateContext();
        var storage = new EfCoreEventOutboxStorage<OutboxDbContext>(context);

        // Act (When)
        var claimed = await storage.ClaimPendingEventsAsync(2, TimeSpan.Zero, Token);

        // Assert (Then)
        Assert.Equal("readable", ((OutboxTestEvent)Assert.Single(claimed).Event).Name);
        Assert.Equal(1, await storage.GetDeadLetterCountAsync(Token));
    }

    [Fact]
    public async Task GetDeadLetterEventsAsync_WithAnUnreadableRow_ReturnsTheReadableOnesAndCountsBoth()
    {
        // Arrange (Given)
        await using var database = await SqliteInMemoryDatabase.CreateAsync(Token);
        var unreadable = CreateRow("unreadable", 0);
        unreadable.EventType = "Gone.OrderShipped, Gone.Assembly";
        unreadable.DeadLetter = true;
        unreadable.LastError = "original reason";
        var readable = CreateRow("readable", 1);
        readable.DeadLetter = true;
        await SeedAsync(database, unreadable, readable);
        await using var context = database.CreateContext();
        var storage = new EfCoreEventOutboxStorage<OutboxDbContext>(context);

        // Act (When)
        var deadLetters = await storage.GetDeadLetterEventsAsync(Token);

        // Assert (Then) — listing changes nothing, and the count still reveals the row left out
        Assert.Equal(readable.Id, Assert.Single(deadLetters).Id);
        Assert.Equal(2, await storage.GetDeadLetterCountAsync(Token));
        Assert.Equal("original reason", (await ReadRowAsync(database, unreadable.Id)).LastError);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadingABatch_WhenAnotherProcessClaimsTheUnreadableRowMeanwhile_LeavesItAlone(bool claim)
    {
        // Arrange (Given) — the lease of zero lets the other process take the row over
        await using var database = await SqliteInMemoryDatabase.CreateAsync(Token);
        var unreadable = CreateUnreadableRow();
        await SeedAsync(database, unreadable);
        await using var context = database.CreateContext();
        var storage = new EfCoreEventOutboxStorage<OutboxDbContext>(context);
        var otherToken = Guid.NewGuid();
        UnreadableTestEvent.OnDeserializing = () => Update(database, unreadable.Id, row =>
        {
            row.ClaimToken = otherToken;
            row.ClaimedUntil = DateTimeOffset.UtcNow + Lease;
        });

        // Act (When)
        var entries = claim
            ? await storage.ClaimPendingEventsAsync(null, TimeSpan.Zero, Token)
            : await storage.GetPendingEventsAsync(Token);

        // Assert (Then)
        Assert.Empty(entries);
        var row = await ReadRowAsync(database, unreadable.Id);
        Assert.False(row.DeadLetter);
        Assert.Equal(otherToken, row.ClaimToken);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReadingABatch_WhenTheUnreadableRowIsCompletedMeanwhile_LeavesItProcessed(bool claim)
    {
        // Arrange (Given)
        await using var database = await SqliteInMemoryDatabase.CreateAsync(Token);
        var unreadable = CreateUnreadableRow();
        await SeedAsync(database, unreadable);
        await using var context = database.CreateContext();
        var storage = new EfCoreEventOutboxStorage<OutboxDbContext>(context);
        UnreadableTestEvent.OnDeserializing = () => Update(database, unreadable.Id, row => row.Processed = true);

        // Act (When)
        _ = claim
            ? await storage.ClaimPendingEventsAsync(null, Lease, Token)
            : await storage.GetPendingEventsAsync(Token);

        // Assert (Then)
        var row = await ReadRowAsync(database, unreadable.Id);
        Assert.True(row.Processed);
        Assert.False(row.DeadLetter);
    }

    [Fact]
    public async Task ClaimPendingEventsAsync_WithAnUnreadableRow_DoesNotSaveTheApplicationsPendingChanges()
    {
        // Arrange (Given) — an application context with its own unsaved entity
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync(Token);
        var options = new DbContextOptionsBuilder<EmbeddedOutboxDbContext>().UseSqlite(connection).Options;
        await using var context = new EmbeddedOutboxDbContext(options);
        await context.Database.EnsureCreatedAsync(Token);
        context.OutboxEvents.Add(CreateUnreadableRow());
        await context.SaveChangesAsync(Token);
        var record = new BusinessRecord { Id = Guid.NewGuid(), Name = "unsaved" };
        context.Records.Add(record);
        var storage = new EfCoreEventOutboxStorage<EmbeddedOutboxDbContext>(context);

        // Act (When)
        await storage.ClaimPendingEventsAsync(null, Lease, Token);

        // Assert (Then)
        Assert.Equal(1, await storage.GetDeadLetterCountAsync(Token));
        Assert.Equal(0, await context.Records.CountAsync(Token));
        Assert.Equal(EntityState.Added, context.Entry(record).State);
    }

    [Fact]
    public async Task ClaimPendingEventsAsync_InTheContextThatStoredTheUnreadableRow_ReportsTheRecordedAttempt()
    {
        // Arrange (Given) — the context still tracks the row from AddAsync
        await using var database = await SqliteInMemoryDatabase.CreateAsync(Token);
        await using var context = database.CreateContext();
        var storage = new EfCoreEventOutboxStorage<OutboxDbContext>(context);
        await storage.AddAsync(new UnreadableTestEvent(), NoHeaders, Token);
        var id = Assert.Single(context.OutboxEvents.Local).Id;

        // Act (When)
        await storage.ClaimPendingEventsAsync(null, Lease, Token);

        // Assert (Then)
        Assert.Equal(1, await storage.GetAttemptCountAsync(id, Token));
    }

    [Fact]
    public async Task ClaimPendingEventsAsync_CanceledWhileReading_PropagatesAndDeadLettersNothing()
    {
        // Arrange (Given)
        await using var database = await SqliteInMemoryDatabase.CreateAsync(Token);
        var unreadable = CreateUnreadableRow();
        await SeedAsync(database, unreadable);
        await using var context = database.CreateContext();
        var storage = new EfCoreEventOutboxStorage<OutboxDbContext>(context);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        UnreadableTestEvent.OnDeserializing = cancellation.Cancel;

        // Act (When)
        var act = async () => await storage.ClaimPendingEventsAsync(null, Lease, cancellation.Token);

        // Assert (Then)
        await Assert.ThrowsAnyAsync<OperationCanceledException>(act);
        Assert.False((await ReadRowAsync(database, unreadable.Id)).DeadLetter);
    }

    [Fact]
    public async Task ClaimPendingEventsAsync_WhenTheDatabaseFailsWhileDeadLettering_PropagatesTheError()
    {
        // Arrange (Given)
        await using var database = await SqliteInMemoryDatabase.CreateAsync(Token);
        await SeedAsync(database, CreateUnreadableRow());
        await using var context = database.CreateContext();
        var storage = new EfCoreEventOutboxStorage<OutboxDbContext>(context);
        UnreadableTestEvent.OnDeserializing = () =>
        {
            using var other = database.CreateContext();
            other.Database.ExecuteSqlRaw("DROP TABLE outbox_events");
        };

        // Act (When)
        var act = async () => await storage.ClaimPendingEventsAsync(null, Lease, Token);

        // Assert (Then)
        await Assert.ThrowsAnyAsync<DbException>(act);
    }

    [Fact]
    public async Task ClaimPendingEventsAsync_ResolvedFromAContainerWithLogging_LogsTheUnreadableRow()
    {
        // Arrange (Given)
        await using var database = await SqliteInMemoryDatabase.CreateAsync(Token);
        var unreadable = CreateUnreadableRow();
        await SeedAsync(database, unreadable);
        var logs = new RecordingLoggerProvider();
        var services = new ServiceCollection().AddLogging(b => b.AddProvider(logs));
        services.AddDbContext<OutboxDbContext>(o => o.UseSqlite(database.ConnectionString));
        services.AddEfCoreEventOutbox<OutboxDbContext>();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var storage = scope.ServiceProvider.GetRequiredService<EfCoreEventOutboxStorage<OutboxDbContext>>();

        // Act (When)
        await storage.ClaimPendingEventsAsync(null, Lease, Token);
        await storage.GetDeadLetterEventsAsync(Token);

        // Assert (Then)
        var error = Assert.Single(logs.Entries, e => e.Level == LogLevel.Error);
        Assert.Contains(unreadable.Id.ToString(), error.Message);
        Assert.Contains("cannot be read back", error.Message);
        var warning = Assert.Single(logs.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains(unreadable.Id.ToString(), warning.Message);
    }

    private static async Task SeedAsync(SqliteInMemoryDatabase database, params OutboxEntity[] rows)
    {
        await using var context = database.CreateContext();
        context.OutboxEvents.AddRange(rows);
        await context.SaveChangesAsync(Token);
    }

    private static async Task<OutboxEntity> ReadRowAsync(SqliteInMemoryDatabase database, Guid id)
    {
        await using var context = database.CreateContext();
        return await context.OutboxEvents.SingleAsync(e => e.Id == id, Token);
    }

    private static void Update(SqliteInMemoryDatabase database, Guid id, Action<OutboxEntity> change)
    {
        using var context = database.CreateContext();
        change(context.OutboxEvents.Single(e => e.Id == id));
        context.SaveChanges();
    }

    private static OutboxEntity CreateRow(string name, int order)
    {
        return new OutboxEntity
        {
            Id = Guid.NewGuid(),
            EventType = typeof(OutboxTestEvent).AssemblyQualifiedName!,
            Payload = JsonSerializer.Serialize(new OutboxTestEvent(name)),
            Headers = "{}",
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(order - 10)
        };
    }

    private static OutboxEntity CreateUnreadableRow()
    {
        var row = CreateRow("unreadable", 0);
        row.EventType = typeof(UnreadableTestEvent).AssemblyQualifiedName!;
        return row;
    }

    private sealed class RecordingLoggerProvider : ILoggerProvider, ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName)
        {
            // EF Core logs the commands it runs through the same factory; only the storage's own entries matter.
            return categoryName.StartsWith("UnambitiousFx.", StringComparison.Ordinal)
                ? this
                : Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        }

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
            Entries.Add((logLevel, formatter(state, exception)));
        }

        public void Dispose()
        {
        }
    }
}

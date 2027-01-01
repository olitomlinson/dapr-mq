using Npgsql;
using Testcontainers.PostgreSql;

namespace ThroughputTest.Tests;

public sealed class LedgerDatabase : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder().WithImage("postgres:17-alpine").Build();

    public string ConnectionString => _postgres.GetConnectionString();

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        await Ledger.CreateSchemaAsync(ConnectionString);
    }

    public Task DisposeAsync() => _postgres.DisposeAsync().AsTask();
}

/// <summary>The ledger's views, on hand-written histories, against a real Postgres.</summary>
public sealed class LedgerTests(LedgerDatabase database) : IClassFixture<LedgerDatabase>
{
    private static readonly DateTime Start = new(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private readonly string _run = $"tp-{Guid.NewGuid():N}";

    /// <summary>Writes one event at a given second of the run, as if the ledger's clock had said so.</summary>
    private async Task AddAsync(string kind, string message, double second, string pod = "a", string? session = null, long? seq = null, Guid? delivery = null)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var insert = new NpgsqlCommand(
            "INSERT INTO events (id, run_id, kind, message_id, session, seq, pod, delivery, at) VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9)", connection);
        foreach (var value in new object?[] { Guid.NewGuid(), _run, kind, message, session, seq, pod, delivery, Start.AddSeconds(second) })
        {
            insert.Parameters.Add(new NpgsqlParameter { Value = value ?? DBNull.Value });
        }
        await insert.ExecuteNonQueryAsync();
    }

    private async Task PublishAsync(string message, double second = 0, string? session = null, long? seq = null)
    {
        await AddAsync(EventKinds.Publishing, message, second, "job", session, seq);
        await AddAsync(EventKinds.Accepted, message, second, "job", session, seq);
    }

    private async Task HandleAsync(string message, double from, double to, string pod = "a", string? session = null, long? seq = null)
    {
        var delivery = Guid.NewGuid();
        await AddAsync(EventKinds.Started, message, from, pod, session, seq, delivery);
        await AddAsync(EventKinds.Completed, message, to, pod, session, seq, delivery);
    }

    /// <summary>Session s, messages 0..n-1.</summary>
    private async Task PublishSessionAsync(int messages)
    {
        for (var seq = 0; seq < messages; seq++)
        {
            await PublishAsync($"s-{seq}", session: "s", seq: seq);
        }
    }

    private Task HandleSessionAsync(int seq, double from, double to, string pod = "a") =>
        HandleAsync($"s-{seq}", from, to, pod, "s", seq);

    private Task<LedgerSummary> SummaryAsync() => Ledger.ReconcileAsync(database.ConnectionString, _run);

    [Fact]
    public async Task ACleanRun_HasNothingToReport()
    {
        await PublishAsync("1");
        await PublishAsync("2");
        await HandleAsync("1", 1, 2);
        await HandleAsync("2", 2, 3);

        var summary = await SummaryAsync();

        Assert.Equal((2, 2, 0, 0, 0, 0), (summary.Accepted, summary.Completions, summary.Missing, summary.Duplicates, summary.OrderViolations, summary.SessionOverlaps));
        Assert.Empty(summary.Examples);
    }

    [Fact]
    public async Task ALostMessage_IsFound_ThoughAnotherWasHandledTwice()
    {
        await PublishAsync("1");
        await PublishAsync("2");
        await HandleAsync("1", 1, 2);
        await HandleAsync("1", 3, 4, "b");

        var summary = await SummaryAsync();

        Assert.Equal((1, 1), (summary.Missing, summary.Duplicates));
        Assert.Contains("missing: 2", summary.Examples);
    }

    [Fact]
    public async Task AMessageStartedButNeverCompleted_IsMissing()
    {
        await PublishAsync("1");
        await AddAsync(EventKinds.Started, "1", 1, delivery: Guid.NewGuid());

        Assert.Equal(1, (await SummaryAsync()).Missing);
    }

    [Fact]
    public async Task AMessageNeverAccepted_IsNotMissing()
    {
        // The publisher never heard back, so DaprMQ promised nothing.
        await AddAsync(EventKinds.Publishing, "1", 0);

        var summary = await SummaryAsync();

        Assert.Equal((0, 0), (summary.Accepted, summary.Missing));
    }

    [Fact]
    public async Task OtherRuns_AreLeftOut()
    {
        await PublishAsync("1");

        Assert.Equal(0, (await Ledger.ReconcileAsync(database.ConnectionString, "another-run")).Accepted);
    }

    [Fact]
    public async Task ARedeliveryWithinASession_IsADuplicate_NotAViolation()
    {
        await PublishSessionAsync(3);
        await HandleSessionAsync(0, 1, 2);
        await HandleSessionAsync(1, 2.1, 3);
        await HandleSessionAsync(0, 4, 5, "b"); // the acks were lost with the lease
        await HandleSessionAsync(1, 5.1, 6, "b");
        await HandleSessionAsync(2, 6.1, 7, "b");

        var summary = await SummaryAsync();

        Assert.Equal((2, 0), (summary.Duplicates, summary.OrderViolations));
    }

    [Fact]
    public async Task ASessionThatMovesToAnotherPodOutOfOrder_IsAViolation()
    {
        // Each pod saw its own messages in order, which is all SessionOrderTracker can check.
        await PublishSessionAsync(3);
        await HandleSessionAsync(0, 1, 2);
        await HandleSessionAsync(2, 3, 4, "b");
        await HandleSessionAsync(1, 5, 6, "a");

        var summary = await SummaryAsync();

        Assert.Equal(1, summary.OrderViolations);
        Assert.Contains("out of order: s-2", summary.Examples);
    }

    [Fact]
    public async Task AMessageStartedBeforeTheLastOneCompleted_IsAViolation()
    {
        await PublishSessionAsync(2);
        await HandleSessionAsync(0, 1, 5);
        await HandleSessionAsync(1, 3, 6, "b");

        Assert.Equal(1, (await SummaryAsync()).OrderViolations);
    }

    [Fact]
    public async Task TwoPodsInOneSessionAtOnce_IsAnOverlap()
    {
        await PublishSessionAsync(2);
        await HandleSessionAsync(0, 1, 5); // carried on after losing its lease
        await HandleSessionAsync(0, 3, 4, "b");
        await HandleSessionAsync(1, 6, 7, "b");

        var summary = await SummaryAsync();

        Assert.Equal((1, 0), (summary.SessionOverlaps, summary.OrderViolations));
    }

    [Fact]
    public async Task TheLongestStall_IsTheLongestWaitForAMessageWhileSomeRemain()
    {
        await PublishAsync("1");
        await PublishAsync("2");
        await PublishAsync("3");
        await HandleAsync("1", 1, 2);
        await HandleAsync("1", 10, 12, "b"); // handling one again isn't progress
        await HandleAsync("2", 21, 22);
        await HandleAsync("3", 22, 23);

        Assert.Equal(20, (await SummaryAsync()).LongestStallSeconds, 3);
    }

    [Fact]
    public async Task AnEmptyQueue_IsNotAStall()
    {
        await PublishAsync("1");
        await HandleAsync("1", 1, 2);
        await PublishAsync("2", second: 60);
        await HandleAsync("2", 62, 63);

        Assert.Equal(3, (await SummaryAsync()).LongestStallSeconds, 3);
    }

    [Fact]
    public async Task AFaultsEffect_IsTheLongestStallBetweenItAndTheNextFault()
    {
        await PublishAsync("1");
        await PublishAsync("2");
        await PublishAsync("3");
        await HandleAsync("1", 1, 2);
        await HandleAsync("2", 11, 12); // 10s after the first fault
        await HandleAsync("3", 14, 15);
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        foreach (var (name, second, ready) in new (string, double, double?)[] { ("worker-kill", 5, 8), ("gateway-kill", 13, null) })
        {
            await using var insert = new NpgsqlCommand("INSERT INTO faults (id, run_id, name, targets, at, recovered_at) VALUES ($1, $2, $3, 'p', $4, $5)", connection);
            foreach (var value in new object[] { Guid.NewGuid(), _run, name, Start.AddSeconds(second), ready is { } r ? Start.AddSeconds(r) : DBNull.Value })
            {
                insert.Parameters.Add(new NpgsqlParameter { Value = value });
            }
            await insert.ExecuteNonQueryAsync();
        }

        await using var query = new NpgsqlCommand("SELECT name, ready_seconds, longest_stall_seconds FROM fault_effects WHERE run_id = $1 ORDER BY at", connection);
        query.Parameters.Add(new NpgsqlParameter { Value = _run });
        var effects = new List<(string, double?, double)>();
        await using var reader = await query.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            effects.Add((reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetDouble(1), reader.GetDouble(2)));
        }

        Assert.Equal([("worker-kill", 3, 10), ("gateway-kill", null, 3)], effects);
    }

    [Fact]
    public async Task TheWriter_RecordsEveryEventOfManyCallers()
    {
        await using (var ledger = new Ledger(database.ConnectionString, _run, "a"))
        {
            await Task.WhenAll(Enumerable.Range(0, 500).Select(async n =>
            {
                await ledger.RecordAsync([new(EventKinds.Publishing, $"{n}"), new(EventKinds.Accepted, $"{n}")]);
                await ledger.RecordAsync([new(EventKinds.Completed, $"{n}", Delivery: Guid.NewGuid())]);
            }));
        }

        var summary = await SummaryAsync();

        Assert.Equal((500, 500, 0, 0), (summary.Accepted, summary.Completions, summary.Missing, summary.Duplicates));
    }

    [Fact]
    public async Task AWriteRepeatedAfterALostReply_IsRecordedOnce()
    {
        LedgerEvent[] events = [new(EventKinds.Completed, "1", Delivery: Guid.NewGuid())];

        await Ledger.InsertAsync(database.ConnectionString, _run, "a", events);
        await Ledger.InsertAsync(database.ConnectionString, _run, "a", events);

        Assert.Equal(1, (await SummaryAsync()).Completions);
    }

    [Fact]
    public async Task RecordAsync_WaitsForALedgerThatIsDown()
    {
        // Returning early would let a handler ack a message that was never recorded.
        await using var ledger = new Ledger("Host=127.0.0.1;Port=1;Timeout=1", _run, "a");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ledger.RecordAsync([new(EventKinds.Completed, "1")], cts.Token));
    }

    [Fact]
    public async Task CreatingTheSchemaAgain_KeepsTheEvents()
    {
        await PublishAsync("1");

        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Ledger.CreateSchemaAsync(database.ConnectionString)));

        Assert.Equal(1, (await SummaryAsync()).Accepted);
    }
}

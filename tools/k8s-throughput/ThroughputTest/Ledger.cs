using System.Threading.Channels;
using Npgsql;
using NpgsqlTypes;

namespace ThroughputTest;

public static class EventKinds
{
    public const string Publishing = "publishing";
    public const string Accepted = "accepted";
    public const string Started = "started";
    public const string Completed = "completed";
}

/// <summary>One row of the ledger. <see cref="Id"/> is made here, so writing an event again changes nothing.</summary>
public sealed record LedgerEvent(string Kind, string MessageId, string? Session = null, long? Seq = null, Guid? Delivery = null)
{
    public Guid Id { get; } = Guid.NewGuid();
}

/// <summary>What the ledger's views say about one run. Examples name up to 100 of the messages behind a failure.</summary>
public sealed record LedgerSummary
{
    public long Accepted { get; init; }
    public long Completions { get; init; }
    public long Missing { get; init; }
    public long Duplicates { get; init; }
    public long OrderViolations { get; init; }
    public long SessionOverlaps { get; init; }
    public double LongestStallSeconds { get; init; }
    public IReadOnlyList<string> Examples { get; init; } = [];
}

/// <summary>
/// Records every message published and handled in a Postgres of its own (ledger.sql), so a run can be
/// checked message by message however many pods were killed during it. Callers wait for their events to
/// commit: a handler that acks after <see cref="RecordAsync"/> never acks a message the ledger missed.
/// Events from many callers go in one insert, and are retried until they are written.
/// </summary>
public sealed class Ledger : IAsyncDisposable
{
    private const int MaxBatch = 2000;
    private const int MaxExamples = 100;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(500);

    private sealed record Pending(IReadOnlyList<LedgerEvent> Events, TaskCompletionSource Written);

    private readonly string _connectionString;
    private readonly string _runId;
    private readonly string _pod;
    private readonly Channel<Pending> _queue = Channel.CreateUnbounded<Pending>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _stopping = new();
    private readonly Task _writing;

    public Ledger(string connectionString, string runId, string pod)
    {
        (_connectionString, _runId, _pod) = (connectionString, runId, pod);
        _writing = Task.Run(WriteAsync);
    }

    /// <summary>Returns once the events are committed, however long the ledger takes, or when <paramref name="ct"/> is cancelled.</summary>
    public async Task RecordAsync(IReadOnlyList<LedgerEvent> events, CancellationToken ct = default)
    {
        var pending = new Pending(events, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        await _queue.Writer.WriteAsync(pending, ct);
        await pending.Written.Task.WaitAsync(ct);
    }

    private async Task WriteAsync()
    {
        var batch = new List<Pending>();
        try
        {
            while (await _queue.Reader.WaitToReadAsync(_stopping.Token))
            {
                batch.Clear();
                var events = new List<LedgerEvent>();
                while (events.Count < MaxBatch && _queue.Reader.TryRead(out var pending))
                {
                    batch.Add(pending);
                    events.AddRange(pending.Events);
                }

                while (true)
                {
                    try
                    {
                        await InsertAsync(_connectionString, _runId, _pod, events, _stopping.Token);
                        break;
                    }
                    catch (Exception ex) when (ex is NpgsqlException or TimeoutException && !_stopping.IsCancellationRequested)
                    {
                        Console.WriteLine($"ledger write failed, retrying: {ex.Message}");
                        await Task.Delay(RetryDelay, _stopping.Token);
                    }
                }
                batch.ForEach(p => p.Written.TrySetResult());
            }
        }
        catch (Exception ex)
        {
            // Stopping, or a mistake no retry will fix (a bad row): either way nobody may think it was written.
            _queue.Writer.TryComplete();
            while (_queue.Reader.TryRead(out var pending))
            {
                batch.Add(pending);
            }
            batch.ForEach(p => p.Written.TrySetException(ex));
        }
    }

    public static async Task InsertAsync(string connectionString, string runId, string pod, IReadOnlyList<LedgerEvent> events, CancellationToken ct = default)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var insert = new NpgsqlCommand("""
            INSERT INTO events (id, run_id, kind, message_id, session, seq, pod, delivery)
            SELECT e.id, $1, e.kind, e.message_id, e.session, e.seq, $2, e.delivery
            FROM unnest($3, $4, $5, $6, $7, $8) AS e(id, kind, message_id, session, seq, delivery)
            ON CONFLICT (id) DO NOTHING
            """, connection);
        insert.Parameters.Add(new NpgsqlParameter { Value = runId });
        insert.Parameters.Add(new NpgsqlParameter { Value = pod });
        void Column<T>(NpgsqlDbType type, Func<LedgerEvent, T> value) =>
            insert.Parameters.Add(new NpgsqlParameter { Value = events.Select(value).ToArray(), NpgsqlDbType = NpgsqlDbType.Array | type });
        Column(NpgsqlDbType.Uuid, e => e.Id);
        Column(NpgsqlDbType.Text, e => e.Kind);
        Column(NpgsqlDbType.Text, e => e.MessageId);
        Column(NpgsqlDbType.Text, e => e.Session);
        Column(NpgsqlDbType.Bigint, e => e.Seq);
        Column(NpgsqlDbType.Uuid, e => e.Delivery);
        await insert.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Creates the tables if they're missing and brings the views up to date. Existing events are kept.</summary>
    public static async Task CreateSchemaAsync(string connectionString, CancellationToken ct = default)
    {
        await using var resource = typeof(Ledger).Assembly.GetManifestResourceStream("ledger.sql")!;
        var sql = await new StreamReader(resource).ReadToEndAsync(ct);
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        // CREATE ... IF NOT EXISTS still fails when two sessions run it at once.
        await using var create = new NpgsqlCommand($"SELECT pg_advisory_xact_lock(20270101); {sql}", connection, transaction);
        await create.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
    }

    public static async Task<LedgerSummary> ReconcileAsync(string connectionString, string runId, CancellationToken ct = default)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);

        async Task<T> ScalarAsync<T>(string sql)
        {
            await using var command = new NpgsqlCommand(sql, connection) { CommandTimeout = 300 };
            command.Parameters.Add(new NpgsqlParameter { Value = runId });
            return (T)(await command.ExecuteScalarAsync(ct))!;
        }

        return new LedgerSummary
        {
            Accepted = await ScalarAsync<long>("SELECT count(*) FROM messages WHERE run_id = $1 AND accepted_at IS NOT NULL"),
            Completions = await ScalarAsync<long>("SELECT count(*) FROM events WHERE run_id = $1 AND kind = 'completed'"),
            Missing = await ScalarAsync<long>("SELECT count(*) FROM missing WHERE run_id = $1"),
            Duplicates = await ScalarAsync<long>("SELECT coalesce(sum(completions - 1), 0)::bigint FROM duplicates WHERE run_id = $1"),
            OrderViolations = await ScalarAsync<long>("SELECT count(*) FROM order_violations WHERE run_id = $1"),
            SessionOverlaps = await ScalarAsync<long>("SELECT count(*) FROM session_overlaps WHERE run_id = $1"),
            LongestStallSeconds = await ScalarAsync<double>("SELECT coalesce(max(seconds), 0) FROM stalls WHERE run_id = $1"),
            Examples =
            [
                .. await ScalarAsync<string[]>($"SELECT coalesce(array_agg('missing: ' || message_id), '{{}}') FROM (SELECT message_id FROM missing WHERE run_id = $1 ORDER BY accepted_at LIMIT {MaxExamples}) m"),
                .. await ScalarAsync<string[]>($"SELECT coalesce(array_agg('out of order: ' || message_id), '{{}}') FROM (SELECT message_id FROM order_violations WHERE run_id = $1 ORDER BY first_started_at LIMIT {MaxExamples}) m")
            ]
        };
    }

    /// <summary>Waits up to 10 seconds for what's queued to be written.</summary>
    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        _stopping.CancelAfter(TimeSpan.FromSeconds(10));
        await _writing;
        _stopping.Dispose();
    }
}

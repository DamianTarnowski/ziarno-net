using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Npgsql;

namespace Ziarno.DatabaseTests;

/// <summary>What the database would say about the interrupted transaction after a failover or a crash.</summary>
public enum Server
{
    /// <summary>The same server, running without a break.</summary>
    Same,

    /// <summary>A restarted server that still knows the transaction.</summary>
    Restarted,

    /// <summary>A server that has not given out that number yet.</summary>
    NumberFromTheFuture,

    /// <summary>A server whose log no longer reaches that far back.</summary>
    NumberForgotten,

    /// <summary>A server that gave the number to someone else, who committed.</summary>
    NumberOfAnotherCommitted,

    /// <summary>A server that gave the number to someone else, who rolled back.</summary>
    NumberOfAnotherRolledBack,
}

/// <summary>
/// Stands between the usage sink and the database. Once armed, it changes the transaction number and the server start time that the sink remembers,
/// and then breaks the connection at COMMIT: before it, during it, or after the database has committed.
/// </summary>
internal sealed class CommitCut : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly EndPoint _database;
    private readonly Moment _moment;
    private readonly Task _run;
    private long? _number;
    private bool _otherServer;
    private int _stage;   // 0: passes everything, 1: waits for the question about the transaction number, 2: for its answer, 3: for COMMIT

    public enum Moment
    {
        BeforeCommit,
        WhileCommitting,
        AfterCommit,
    }

    public CommitCut(string connectionString, Moment moment)
    {
        var target = new NpgsqlConnectionStringBuilder(connectionString);
        _moment = moment;
        _database = FaultProxy.EndPointOf(target);
        _listener.Start();
        ConnectionString = FaultProxy.Through(target, _listener);
        _run = ServeAsync();
    }

    public string ConnectionString { get; }

    /// <summary>Runs after the database has committed, before the client notices the broken connection.</summary>
    public Func<Task>? BeforeDrop { get; init; }

    public TaskCompletionSource Cut { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task ArmAsync(TestSchema schema, Server server)
    {
        _number = server is Server.Same or Server.Restarted ? null : await NumberAsync(schema, server);
        _otherServer = server != Server.Same;
        Volatile.Write(ref _stage, server == Server.Same ? 3 : 1);
    }

    /// <summary>A COMMIT of a write to the table takes about 1.5 s: a deferred trigger waits inside it.</summary>
    public static string SlowCommitSql(string schema, string table) => $"""
        CREATE FUNCTION {schema}.slow_commit() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN PERFORM pg_sleep(1.5); RETURN NULL; END $$;
        CREATE CONSTRAINT TRIGGER slow_commit AFTER INSERT ON {schema}.{table} DEFERRABLE INITIALLY DEFERRED FOR EACH ROW EXECUTE FUNCTION {schema}.slow_commit();
        """;

    private static async Task<long> NumberAsync(TestSchema schema, Server server)
    {
        if (server == Server.NumberForgotten)
        {
            return 0;   // txid_status returns NULL, as for a number older than the transaction log
        }

        await using var connection = await schema.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var command = new NpgsqlCommand("SELECT txid_current()", connection, transaction);
        var number = (long)(await command.ExecuteScalarAsync())!;
        await (server == Server.NumberOfAnotherRolledBack ? transaction.RollbackAsync() : transaction.CommitAsync());
        return server == Server.NumberFromTheFuture ? number + 1_000_000_000 : number;
    }

    private async Task ServeAsync()
    {
        var connections = new List<Task>();
        try
        {
            while (true)
            {
                connections.Add(RelayAsync(await _listener.AcceptTcpClientAsync(_stop.Token)));
            }
        }
        catch (OperationCanceledException)
        {
        }

        await Task.WhenAll(connections);
    }

    private async Task RelayAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                using var backend = FaultProxy.SocketTo(_database);
                await backend.ConnectAsync(_database, _stop.Token);
                await using var server = new NetworkStream(backend);
                await using var frontend = client.GetStream();
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                var both = new[] { RequestsAsync(frontend, server, stop.Token), RepliesAsync(server, frontend, stop.Token) };
                await Task.WhenAny(both);
                await stop.CancelAsync();
                await Task.WhenAll(both);
            }
            catch (Exception error) when (error is OperationCanceledException or IOException or SocketException)
            {
                // One of the sides has closed.
            }
        }
    }

    private async Task RequestsAsync(Stream frontend, Stream server, CancellationToken ct)
    {
        var buffer = new byte[1 << 16];
        int read;
        while ((read = await frontend.ReadAsync(buffer, ct)) > 0)
        {
            if (buffer.AsSpan(0, read).IndexOf("txid_current"u8) >= 0)
            {
                Interlocked.CompareExchange(ref _stage, 2, 1);
            }

            // Npgsql sends COMMIT alone, after it has received the transaction number. The zero ends the command: "COMMIT" is also in "READ COMMITTED".
            var cut = _moment != Moment.AfterCommit && Volatile.Read(ref _stage) == 3 && buffer.AsSpan(0, read).IndexOf("COMMIT\0"u8) >= 0;
            if (!cut || _moment == Moment.WhileCommitting)
            {
                await server.WriteAsync(buffer.AsMemory(0, read), ct);
            }

            if (cut)
            {
                Finish();
                return;
            }
        }
    }

    private async Task RepliesAsync(Stream server, Stream frontend, CancellationToken ct)
    {
        var header = new byte[5];
        while (await server.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, ct) == header.Length)
        {
            var payload = new byte[BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1)) - 4];
            await server.ReadExactlyAsync(payload, ct);

            // The transaction number and the server start time in binary form: the number of columns (2 B), then a length (4 B) and a value (8 B) for each.
            if (header[0] == (byte)'D' && Volatile.Read(ref _stage) == 2)
            {
                if (_number is { } number)
                {
                    BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(6), number);
                }

                if (_otherServer && payload.Length == 26)
                {
                    payload[^1] ^= 1;
                }

                Volatile.Write(ref _stage, 3);
            }
            else if (_moment == Moment.AfterCommit && header[0] == (byte)'C' && payload.AsSpan().StartsWith("COMMIT"u8) && Volatile.Read(ref _stage) == 3)
            {
                if (BeforeDrop is { } act)
                {
                    await act();
                }

                Finish();
                return;
            }

            await frontend.WriteAsync(header, ct);
            await frontend.WriteAsync(payload, ct);
        }
    }

    private void Finish()
    {
        Volatile.Write(ref _stage, 0);
        Cut.TrySetResult();
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _run;
        _listener.Stop();
        _stop.Dispose();
    }
}

using System.Net;
using System.Net.Sockets;
using System.Text;
using Npgsql;

namespace Ziarno.DatabaseTests;

/// <summary>When the connection breaks, relative to the command that commits a write.</summary>
public enum Fault
{
    None,

    /// <summary>The database committed, but the answer never reached the application.</summary>
    LoseReply,

    /// <summary>The command never reached the database, so the transaction is rolled back.</summary>
    CutBeforeCommit,

    /// <summary>The application lost the connection, and the database commits a moment later, while the application is already trying again.</summary>
    CommitLater,
}

/// <summary>Stands between the application and the database, and breaks the connection at the moment chosen by the test.</summary>
internal sealed class FaultProxy : IAsyncDisposable
{
    /// <summary>With the terminating zero: "READ COMMITTED" travels together with the first command of a transaction.</summary>
    public const string Commit = "COMMIT\0";

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Socket, byte> _clients = new();
    private readonly Lock _lock = new();
    private readonly EndPoint _database;
    private byte[] _match = [];
    private Func<Fault>? _choose;
    private Action? _then;
    private int _hits;
    private volatile bool _down;

    public FaultProxy(string connectionString)
    {
        var target = new NpgsqlConnectionStringBuilder(connectionString);
        _database = EndPointOf(target);
        _listener.Start();
        ConnectionString = Through(target, _listener);
        _ = Task.Run(AcceptAsync);
    }

    public string ConnectionString { get; }

    /// <summary>How many times the fault has happened.</summary>
    public int Hits => Volatile.Read(ref _hits);

    /// <summary>The database is unreachable: open connections break and new ones end at once.</summary>
    public bool Down
    {
        get => _down;
        set
        {
            _down = value;
            if (value)
            {
                foreach (var client in _clients.Keys)
                {
                    client.Dispose();
                }
            }
        }
    }

    /// <summary>The fault in the next <paramref name="times"/> packets that contain <paramref name="command"/>.</summary>
    public void Next(Fault fault, string command = Commit, int times = 1, Action? then = null)
    {
        Each(() => times-- > 0 ? fault : Fault.None, command);
        lock (_lock)
        {
            _then = then;
        }
    }

    public void Each(Func<Fault> choose, string command = Commit)
    {
        lock (_lock)
        {
            (_match, _choose, _then, _hits) = (Encoding.ASCII.GetBytes(command), choose, null, 0);
        }
    }

    internal static EndPoint EndPointOf(NpgsqlConnectionStringBuilder target) => target.Host!.StartsWith('/')
        ? new UnixDomainSocketEndPoint(Path.Combine(target.Host, $".s.PGSQL.{target.Port}"))
        : IPAddress.TryParse(target.Host, out var address)
            ? new IPEndPoint(address, target.Port)
            : new IPEndPoint(Dns.GetHostAddresses(target.Host, AddressFamily.InterNetwork)[0], target.Port);

    internal static Socket SocketTo(EndPoint database) =>
        new(database.AddressFamily, SocketType.Stream, database is IPEndPoint ? ProtocolType.Tcp : ProtocolType.Unspecified);

    internal static string Through(NpgsqlConnectionStringBuilder target, TcpListener listener) => new NpgsqlConnectionStringBuilder(target.ConnectionString)
    {
        Host = IPAddress.Loopback.ToString(),
        Port = ((IPEndPoint)listener.LocalEndpoint).Port,
        SslMode = SslMode.Disable,
        GssEncryptionMode = GssEncryptionMode.Disable,
    }.ConnectionString;

    private (Fault Fault, Action? Then) Choose(ReadOnlySpan<byte> sent)
    {
        lock (_lock)
        {
            if (_choose is null || sent.IndexOf(_match) < 0 || _choose() is not (not Fault.None and var fault))
            {
                return default;
            }

            _hits++;
            return (fault, _then);
        }
    }

    private async Task AcceptAsync()
    {
        while (true)
        {
            Socket client;
            try
            {
                client = await _listener.AcceptSocketAsync();
            }
            catch (Exception error) when (error is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }

            if (_down)
            {
                client.Dispose();
            }
            else
            {
                _ = Task.Run(() => ServeAsync(client));
            }
        }
    }

    private async Task ServeAsync(Socket client)
    {
        using var server = SocketTo(_database);
        _clients[client] = 0;
        try
        {
            await server.ConnectAsync(_database);
            var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var replies = ReplyAsync(client, server, lost);
            var buffer = new byte[64 * 1024];
            while (await client.ReceiveAsync(buffer.AsMemory()) is > 0 and var length)
            {
                var (fault, then) = Choose(buffer.AsSpan(0, length));
                if (fault == Fault.None)
                {
                    await SendAsync(server, buffer.AsMemory(0, length));
                    continue;
                }

                if (fault == Fault.CutBeforeCommit)
                {
                    server.Dispose();
                }
                else
                {
                    lost.SetResult();
                    if (fault == Fault.CommitLater)
                    {
                        client.Dispose();
                        await Task.Delay(400);
                    }

                    await SendAsync(server, buffer.AsMemory(0, length));
                    await replies.WaitAsync(TimeSpan.FromSeconds(20));   // the database answered, so the write is committed
                }

                then?.Invoke();
                return;
            }
        }
        catch (Exception error) when (error is SocketException or ObjectDisposedException or TimeoutException)
        {
            // A broken connection is what the test asked for.
        }
        finally
        {
            _clients.TryRemove(client, out _);
            client.Dispose();
        }
    }

    private static async Task ReplyAsync(Socket client, Socket server, TaskCompletionSource lost)
    {
        var buffer = new byte[64 * 1024];
        try
        {
            while (await server.ReceiveAsync(buffer.AsMemory()) is > 0 and var length)
            {
                if (lost.Task.IsCompleted)
                {
                    return;
                }

                await SendAsync(client, buffer.AsMemory(0, length));
            }
        }
        catch (Exception error) when (error is SocketException or ObjectDisposedException)
        {
            // The other side has closed.
        }

        client.Dispose();
    }

    private static async Task SendAsync(Socket socket, ReadOnlyMemory<byte> data)
    {
        while (data.Length > 0)
        {
            data = data[await socket.SendAsync(data)..];
        }
    }

    public ValueTask DisposeAsync()
    {
        Down = true;
        _listener.Dispose();
        return default;
    }
}

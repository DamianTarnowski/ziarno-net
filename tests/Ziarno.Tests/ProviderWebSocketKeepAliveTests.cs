using System.Net;
using System.Net.Sockets;
using Ziarno.Providers;

namespace Ziarno.Tests;

/// <summary>A voice socket detects a dead network path: probes during silence and, on Linux, also a limit on unacknowledged data.</summary>
public sealed class ProviderWebSocketKeepAliveTests
{
    [Fact]
    public async Task Voice_socket_has_keep_alive_probes_and_a_limit_on_unacknowledged_data()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        using var socket = await ProviderWebSockets.AttemptAsync((IPEndPoint)listener.LocalEndpoint, TestContext.Current.CancellationToken);

        Assert.NotEqual(0, (int)socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive)!);
        Assert.Equal(15, (int)socket.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime)!);
        if (OperatingSystem.IsLinux())
        {
            var limit = new byte[sizeof(int)];
            socket.GetRawSocketOption(6, 18, limit);   // IPPROTO_TCP, TCP_USER_TIMEOUT
            Assert.Equal(30_000, BitConverter.ToInt32(limit));
        }
    }
}

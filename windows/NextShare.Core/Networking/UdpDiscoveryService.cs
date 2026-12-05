using System.Net;
using System.Net.Sockets;

namespace NextShare.Core.Networking;

public sealed class UdpDiscoveryService : IAsyncDisposable
{
    private readonly Func<DiscoveryAnnouncement> getAnnouncement;
    private readonly int requestedPort;
    private readonly object sync = new();
    private UdpClient? listener;
    private CancellationTokenSource? lifetime;
    private Task? receiveTask;

    public UdpDiscoveryService(Func<DiscoveryAnnouncement> getAnnouncement,
        int requestedPort = DiscoveryProtocol.DefaultPort)
    {
        this.getAnnouncement = getAnnouncement;
        this.requestedPort = requestedPort;
    }

    public int Port { get; private set; }

    public void Start()
    {
        lock (sync)
        {
            if (listener is not null)
            {
                return;
            }

            var udp = new UdpClient(AddressFamily.InterNetwork);
            udp.Client.ExclusiveAddressUse = false;
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.EnableBroadcast = true;
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, requestedPort));
            Port = ((IPEndPoint)udp.Client.LocalEndPoint!).Port;
            lifetime = new CancellationTokenSource();
            listener = udp;
            CancellationToken cancellationToken = lifetime.Token;
            receiveTask = Task.Run(() => ReceiveLoopAsync(udp, cancellationToken));
        }
    }

    private async Task ReceiveLoopAsync(UdpClient udp, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                UdpReceiveResult received = await udp.ReceiveAsync(cancellationToken).ConfigureAwait(false);
                DiscoveryMessage? message = DiscoveryProtocol.Decode(received.Buffer);
                if (message?.Kind != "query")
                {
                    continue;
                }

                byte[] response = DiscoveryProtocol.CreateAdvertisement(message.RequestId, getAnnouncement());
                await udp.SendAsync(response, response.Length,
                    new IPEndPoint(received.RemoteEndPoint.Address, received.RemoteEndPoint.Port)).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (SocketException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    public async ValueTask StopAsync()
    {
        Task? pending;
        lock (sync)
        {
            if (listener is null)
            {
                return;
            }

            lifetime!.Cancel();
            listener.Close();
            pending = receiveTask;
            listener = null;
            receiveTask = null;
            lifetime.Dispose();
            lifetime = null;
        }

        if (pending is not null)
        {
            await pending.ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
    }
}

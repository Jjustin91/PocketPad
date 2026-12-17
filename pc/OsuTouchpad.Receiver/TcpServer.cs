using System.Net;
using System.Net.Sockets;

namespace OsuTouchpad.Receiver;

public delegate void TouchPacketHandler(in TouchPacket packet);

/// <summary>
/// Listens on 127.0.0.1:&lt;port&gt;, accepts one TCP client at a time with TCP_NODELAY,
/// and reads 12-byte packets on a dedicated high-priority thread with zero per-packet allocations.
/// </summary>
public sealed class TcpServer : IDisposable
{
    public const int DefaultPort = 5005;

    private readonly IPAddress _listenAddress;
    private readonly int _requestedPort;
    private readonly TouchPacketHandler _onPacket;
    private readonly Action<EndPoint?>? _onClientConnected;
    private readonly Action<string>? _onClientDisconnected;
    private readonly object _stateLock = new();

    private TcpListener? _listener;
    private TcpClient? _activeClient;
    private CancellationTokenSource? _cts;
    private Thread? _thread;
    private bool _disposed;

    public TcpServer(
        int port,
        TouchPacketHandler onPacket,
        Action<EndPoint?>? onClientConnected = null,
        Action<string>? onClientDisconnected = null,
        IPAddress? listenAddress = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(port);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        ArgumentNullException.ThrowIfNull(onPacket);

        _requestedPort = port;
        _onPacket = onPacket;
        _onClientConnected = onClientConnected;
        _onClientDisconnected = onClientDisconnected;
        _listenAddress = listenAddress ?? IPAddress.Loopback;
    }

    public int BoundPort { get; private set; }

    public void Start()
    {
        lock (_stateLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_thread is not null)
            {
                throw new InvalidOperationException("TcpServer is already started.");
            }

            _listener = new TcpListener(_listenAddress, _requestedPort);
            _listener.Start(backlog: 1);
            BoundPort = ((IPEndPoint)_listener.LocalEndpoint).Port;

            _cts = new CancellationTokenSource();
            _thread = new Thread(RunLoop)
            {
                Name = "OsuTouchpad-TcpReceiver",
                IsBackground = true,
            };

            try
            {
                _thread.Priority = ThreadPriority.Highest;
            }
            catch
            {
                // Ignore if OS/environment restricts raising thread priority.
            }

            _thread.Start();
        }
    }

    public void Stop()
    {
        Thread? threadToJoin;

        lock (_stateLock)
        {
            if (_cts is null)
            {
                return;
            }

            _cts.Cancel();

            try
            {
                _activeClient?.Close();
            }
            catch
            {
                // Best-effort abort of blocked stream read.
            }

            try
            {
                _listener?.Stop();
            }
            catch
            {
                // Best-effort abort of blocked AcceptTcpClient.
            }

            threadToJoin = _thread;
        }

        if (threadToJoin is not null && Thread.CurrentThread != threadToJoin)
        {
            threadToJoin.Join(TimeSpan.FromSeconds(2));
        }

        lock (_stateLock)
        {
            _cts?.Dispose();
            _cts = null;
            _listener = null;
            _activeClient = null;
            _thread = null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();
    }

    private void RunLoop()
    {
        CancellationToken token;
        TcpListener listener;

        lock (_stateLock)
        {
            if (_cts is null || _listener is null)
            {
                return;
            }

            token = _cts.Token;
            listener = _listener;
        }

        // Single reusable buffer shared across all reads/connections (zero per-packet allocations).
        byte[] receiveBuffer = new byte[PacketStreamReader.DefaultBufferSize];

        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = listener.AcceptTcpClient();
            }
            catch (SocketException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (InvalidOperationException) when (token.IsCancellationRequested)
            {
                break;
            }

            lock (_stateLock)
            {
                if (token.IsCancellationRequested)
                {
                    client.Dispose();
                    break;
                }

                _activeClient = client;
            }

            HandleClient(client, receiveBuffer, token);
        }
    }

    private void HandleClient(TcpClient client, byte[] receiveBuffer, CancellationToken token)
    {
        string disconnectReason = "client closed connection";

        try
        {
            client.NoDelay = true;
            client.ReceiveBufferSize = 65536;
            EnableTcpKeepAlive(client.Client);

            _onClientConnected?.Invoke(client.Client.RemoteEndPoint);

            NetworkStream stream = client.GetStream();
            PacketStreamReader reader = new(stream, receiveBuffer);

            while (!token.IsCancellationRequested)
            {
                ReadPacketResult result = reader.ReadNext(out TouchPacket packet);
                switch (result)
                {
                    case ReadPacketResult.Ok:
                        _onPacket(in packet);
                        break;

                    case ReadPacketResult.EndOfStream:
                        disconnectReason = "client closed connection";
                        return;

                    case ReadPacketResult.TruncatedStream:
                        disconnectReason = $"stream ended mid-packet ({reader.BufferedBytes} trailing bytes)";
                        return;

                    case ReadPacketResult.InvalidPacket:
                        disconnectReason = "invalid packet header (unknown touch event type)";
                        return;
                }
            }

            disconnectReason = "server stopping";
        }
        catch (IOException ex)
        {
            disconnectReason = token.IsCancellationRequested ? "server stopping" : ex.Message;
        }
        catch (SocketException ex)
        {
            disconnectReason = token.IsCancellationRequested ? "server stopping" : ex.Message;
        }
        catch (ObjectDisposedException)
        {
            disconnectReason = token.IsCancellationRequested ? "server stopping" : "socket disposed";
        }
        finally
        {
            lock (_stateLock)
            {
                if (ReferenceEquals(_activeClient, client))
                {
                    _activeClient = null;
                }
            }

            client.Dispose();
            _onClientDisconnected?.Invoke(disconnectReason);
        }
    }

    private static void EnableTcpKeepAlive(Socket socket)
    {
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 3);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 1);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
        }
        catch (SocketException)
        {
            // Keepalive tuning is best-effort; ignore if unsupported on host platform.
        }
        catch (PlatformNotSupportedException)
        {
            // Ignore on platforms without per-socket keepalive intervals.
        }
    }
}

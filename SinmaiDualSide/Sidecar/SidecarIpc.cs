using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using MelonLoader;

namespace SinmaiDualSide.Sidecar;

internal enum IpcMsgType : byte
{
    Hello = 1,
    BootSync = 2,
    WindowSync = 3,
    PartBegin = 4,
    PartReady = 5,
    RejoinRequest = 6,
    RejoinPayload = 7,
    Heartbeat = 8,
    RemoteInput = 9,
    SideEnded = 10,
    Shutdown = 11,
    ModMessage = 12,
    StandaloneOpen = 13,
    AimeControl = 14,
    AimeState = 15,
    CreditPayRequest = 16,
    CreditPayResponse = 17,
    RejoinDismiss = 18
}

internal readonly struct IpcPacket(IpcMsgType type, byte[] payload)
{
    internal readonly IpcMsgType Type = type;
    internal readonly byte[] Payload = payload;
}

// Non-blocking loopback TCP framed message link shared by Host (server) and Sidecar (client).
// Background threads handle all socket I/O so neither Unity main thread ever blocks.
internal sealed class SidecarIpcLink : IDisposable
{
    private readonly bool _isServer;
    private readonly int _port;
    private readonly Func<IpcPacket, bool> _fastHandler;
    private readonly ConcurrentQueue<IpcPacket> _inbox = new();
    private readonly BlockingCollection<IpcPacket> _outbox = new();
    private readonly CancellationTokenSource _cts = new();

    private TcpListener _listener;
    private TcpClient _client;
    private volatile bool _connected;
    private Thread _ioThread;

    internal bool IsConnected => _connected;

    internal SidecarIpcLink(bool isServer, int port, Func<IpcPacket, bool> fastHandler = null)
    {
        _isServer = isServer;
        _port = port;
        _fastHandler = fastHandler;
    }

    internal void Start()
    {
        _ioThread = new Thread(RunLoop) { IsBackground = true, Name = _isServer ? "DualSide.IpcHost" : "DualSide.IpcSidecar" };
        _ioThread.Start();
    }

    internal void Send(IpcMsgType type, byte[] payload = null)
    {
        if (_cts.IsCancellationRequested) return;
        if (type == IpcMsgType.Heartbeat && !_connected) return;
        try { _outbox.Add(new IpcPacket(type, payload ?? [])); }
        catch { /* shutting down */ }
    }

    internal bool TryReceive(out IpcPacket packet) => _inbox.TryDequeue(out packet);

    private void RunLoop()
    {
        var token = _cts.Token;
        if (_isServer)
        {
            try
            {
                _listener = new TcpListener(IPAddress.Loopback, _port);
                _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                _listener.Start(1);
            }
            catch (Exception ex)
            {
                MelonLogger.Error($"[DualSide] IPC listen failed on 127.0.0.1:{_port}: {ex.Message}");
                return;
            }
        }

        while (!token.IsCancellationRequested)
        {
            try
            {
                TcpClient cli;
                if (_isServer)
                {
                    cli = _listener.AcceptTcpClient();
                }
                else
                {
                    cli = new TcpClient();
                    cli.Connect(IPAddress.Loopback, _port);
                }

                cli.NoDelay = true;
                cli.SendBufferSize = 256 * 1024;
                cli.ReceiveBufferSize = 256 * 1024;
                _client = cli;
                _connected = true;

                using (cli)
                using (var stream = cli.GetStream())
                using (var writerCts = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    var writer = new Thread(state =>
                    {
                        var (s, ct) = ((NetworkStream, CancellationToken))state;
                        WriteLoop(s, ct);
                    }) { IsBackground = true, Name = "DualSide.IpcWrite" };
                    writer.Start((stream, writerCts.Token));
                    try { ReadLoop(stream, token); }
                    finally
                    {
                        writerCts.Cancel();
                        try { stream.Close(); } catch { /* ignore */ }
                        writer.Join(500);
                    }
                }
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException)
            {
                if (!token.IsCancellationRequested) Thread.Sleep(150);
            }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested)
                {
                    MelonLogger.Warning($"[DualSide] IPC session ended: {ex.Message}");
                    Thread.Sleep(200);
                }
            }
            finally
            {
                _connected = false;
                _client = null;
            }
        }
    }

    private void ReadLoop(NetworkStream stream, CancellationToken token)
    {
        var header = new byte[5];
        while (!token.IsCancellationRequested)
        {
            if (!ReadExact(stream, header, 5)) break;
            var type = (IpcMsgType)header[0];
            var len = BitConverter.ToInt32(header, 1);
            if (len is < 0 or > 64 * 1024 * 1024) throw new InvalidDataException($"Invalid IPC frame length {len}");
            var payload = len == 0 ? [] : new byte[len];
            if (len > 0 && !ReadExact(stream, payload, len)) break;
            var pkt = new IpcPacket(type, payload);
            if (_fastHandler != null && _fastHandler(pkt)) continue;
            _inbox.Enqueue(pkt);
        }
    }

    private void WriteLoop(NetworkStream stream, CancellationToken token)
    {
        var header = new byte[5];
        try
        {
            foreach (var pkt in _outbox.GetConsumingEnumerable(token))
            {
                var payload = pkt.Payload ?? [];
                header[0] = (byte)pkt.Type;
                var len = payload.Length;
                header[1] = (byte)len;
                header[2] = (byte)(len >> 8);
                header[3] = (byte)(len >> 16);
                header[4] = (byte)(len >> 24);
                stream.Write(header, 0, 5);
                if (len > 0) stream.Write(payload, 0, len);
                stream.Flush();
            }
        }
        catch { /* stream closed or cancelled */ }
    }

    private static bool ReadExact(Stream s, byte[] buf, int count)
    {
        var off = 0;
        while (off < count)
        {
            var n = s.Read(buf, off, count - off);
            if (n <= 0) return false;
            off += n;
        }
        return true;
    }

    public void Dispose()
    {
        _cts.Cancel();
        _outbox.CompleteAdding();
        try { _listener?.Stop(); } catch { /* ignore */ }
        try { _client?.Close(); } catch { /* ignore */ }
    }
}
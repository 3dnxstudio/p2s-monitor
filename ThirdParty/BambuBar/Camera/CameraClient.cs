using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading.Channels;
using P2SMonitor.Connection;

namespace BambuBar.Core.Camera;

public sealed record CameraConfig
{
    public required string Host { get; init; }
    /// <summary>The printer serial, which its certificate is named after.</summary>
    public required string Serial { get; init; }
    public required string AccessCode { get; init; }
}

public abstract record CameraFailure
{
    public sealed record Unauthorized : CameraFailure;
    public sealed record Unreachable(string Reason) : CameraFailure;
    public sealed record LiveviewUnavailable : CameraFailure;
    public sealed record CertificateRejected : CameraFailure;
    public sealed record TimedOut : CameraFailure;
    public sealed record Closed : CameraFailure;
    public sealed record Unsupported(string Reason) : CameraFailure;
    public sealed record Malformed(string Reason) : CameraFailure;

}

public abstract record CameraEvent
{
    /// <summary>The first frame is on its way: a short description of the stream ("H.264 · 1920×1080") and its
    /// picture size.</summary>
    public sealed record Started(string Description, int Width, int Height) : CameraEvent;
    /// <summary>A compressed video frame (an access unit in Annex-B) for the decoder.</summary>
    public sealed record Video(VideoFrame Frame) : CameraEvent
    {
        public bool IsKeyframe => Frame.IsKeyframe;
    }
    public sealed record Failed(CameraFailure Failure) : CameraEvent;
}

/// <summary>
/// One connection to a printer's camera, used once: <see cref="Start"/>, then <see cref="Stop"/> or a
/// <see cref="CameraEvent.Failed"/>. Events are delivered on the <see cref="SynchronizationContext"/> the client was
/// created on (the UI thread in the app) or, without one, on a background reader, in order. <see cref="Log"/> is called
/// on the client's own queue (for the probe). Start and Stop may be called from any thread.
/// </summary>
public interface ICameraClient
{
    Action<CameraEvent>? OnEvent { get; set; }
    Action<string>? Log { get; set; }
    void Start();
    void Stop();
    Task Completion => Task.CompletedTask;
}

public static class CameraClient
{
    public static ICameraClient Create(CameraConfig config) => new RtspCameraClient(config);
}

/// <summary>Runs posted work one item at a time, in order, on the thread pool: a camera client's own queue, like the
/// Mac's DispatchQueue. Work posted after <see cref="Close"/> is dropped.</summary>
internal sealed class CameraQueue : SynchronizationContext
{
    private readonly Channel<Action> _work = Channel.CreateUnbounded<Action>(new() { SingleReader = true });

    public Task Completion { get; }

    public CameraQueue(Action<Exception> onError)
    {
        Completion = Task.Run(async () =>
        {
            var previous = Current;
            await foreach (var work in _work.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                SetSynchronizationContext(this);
                try { work(); }
                catch (Exception e) { onError(e); }
                finally { SetSynchronizationContext(previous); }
            }
        });
    }

    public void Run(Action work) => _work.Writer.TryWrite(work);

    public override void Post(SendOrPostCallback d, object? state) => Run(() => d(state));

    public override SynchronizationContext CreateCopy() => this;

    public void Close() => _work.Writer.TryComplete();
}

/// <summary>
/// A TLS 1.2 connection to the camera. The configured serial and bundled Bambu authorities identify the printer.
/// Every callback runs on the owner queue.
/// </summary>
internal sealed class CameraSocket
{
    public Action? OnReady { get; set; }
    public Action<byte[]>? OnData { get; set; }
    /// <summary>Called once, unless the owner closed the socket itself.</summary>
    public Action<CameraFailure>? OnClose { get; set; }
    public Action<string>? Log { get; set; }

    private readonly string _host;
    private readonly int _port;
    private readonly string _serial;
    private readonly CameraQueue _queue;
    private readonly CancellationTokenSource _stop = new();
    private readonly Channel<byte[]> _outbound = Channel.CreateUnbounded<byte[]>(new() { SingleReader = true });
    private readonly object _gate = new();
    private Socket? _socket;
    private SslStream? _stream;
    private Task? _writer;
    public Task Completion { get; private set; } = Task.CompletedTask;
    // Read and written on the queue only.
    private bool _closed;

    public CameraSocket(string host, int port, string serial, CameraQueue queue)
    {
        _host = host;
        _port = port;
        _serial = serial;
        _queue = queue;
    }

    /// <summary>Call on the queue.</summary>
    public void Open(TimeSpan? timeout = null)
    {
        Log?.Invoke($"connecting to {_host}:{_port}");
        var token = _stop.Token;
        var connectTimeout = timeout ?? TimeSpan.FromSeconds(10);
        Completion = Task.Run(async () =>
        {
            await RunAsync(connectTimeout, token).ConfigureAwait(false);
            if (_writer is { } writer) await writer.ConfigureAwait(false);
        });
    }

    public void Send(byte[] data)
    {
        if (_closed) return;
        _outbound.Writer.TryWrite(data);
    }

    /// <summary>Sends a last message, then closes without reporting it. Call on the queue.</summary>
    public void Close(byte[]? last = null)
    {
        if (_closed) return;
        _closed = true;
        Task? writer;
        lock (_gate) writer = _writer;
        if (last is not null && writer is not null)
        {
            _outbound.Writer.TryWrite(last);
            _outbound.Writer.TryComplete();
            _ = writer.WaitAsync(TimeSpan.FromSeconds(2)).ContinueWith(_ => Teardown(), TaskScheduler.Default);
        }
        else
        {
            _outbound.Writer.TryComplete();
            Teardown();
        }
    }

    private void Teardown()
    {
        Socket? socket;
        SslStream? stream;
        _stop.Cancel();
        lock (_gate)
        {
            socket = _socket;
            stream = _stream;
            _socket = null;
            _stream = null;
        }
        try { stream?.Dispose(); } catch (Exception) { }
        try { socket?.Dispose(); } catch (Exception) { }
        _ = Completion.ContinueWith(_ => _stop.Dispose(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private async Task RunAsync(TimeSpan connectTimeout, CancellationToken token)
    {
        try
        {
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            lock (_gate)
            {
                if (token.IsCancellationRequested) { socket.Dispose(); return; }
                _socket = socket;
            }
            EnableKeepAlive(socket);
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                timeout.CancelAfter(connectTimeout);
                try
                {
                    await socket.ConnectAsync(_host, _port, timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    Fail(new CameraFailure.TimedOut());
                    return;
                }
            }
            var stream = new SslStream(new NetworkStream(socket, ownsSocket: true), leaveInnerStreamOpen: false);
            lock (_gate)
            {
                if (token.IsCancellationRequested) { stream.Dispose(); return; }
                _stream = stream;
            }
            using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                handshake.CancelAfter(connectTimeout);
                await stream.AuthenticateAsClientAsync(PrinterTls.Options(_serial), handshake.Token).ConfigureAwait(false);
            }
            var writer = Task.Run(() => WriteLoopAsync(stream, token), CancellationToken.None);
            lock (_gate) _writer = writer;
            _queue.Run(() =>
            {
                if (_closed) return;
                Log?.Invoke($"connected to port {_port}");
                OnReady?.Invoke();
            });
            await ReadLoopAsync(stream, token).ConfigureAwait(false);
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            // Closed by the owner.
        }
        catch (OperationCanceledException)
        {
            Fail(new CameraFailure.TimedOut());
        }
        catch (AuthenticationException)
        {
            Fail(new CameraFailure.CertificateRejected());
        }
        catch (SocketException e)
        {
            Fail(Describe(e.SocketErrorCode));
        }
        catch (IOException e)
        {
            Fail(e.InnerException is SocketException se
                ? Describe(se.SocketErrorCode)
                : new CameraFailure.Unreachable(e.Message));
        }
        catch (ObjectDisposedException)
        {
            Fail(new CameraFailure.Closed());
        }
    }

    private static CameraFailure Describe(SocketError error) => error == SocketError.ConnectionRefused
        ? new CameraFailure.LiveviewUnavailable()
        : new CameraFailure.Unreachable(error.ToString());

    private async Task ReadLoopAsync(SslStream stream, CancellationToken token)
    {
        var chunk = new byte[512 * 1024];
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        while (!token.IsCancellationRequested)
        {
            idle.CancelAfter(TimeSpan.FromSeconds(15));
            var read = await stream.ReadAsync(chunk, idle.Token).ConfigureAwait(false);
            if (read == 0)
            {
                Fail(new CameraFailure.Closed());
                return;
            }
            var data = chunk.AsSpan(0, read).ToArray();
            _queue.Run(() =>
            {
                if (!_closed) OnData?.Invoke(data);
            });
        }
    }

    private async Task WriteLoopAsync(SslStream stream, CancellationToken token)
    {
        try
        {
            await foreach (var data in _outbound.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                await stream.WriteAsync(data, token).ConfigureAwait(false);
                await stream.FlushAsync(token).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or NotSupportedException)
        {
            if (!token.IsCancellationRequested) Fail(new CameraFailure.Unreachable(e.Message));
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Reports a failure on the queue, unless the owner closed the socket first.</summary>
    private void Fail(CameraFailure failure) => _queue.Run(() =>
    {
        if (_closed) return;
        Close();
        OnClose?.Invoke(failure);
    });

    private static void EnableKeepAlive(Socket socket)
    {
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 10);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 5);
        }
        catch (SocketException) { }
        catch (PlatformNotSupportedException) { }
    }
}

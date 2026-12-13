using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using ServerChat.Protocol;

namespace ServerChat.Client;

public sealed class ChatRequestException(ErrorResponse error) : Exception(error.Message)
{
    public string Code { get; } = error.Code;
}

public enum DisconnectReason
{
    Local,
    ServerStopping,
    ConnectionLost,
    EventQueueFull
}

/// <summary>One successful login owns one session, including its initial snapshot and event queue.</summary>
public sealed class ChatClient : IAsyncDisposable
{
    private readonly TcpClient _socket;
    private readonly NetworkStream _stream;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource<Packet>> _pending = new();
    private readonly Channel<ChatEvent> _events = Channel.CreateBounded<ChatEvent>(256);
    private readonly Task<DisconnectReason> _reader;
    private readonly object _closeGate = new();
    private Task? _disconnect;
    private bool _leaving;
    private int _closed;
    private DisconnectReason _reason;

    public JoinedResponse Snapshot { get; }
    public Task<DisconnectReason> Completion => _reader;
    public bool IsConnected => Volatile.Read(ref _closed) == 0 && Volatile.Read(ref _disconnect) is null;

    private ChatClient(TcpClient socket, JoinedResponse snapshot)
    {
        Snapshot = snapshot;
        _socket = socket;
        _stream = socket.GetStream();
        _reader = ReceiveAsync();
    }

    public static async Task<ChatClient> ConnectAsync(IPAddress address, int port, string userName,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(address);
        ArgumentException.ThrowIfNullOrWhiteSpace(userName);
        if (port is < 1 or > 65535) throw new ArgumentOutOfRangeException(nameof(port));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var socket = new TcpClient(address.AddressFamily) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(address, port, deadline.Token).ConfigureAwait(false);
            var stream = socket.GetStream();
            var join = Packet.Create(PacketKind.Join, new JoinRequest(userName.Trim()));
            await PacketStream.WriteAsync(stream, join, deadline.Token).ConfigureAwait(false);
            var reply = await PacketStream.ReadAsync(stream, deadline.Token).ConfigureAwait(false)
                ?? throw new EndOfStreamException("Сервер закрыл соединение при входе.");
            if (reply.Id != join.Id) throw new ProtocolException("Неверный идентификатор ответа на вход.");
            ValidateReply(reply, PacketKind.Joined);
            return new ChatClient(socket, reply.ReadPayload<JoinedResponse>());
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            socket.Dispose();
            throw new TimeoutException("Сервер не ответил при подключении.");
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public IAsyncEnumerable<ChatEvent> ReadEventsAsync(CancellationToken cancellationToken = default) =>
        _events.Reader.ReadAllAsync(cancellationToken);

    public Task SendMessageAsync(string text, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (text.Length > ProtocolLimits.MaxTextLength)
            throw new ArgumentOutOfRangeException(nameof(text));
        if (!IsConnected) throw new IOException("Соединение закрыто.");
        return RequestAsync(Packet.Create(PacketKind.SendMessage, new SendMessageRequest(text)), cancellationToken);
    }

    public Task UploadImageAsync(string fileName, byte[] bytes, string caption, CancellationToken token = default)
    {
        if (bytes.Length is 0 or > ProtocolLimits.MaxImageBytes) throw new ArgumentOutOfRangeException(nameof(bytes));
        return Task.Run(async () =>
        {
            var request = new UploadImageRequest(Path.GetFileName(fileName), Convert.ToBase64String(bytes), caption);
            await RequestAsync(Packet.Create(PacketKind.UploadImage, request), token);
        }, token);
    }

    public async Task<byte[]> GetImageAsync(Guid id, bool thumbnail, CancellationToken token = default)
    {
        var request = Packet.Create(PacketKind.GetImage, new GetImageRequest(id, thumbnail));
        var reply = await RequestAsync(request, token, PacketKind.Image).ConfigureAwait(false);
        var image = reply.ReadPayload<ImageResponse>();
        if (image.AttachmentId != id) throw new ProtocolException("Неверный идентификатор изображения.");
        var bytes = Convert.FromBase64String(image.ContentBase64);
        if (bytes.Length is 0 or > ProtocolLimits.MaxImageBytes) throw new ProtocolException("Неверный размер изображения.");
        return bytes;
    }

    public Task EditMessageAsync(Guid id, string text, CancellationToken token = default) =>
        RequestAsync(Packet.Create(PacketKind.EditMessage, new EditMessageRequest(id, text)), token);

    public Task DeleteMessageAsync(Guid id, CancellationToken token = default) =>
        RequestAsync(Packet.Create(PacketKind.DeleteMessage, new DeleteMessageRequest(id)), token);

    public async Task<HistoryResponse> GetHistoryAsync(long? before, CancellationToken token = default)
    {
        var packet = Packet.Create(PacketKind.GetHistory, new HistoryRequest(before, ProtocolLimits.MaxHistoryPageSize));
        var reply = await RequestAsync(packet, token, PacketKind.History).ConfigureAwait(false);
        return reply.ReadPayload<HistoryResponse>();
    }

    private async Task<Packet> RequestAsync(Packet request, CancellationToken cancellationToken,
        PacketKind expected = PacketKind.Acknowledged)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var response = new TaskCompletionSource<Packet>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(request.Id, response)) throw new InvalidOperationException("Повторный запрос.");
        try
        {
            await WriteAsync(request, deadline.Token).ConfigureAwait(false);
            var reply = await response.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
            ValidateReply(reply, expected);
            return reply;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            if (_lifetime.IsCancellationRequested) throw new IOException("Соединение закрыто.");
            throw new TimeoutException("Сервер не подтвердил запрос.");
        }
        finally
        {
            _pending.TryRemove(request.Id, out _);
        }
    }

    private static void ValidateReply(Packet reply, PacketKind expected)
    {
        if (reply.Kind == PacketKind.Error) throw new ChatRequestException(reply.ReadPayload<ErrorResponse>());
        if (reply.Kind != expected) throw new ProtocolException("Неожиданный ответ сервера.");
    }

    private async Task WriteAsync(Packet packet, CancellationToken token)
    {
        await _writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // Cancellation during a write may leave a partial frame on the wire.
            await PacketStream.WriteAsync(_stream, packet, token).ConfigureAwait(false);
        }
        catch
        {
            Close(DisconnectReason.ConnectionLost);
            throw;
        }
        finally
        {
            _writer.Release();
        }
    }

    private async Task<DisconnectReason> ReceiveAsync()
    {
        try
        {
            while (true)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                idle.CancelAfter(TimeSpan.FromSeconds(60));
                var packet = await PacketStream.ReadAsync(_stream, idle.Token).ConfigureAwait(false);
                if (packet is null) break;
                switch (packet.Kind)
                {
                    case PacketKind.Ping:
                        await WriteAsync(Packet.Create(PacketKind.Pong, new EmptyPayload(), packet.Id),
                            idle.Token).ConfigureAwait(false);
                        break;
                    case PacketKind.ServerStopping:
                        Close(DisconnectReason.ServerStopping);
                        return _reason;
                    case PacketKind.ChatEvent:
                        if (!_events.Writer.TryWrite(packet.ReadPayload<ChatEvent>()))
                        {
                            Close(DisconnectReason.EventQueueFull);
                            return _reason;
                        }
                        break;
                    case PacketKind.Error:
                    case PacketKind.History:
                    case PacketKind.Image:
                    case PacketKind.Acknowledged:
                        // A late reply to a cancelled request may no longer have a waiter.
                        if (_pending.TryGetValue(packet.Id, out var waiter)) waiter.TrySetResult(packet);
                        break;
                    default:
                        throw new ProtocolException("Неизвестный ответ сервера.");
                }
            }
        }
        catch (Exception error) when (error is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // Consumers observe the disconnect via Completion even when no request was in flight.
        }
        finally
        {
            Close(DisconnectReason.ConnectionLost);
        }
        return _reason;
    }

    private void Close(DisconnectReason reason)
    {
        lock (_closeGate)
        {
            if (_closed != 0) return;
            _reason = _leaving ? DisconnectReason.Local : reason;
            Volatile.Write(ref _closed, 1);
            _lifetime.Cancel();
            _socket.Dispose();
            _events.Writer.TryComplete();
        }
    }

    public Task DisconnectAsync()
    {
        lock (_closeGate) return _disconnect ??= DisconnectCoreAsync();
    }

    private async Task DisconnectCoreAsync()
    {
        if (_closed == 0)
        {
            _leaving = true;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                await RequestAsync(Packet.Create(PacketKind.Leave, new EmptyPayload()), timeout.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or SocketException or OperationCanceledException
                or ObjectDisposedException or ChatRequestException or TimeoutException)
            {
                // A lost connection cannot acknowledge Leave.
            }
            finally
            {
                Close(DisconnectReason.Local);
            }
        }
        await _reader.ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => new(DisconnectAsync());
}

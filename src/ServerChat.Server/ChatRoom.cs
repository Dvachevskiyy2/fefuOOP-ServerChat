using ServerChat.Core;
using ServerChat.Protocol;

namespace ServerChat.Server;

/// <summary>All methods are called by one command loop; socket writes never run here.</summary>
internal sealed class ChatRoom
{
    private readonly IMessageRepository _repository;
    private readonly TimeProvider _clock;
    private readonly Dictionary<Guid, IChatPeer> _users = new();
    private readonly Dictionary<PacketKind, Func<IChatPeer, Packet, ValueTask>> _handlers;
    private long _eventSequence;
    private long _messageSequence;

    internal ChatRoom(IMessageRepository repository, TimeProvider clock)
    {
        _repository = repository;
        _clock = clock;
        _handlers = new()
        {
            [PacketKind.Join] = JoinAsync,
            [PacketKind.SendMessage] = SendMessageAsync,
            [PacketKind.EditMessage] = EditAsync,
            [PacketKind.DeleteMessage] = DeleteAsync,
            [PacketKind.GetHistory] = HistoryAsync,
            [PacketKind.UploadImage] = UploadImageAsync,
            [PacketKind.GetImage] = GetImageAsync,
            [PacketKind.Leave] = LeaveAsync,
            [PacketKind.Ping] = (peer, packet) => ReplyAsync(peer, packet, PacketKind.Pong),
            [PacketKind.Pong] = (_, _) => ValueTask.CompletedTask
        };
    }

    internal async ValueTask DispatchAsync(IChatPeer peer, Packet packet)
    {
        if (peer.IsClosing) return;
        if (peer.UserName is null && packet.Kind != PacketKind.Join)
        {
            Error(peer, packet, "not_joined", "Сначала войдите в чат.");
            return;
        }
        if (!_handlers.TryGetValue(packet.Kind, out var handler))
        {
            Error(peer, packet, "unsupported_command", "Команда пока не поддерживается сервером.");
            return;
        }
        try
        {
            await handler(peer, packet);
        }
        catch (ProtocolException)
        {
            Error(peer, packet, "invalid_payload", "Некорректные данные команды.");
        }
    }

    private async ValueTask JoinAsync(IChatPeer peer, Packet packet)
    {
        if (peer.UserName is not null)
        {
            Error(peer, packet, "already_joined", "Вы уже вошли в чат.");
            return;
        }
        string name = packet.ReadPayload<JoinRequest>().UserName.Trim();
        if (name.Length is 0 or > ProtocolLimits.MaxUserNameLength || name.Any(char.IsControl))
        {
            Error(peer, packet, "invalid_name", "Имя должно содержать от 1 до 32 символов без управляющих символов.");
            return;
        }
        if (_users.Values.Any(user => StringComparer.OrdinalIgnoreCase.Equals(user.UserName, name)))
        {
            Error(peer, packet, "name_in_use", "Это имя уже используется.");
            return;
        }

        // Read storage before registering, so failed storage cannot leave a half-joined user.
        var recent = await _repository.GetRecentAsync(ProtocolLimits.MaxHistoryPageSize + 1, CancellationToken.None);
        if (recent.Count > 0) _messageSequence = Math.Max(_messageSequence, recent[^1].Sequence);
        peer.SetUserName(name);
        _users.Add(peer.SessionId, peer);
        long sequence = ++_eventSequence;
        UserInfo[] users = Users();
        var history = new HistoryResponse(recent.TakeLast(ProtocolLimits.MaxHistoryPageSize).Select(ToInfo).ToArray(),
            recent.Count > ProtocolLimits.MaxHistoryPageSize);
        Send(peer, Packet.Create(PacketKind.Joined,
            new JoinedResponse(peer.SessionId, sequence, users, history), packet.Id));
        Broadcast(new ChatEvent(sequence, "user_joined", _clock.GetUtcNow(), User(peer), users, null), peer.SessionId);
    }

    private async ValueTask SendMessageAsync(IChatPeer peer, Packet packet)
    {
        string text = packet.ReadPayload<SendMessageRequest>().Text;
        if (string.IsNullOrWhiteSpace(text) || text.Length > ProtocolLimits.MaxTextLength)
        {
            Error(peer, packet, "invalid_text", "Сообщение должно содержать от 1 до 4000 символов.");
            return;
        }
        var message = new ChatMessage(Guid.NewGuid(), _messageSequence + 1,
            peer.SessionId, peer.UserName!, _clock.GetUtcNow(), text);
        await _repository.AddAsync(message, CancellationToken.None);
        await PublishAsync(peer, packet, message);
    }

    private async ValueTask UploadImageAsync(IChatPeer peer, Packet packet)
    {
        if (_repository is not IImageRepository images)
        {
            Error(peer, packet, "unsupported_command", "Сервер не поддерживает изображения.");
            return;
        }
        var request = packet.ReadPayload<UploadImageRequest>();
        if (request.Caption.Length > ProtocolLimits.MaxTextLength)
        {
            Error(peer, packet, "invalid_text", "Слишком длинная подпись.");
            return;
        }
        var received = _clock.GetUtcNow();
        (ImageMetadata metadata, ImageData data) prepared;
        try { prepared = ImageProcessor.Prepare(request); }
        catch (Exception error) when (error is InvalidDataException or FormatException or ArgumentException)
        {
            Error(peer, packet, "invalid_image", "Нужен корректный PNG или JPEG до 5 МБ и 40 Мп, не более 16384 пикселей по стороне.");
            return;
        }
        var message = new ChatMessage(Guid.NewGuid(), _messageSequence + 1, peer.SessionId,
            peer.UserName!, received, request.Caption, Attachment: prepared.metadata);
        images.AddImage(message, prepared.data);
        await PublishAsync(peer, packet, message);
    }

    private ValueTask GetImageAsync(IChatPeer peer, Packet packet)
    {
        var request = packet.ReadPayload<GetImageRequest>();
        var content = (_repository as IImageRepository)?.GetImage(request.AttachmentId, request.Thumbnail);
        if (content is null) Error(peer, packet, "image_missing", "Изображение недоступно.");
        else Send(peer, Packet.Create(PacketKind.Image, new ImageResponse(request.AttachmentId,
            content.MediaType, Convert.ToBase64String(content.Bytes)), packet.Id));
        return ValueTask.CompletedTask;
    }

    private async ValueTask PublishAsync(IChatPeer peer, Packet packet, ChatMessage message)
    {
        _messageSequence = message.Sequence;
        Broadcast(new ChatEvent(++_eventSequence, "message_created", message.SentAtUtc, null, null, ToInfo(message)));
        await ReplyAsync(peer, packet, PacketKind.Acknowledged);
    }

    private async ValueTask HistoryAsync(IChatPeer peer, Packet packet)
    {
        var request = packet.ReadPayload<HistoryRequest>();
        if (request.PageSize is < 1 or > ProtocolLimits.MaxHistoryPageSize || request.BeforeMessageSequence is <= 0)
        {
            Error(peer, packet, "invalid_page", "Некорректный диапазон истории.");
            return;
        }
        var rows = await _repository.GetRecentAsync(request.PageSize + 1, CancellationToken.None, request.BeforeMessageSequence);
        var page = new HistoryResponse(rows.TakeLast(request.PageSize).Select(ToInfo).ToArray(), rows.Count > request.PageSize);
        Send(peer, Packet.Create(PacketKind.History, page, packet.Id));
    }

    private ValueTask EditAsync(IChatPeer peer, Packet packet)
    {
        var request = packet.ReadPayload<EditMessageRequest>();
        if (string.IsNullOrWhiteSpace(request.Text) || request.Text.Length > ProtocolLimits.MaxTextLength)
        {
            Error(peer, packet, "invalid_text", "Сообщение должно содержать от 1 до 4000 символов.");
            return ValueTask.CompletedTask;
        }
        return ChangeAsync(peer, packet, request.MessageId, request.Text);
    }

    private ValueTask DeleteAsync(IChatPeer peer, Packet packet) =>
        ChangeAsync(peer, packet, packet.ReadPayload<DeleteMessageRequest>().MessageId, null);

    private async ValueTask ChangeAsync(IChatPeer peer, Packet packet, Guid id, string? replacement)
    {
        var changed = await _repository.ChangeAsync(id, peer.SessionId, replacement, CancellationToken.None);
        if (changed is null)
        {
            Error(peer, packet, "change_denied", "Можно менять только свои неудалённые сообщения текущего подключения.");
            return;
        }
        string kind = changed.IsDeleted ? "message_deleted" : "message_edited";
        Broadcast(new ChatEvent(++_eventSequence, kind, _clock.GetUtcNow(), null, null, ToInfo(changed)));
        await ReplyAsync(peer, packet, PacketKind.Acknowledged);
    }

    private ValueTask LeaveAsync(IChatPeer peer, Packet packet)
    {
        packet.ReadPayload<EmptyPayload>();
        Disconnected(peer);
        Send(peer, Packet.Create(PacketKind.Acknowledged, new EmptyPayload(), packet.Id));
        peer.Complete();
        return ValueTask.CompletedTask;
    }

    internal void Disconnected(IChatPeer peer)
    {
        if (!_users.Remove(peer.SessionId)) return;
        Broadcast(new ChatEvent(++_eventSequence, "user_left", _clock.GetUtcNow(), User(peer), Users(), null));
    }

    internal void Stop(IEnumerable<IChatPeer> peers)
    {
        foreach (var peer in peers)
        {
            Send(peer, Packet.Create(PacketKind.ServerStopping, new EmptyPayload()));
            peer.Complete();
        }
        _users.Clear();
    }

    internal static void Error(IChatPeer peer, Packet request, string code, string message) =>
        Send(peer, Packet.Create(PacketKind.Error, new ErrorResponse(code, message), request.Id));

    private static ValueTask ReplyAsync(IChatPeer peer, Packet request, PacketKind kind)
    {
        Send(peer, Packet.Create(kind, new EmptyPayload(), request.Id));
        return ValueTask.CompletedTask;
    }

    private void Broadcast(ChatEvent chatEvent, Guid? excluded = null)
    {
        var packet = Packet.Create(PacketKind.ChatEvent, chatEvent);
        foreach (var peer in _users.Values)
            if (peer.SessionId != excluded) Send(peer, packet);
    }

    private static void Send(IChatPeer peer, Packet packet)
    {
        if (!peer.TrySend(packet)) peer.Abort();
    }

    private UserInfo[] Users() => _users.Values.Select(User).OrderBy(user => user.UserName, StringComparer.OrdinalIgnoreCase).ToArray();
    private static UserInfo User(IChatPeer peer) => new(peer.SessionId, peer.UserName!);
    private static MessageInfo ToInfo(ChatMessage message) => new(message.Id, message.Sequence,
        message.AuthorSessionId, message.AuthorName, message.SentAtUtc, message.Text, message.IsEdited, message.IsDeleted,
        message.Attachment is { } image ? new AttachmentInfo(image.Id, image.FileName, image.MediaType, image.SizeBytes) : null);
}

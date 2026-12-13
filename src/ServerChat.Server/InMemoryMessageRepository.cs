using ServerChat.Core;

namespace ServerChat.Server;

/// <summary>Temporary storage, accessed only by the serialized room command loop.</summary>
public sealed class InMemoryMessageRepository : IMessageRepository, IImageRepository
{
    private readonly List<ChatMessage> _messages = new();
    private const int Capacity = 1000;
    private readonly Dictionary<Guid, ImageData> _images = new();

    public void AddImage(ChatMessage message, ImageData data)
    {
        _images.Add(message.Attachment!.Id, data);
        Append(message);
    }

    public ImageContent? GetImage(Guid id, bool thumbnail)
    {
        if (!_images.TryGetValue(id, out var data)) return null;
        var image = _messages.First(m => m.Attachment?.Id == id).Attachment!;
        return thumbnail ? new("image/png", data.Thumbnail) : new(image.MediaType, data.Original);
    }

    private void Append(ChatMessage message)
    {
        _messages.Add(message);
        if (_messages.Count <= Capacity) return;
        if (_messages[0].Attachment is { } old) _images.Remove(old.Id);
        _messages.RemoveAt(0);
    }

    public ValueTask AddAsync(ChatMessage message, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Append(message);
        return ValueTask.CompletedTask;
    }

    public ValueTask<IReadOnlyList<ChatMessage>> GetRecentAsync(int count, CancellationToken cancellationToken, long? before = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<IReadOnlyList<ChatMessage>>(_messages
            .Where(m => before is null || m.Sequence < before).TakeLast(count).ToArray());
    }

    public ValueTask<ChatMessage?> ChangeAsync(Guid id, Guid session, string? replacement, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int index = _messages.FindIndex(m => m.Id == id && m.AuthorSessionId == session && !m.IsDeleted);
        if (index < 0) return ValueTask.FromResult<ChatMessage?>(null);
        var changed = _messages[index] with
        {
            Text = replacement ?? "", IsDeleted = replacement is null, IsEdited = replacement is not null
        };
        if (replacement is null && changed.Attachment is { } old)
        {
            _images.Remove(old.Id);
            changed = changed with { Attachment = null };
        }
        _messages[index] = changed;
        return ValueTask.FromResult<ChatMessage?>(changed);
    }
}

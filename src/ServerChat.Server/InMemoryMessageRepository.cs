using ServerChat.Core;

namespace ServerChat.Server;

/// <summary>Temporary storage, accessed only by the serialized room command loop.</summary>
public sealed class InMemoryMessageRepository : IMessageRepository
{
    private readonly List<ChatMessage> _messages = new();
    private const int Capacity = 1000;

    public ValueTask AddAsync(ChatMessage message, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _messages.Add(message);
        if (_messages.Count > Capacity) _messages.RemoveAt(0);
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
        _messages[index] = changed;
        return ValueTask.FromResult<ChatMessage?>(changed);
    }
}

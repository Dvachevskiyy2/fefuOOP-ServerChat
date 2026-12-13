namespace ServerChat.Core;

public sealed record ChatMessage(
    Guid Id, long Sequence, Guid AuthorSessionId, string AuthorName,
    DateTimeOffset SentAtUtc, string Text, bool IsEdited = false, bool IsDeleted = false,
    ImageMetadata? Attachment = null);

public sealed record ImageMetadata(Guid Id, string FileName, string MediaType, int SizeBytes);
public sealed record ImageData(byte[] Original, byte[] Thumbnail);
public sealed record ImageContent(string MediaType, byte[] Bytes);

public interface IImageRepository
{
    void AddImage(ChatMessage message, ImageData data);
    ImageContent? GetImage(Guid id, bool thumbnail);
}

public interface IMessageRepository
{
    ValueTask AddAsync(ChatMessage message, CancellationToken cancellationToken);
    ValueTask<IReadOnlyList<ChatMessage>> GetRecentAsync(int count, CancellationToken cancellationToken, long? before = null);
    // Null replacement removes the content permanently. Only the original session can change it.
    ValueTask<ChatMessage?> ChangeAsync(Guid id, Guid session, string? replacement, CancellationToken cancellationToken);
}

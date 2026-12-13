namespace ServerChat.Protocol;

// Request and response DTOs carry data only. Business rules belong to handlers.
public sealed record JoinRequest(string UserName);
public sealed record SendMessageRequest(string Text);
public sealed record EditMessageRequest(Guid MessageId, string Text);
public sealed record DeleteMessageRequest(Guid MessageId);
public sealed record HistoryRequest(long? BeforeMessageSequence, int PageSize);
public sealed record UploadImageRequest(string FileName, string ContentBase64, string Caption);
public sealed record GetImageRequest(Guid AttachmentId, bool Thumbnail = false);
public sealed record ImageResponse(Guid AttachmentId, string MediaType, string ContentBase64);
public sealed record ErrorResponse(string Code, string Message);
public sealed record EmptyPayload;

public sealed record UserInfo(Guid SessionId, string UserName);
public sealed record AttachmentInfo(Guid Id, string FileName, string MediaType, int SizeBytes);
public sealed record MessageInfo(
    Guid Id, long Sequence, Guid AuthorSessionId, string AuthorName,
    DateTimeOffset SentAtUtc, string Text, bool IsEdited, bool IsDeleted,
    AttachmentInfo? Attachment);
public sealed record HistoryResponse(MessageInfo[] Messages, bool HasMore);
public sealed record JoinedResponse(
    Guid SessionId, long LastEventSequence, UserInfo[] Users, HistoryResponse History);

// The sequence orders membership and message events together.
public sealed record ChatEvent(
    long Sequence, string EventType, DateTimeOffset OccurredAtUtc,
    UserInfo? User, UserInfo[]? Users, MessageInfo? Message);

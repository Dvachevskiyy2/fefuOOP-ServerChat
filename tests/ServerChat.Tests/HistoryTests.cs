using System.Net;
using ServerChat.Client;
using ServerChat.Core;
using ServerChat.Protocol;
using ServerChat.Server;
using SkiaSharp;

namespace ServerChat.Tests;

public sealed class HistoryTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.db");

    private static ChatServer Start(IMessageRepository repository)
    {
        var server = new ChatServer(new ServerOptions { Address = IPAddress.Loopback, Port = 0 }, repository);
        server.Start();
        return server;
    }

    private static Task<ChatClient> Connect(ChatServer server, string name) =>
        ChatClient.ConnectAsync(IPAddress.Loopback, server.EndPoint.Port, name);

    [Fact]
    public async Task ChangesReachOtherClientsAndSurviveRestartWithoutRestoringOwnership()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Guid editedId;
        using (var store = new SqliteMessageRepository(_path))
        {
            await using var server = Start(store);
            await using var author = await Connect(server, "Автор");
            await using var other = await Connect(server, "Читатель");
            await using var events = other.ReadEventsAsync(timeout.Token).GetAsyncEnumerator();
            async Task<MessageInfo> Next(string kind)
            {
                Assert.True(await events.MoveNextAsync());
                Assert.Equal(kind, events.Current.EventType);
                return Assert.IsType<MessageInfo>(events.Current.Message);
            }

            await author.SendMessageAsync("Исходный текст");
            editedId = (await Next("message_created")).Id;
            await Assert.ThrowsAsync<ChatRequestException>(() => other.EditMessageAsync(editedId, "Чужая правка"));
            await Assert.ThrowsAsync<ChatRequestException>(() => other.DeleteMessageAsync(editedId));
            await Assert.ThrowsAsync<ChatRequestException>(() => author.EditMessageAsync(editedId, "  "));
            await author.EditMessageAsync(editedId, "Исправлено ' 🌍");
            var changed = await Next("message_edited");
            Assert.Equal(editedId, changed.Id);
            Assert.Equal("Исправлено ' 🌍", changed.Text);
            await author.SendMessageAsync("Удалить");
            var second = await Next("message_created");
            await author.DeleteMessageAsync(second.Id);
            var deleted = await Next("message_deleted");
            Assert.True(deleted.IsDeleted);
            Assert.Empty(deleted.Text);
            await Assert.ThrowsAsync<ChatRequestException>(() => author.EditMessageAsync(second.Id, "Возврат"));
        }

        using var reopened = new SqliteMessageRepository(_path);
        await using var restarted = Start(reopened);
        await using var again = await Connect(restarted, "Автор");
        var history = again.Snapshot.History.Messages;
        Assert.Equal(2, history.Length);
        Assert.True(history[0].IsEdited);
        Assert.Equal("Исправлено ' 🌍", history[0].Text);
        Assert.True(history[1].IsDeleted);
        Assert.Empty(history[1].Text);
        await Assert.ThrowsAsync<ChatRequestException>(() => again.EditMessageAsync(editedId, "Старая сессия"));
        await Assert.ThrowsAsync<ChatRequestException>(() => again.DeleteMessageAsync(editedId));
        await again.SendMessageAsync("После перезапуска");
        Assert.Equal(3, (await again.GetHistoryAsync(null)).Messages.Last().Sequence);
    }

    [Fact]
    public async Task HistoryPagesHaveStableBoundariesDuringNewWrites()
    {
        using var store = new SqliteMessageRepository(_path);
        for (int i = 1; i <= 105; i++)
            await store.AddAsync(new ChatMessage(Guid.NewGuid(), i, Guid.NewGuid(), "Автор",
                DateTimeOffset.UtcNow, $"Сообщение {i}"), CancellationToken.None);
        await using var server = Start(store);
        await using var reader = await Connect(server, "Читатель");
        var latest = reader.Snapshot.History;
        Assert.True(latest.HasMore);
        Assert.Equal(100, latest.Messages.Length);
        await reader.SendMessageAsync("Новое");
        var earlier = await reader.GetHistoryAsync(latest.Messages[0].Sequence);
        Assert.False(earlier.HasMore);
        Assert.Equal(Enumerable.Range(1, 105).Select(i => (long)i),
            earlier.Messages.Concat(latest.Messages).Select(m => m.Sequence));
    }

    [Theory]
    [InlineData("photo.png", SKEncodedImageFormat.Png)]
    [InlineData("photo.JPG", SKEncodedImageFormat.Jpeg)]
    [InlineData("photo.jpeg", SKEncodedImageFormat.Jpeg)]
    public async Task OriginalAndPreviewSurviveRestart(string name, SKEncodedImageFormat format)
    {
        using var bitmap = new SKBitmap(800, 400);
        bitmap.Erase(SKColors.Coral);
        using var encoded = bitmap.Encode(format, 90);
        var original = encoded.ToArray();
        Guid id;
        using (var store = new SqliteMessageRepository(_path))
        {
            await using var server = Start(store);
            await using var sender = await Connect(server, "Автор");
            await using var reader = await Connect(server, "Друг");
            await using var events = reader.ReadEventsAsync().GetAsyncEnumerator();
            await sender.UploadImageAsync(name, original, "Фото");
            Assert.True(await events.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
            var message = events.Current.Message!;
            id = message.Attachment!.Id;
            Assert.Equal(name, message.Attachment.FileName);
            using var preview = SKBitmap.Decode(await reader.GetImageAsync(id, true));
            Assert.Equal((560, 280), (preview.Width, preview.Height));
            await sender.EditMessageAsync(message.Id, "Новая подпись");
            Assert.Equal(original, await reader.GetImageAsync(id, false));
        }
        using var reopened = new SqliteMessageRepository(_path);
        await using var restarted = Start(reopened);
        await using var again = await Connect(restarted, "Друг");
        var saved = Assert.Single(again.Snapshot.History.Messages);
        Assert.Equal("Новая подпись", saved.Text);
        Assert.Equal(id, saved.Attachment!.Id);
        Assert.Equal(original, await again.GetImageAsync(id, false));
        Assert.NotEmpty(await again.GetImageAsync(id, true));
    }

    [Fact]
    public async Task MaximumUploadAndDeletionApplyToBothVersions()
    {
        using var store = new SqliteMessageRepository(_path);
        await using var server = Start(store);
        await using var sender = await Connect(server, "Автор");
        using var bitmap = new SKBitmap(8, 8);
        bitmap.Erase(SKColors.Blue);
        using var encoded = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        byte[] bytes = encoded.ToArray();
        await Assert.ThrowsAsync<ChatRequestException>(() => sender.UploadImageAsync("bad.jpg", bytes, ""));
        await Assert.ThrowsAsync<ChatRequestException>(() => sender.UploadImageAsync("bad.png", [1, 2, 3], ""));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await sender.UploadImageAsync("large.png", new byte[ProtocolLimits.MaxImageBytes + 1], ""));
        int length = bytes.Length;
        Array.Resize(ref bytes, ProtocolLimits.MaxImageBytes);
        Array.Fill(bytes, (byte)0xFB, length, bytes.Length - length);
        await sender.UploadImageAsync("max.png", bytes, "");
        var message = Assert.Single((await sender.GetHistoryAsync(null)).Messages);
        var id = message.Attachment!.Id;
        Assert.Equal(bytes, await sender.GetImageAsync(id, false));
        await sender.DeleteMessageAsync(message.Id);
        Assert.Null(Assert.Single((await sender.GetHistoryAsync(null)).Messages).Attachment);
        await Assert.ThrowsAsync<ChatRequestException>(() => sender.GetImageAsync(id, false));
        await Assert.ThrowsAsync<ChatRequestException>(() => sender.GetImageAsync(id, true));
    }

    public void Dispose() => File.Delete(_path);
}

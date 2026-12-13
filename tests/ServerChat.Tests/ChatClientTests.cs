using System.Net;
using System.Net.Sockets;
using ServerChat.Client;
using ServerChat.Protocol;
using ServerChat.Server;

namespace ServerChat.Tests;

public sealed class ChatClientTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);

    private static ChatServer StartServer()
    {
        var server = new ChatServer(new ServerOptions { Address = IPAddress.Loopback, Port = 0 },
            new InMemoryMessageRepository());
        server.Start();
        return server;
    }

    private static Task<ChatClient> Connect(ChatServer server, string name) =>
        ChatClient.ConnectAsync(IPAddress.Loopback, server.EndPoint.Port, name).WaitAsync(Limit);

    [Fact]
    public async Task LoginEventsHistoryAndReconnectionUseDistinctSessions()
    {
        await using var server = StartServer();
        await using var alice = await Connect(server, "Алиса");
        await using var events = alice.ReadEventsAsync().GetAsyncEnumerator();
        await using var bob = await Connect(server, "Боб");
        Assert.True(await events.MoveNextAsync().AsTask().WaitAsync(Limit));
        Assert.Equal("user_joined", events.Current.EventType);
        Assert.Equal(2, bob.Snapshot.Users.Length);
        await bob.SendMessageAsync("Привет! 🌎").WaitAsync(Limit);
        Assert.True(await events.MoveNextAsync().AsTask().WaitAsync(Limit));
        var message = events.Current.Message!;
        Assert.Equal("Привет! 🌎", message.Text);
        Assert.Equal(bob.Snapshot.SessionId, message.AuthorSessionId);
        await Task.WhenAll(bob.DisconnectAsync(), bob.DisconnectAsync()).WaitAsync(Limit);
        Assert.Equal(DisconnectReason.Local, await bob.Completion);
        Assert.True(await events.MoveNextAsync().AsTask().WaitAsync(Limit));
        Assert.Equal("user_left", events.Current.EventType);
        await using var again = await Connect(server, "Боб");
        Assert.NotEqual(bob.Snapshot.SessionId, again.Snapshot.SessionId);
        Assert.Equal(message, Assert.Single(again.Snapshot.History.Messages));
    }

    [Fact]
    public async Task DuplicateNameReturnsServerErrorAndOriginalSessionStillWorks()
    {
        await using var server = StartServer();
        await using var first = await Connect(server, "Тест");
        var error = await Assert.ThrowsAsync<ChatRequestException>(() => Connect(server, " тест "));
        Assert.Equal("name_in_use", error.Code);
        await first.SendMessageAsync("Проверка").WaitAsync(Limit);
    }

    [Fact]
    public async Task ServerShutdownCompletesEventStreamAndReportsReason()
    {
        await using var server = StartServer();
        await using var client = await Connect(server, "Тест");
        await server.StopAsync().WaitAsync(Limit);
        Assert.Equal(DisconnectReason.ServerStopping, await client.Completion.WaitAsync(Limit));
        Assert.False(client.IsConnected);
        await using var events = client.ReadEventsAsync().GetAsyncEnumerator();
        Assert.False(await events.MoveNextAsync().AsTask().WaitAsync(Limit));
    }

    [Fact]
    public async Task CancelledLoginClosesSocketWhileWaitingForSnapshot()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(Limit);
        using var cancel = new CancellationTokenSource();
        var login = ChatClient.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port,
            "Тест", cancel.Token);
        using var peer = await listener.AcceptTcpClientAsync(timeout.Token);
        Assert.Equal(PacketKind.Join, (await PacketStream.ReadAsync(peer.GetStream(), timeout.Token))!.Kind);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => login.WaitAsync(Limit));
        Assert.Null(await PacketStream.ReadAsync(peer.GetStream(), timeout.Token));
    }

    [Fact]
    public async Task UnavailableServerFailsWithoutHanging()
    {
        using var reserved = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        reserved.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)reserved.LocalEndPoint!).Port;
        await Assert.ThrowsAsync<SocketException>(() =>
            ChatClient.ConnectAsync(IPAddress.Loopback, port, "Тест").WaitAsync(Limit));
    }

    [Fact]
    public async Task OutOfOrderRepliesHeartbeatAndLostConnectionAreHandledIndependently()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(Limit);
        var token = timeout.Token;
        var login = ChatClient.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port,
            "Тест", token);
        using var peer = await listener.AcceptTcpClientAsync(token);
        var stream = peer.GetStream();
        var join = await PacketStream.ReadAsync(stream, token);
        var snapshot = new JoinedResponse(Guid.NewGuid(), 0, [], new HistoryResponse([], false));
        await PacketStream.WriteAsync(stream, Packet.Create(PacketKind.Joined, snapshot, join!.Id), token);
        await using var client = await login;
        var first = client.SendMessageAsync("Первое");
        var second = client.SendMessageAsync("Второе");
        var requests = new Dictionary<string, Guid>();
        for (int i = 0; i < 2; i++)
        {
            var request = await PacketStream.ReadAsync(stream, token);
            requests.Add(request!.ReadPayload<SendMessageRequest>().Text, request.Id);
        }
        var ping = Packet.Create(PacketKind.Ping, new EmptyPayload());
        await PacketStream.WriteAsync(stream, ping, token);
        var pong = await PacketStream.ReadAsync(stream, token);
        Assert.Equal(PacketKind.Pong, pong!.Kind);
        Assert.Equal(ping.Id, pong.Id);
        await PacketStream.WriteAsync(stream, Packet.Create(PacketKind.Error,
            new ErrorResponse("denied", "Ошибка"), requests["Второе"]), token);
        var error = await Assert.ThrowsAsync<ChatRequestException>(() => second.WaitAsync(token));
        Assert.Equal("denied", error.Code);
        Assert.False(first.IsCompleted);
        await PacketStream.WriteAsync(stream, Packet.Create(PacketKind.Acknowledged,
            new EmptyPayload(), requests["Первое"]), token);
        await first.WaitAsync(token);
        var pending = client.SendMessageAsync("Третье");
        Assert.NotNull(await PacketStream.ReadAsync(stream, token));
        peer.Dispose();
        await Assert.ThrowsAsync<IOException>(() => pending.WaitAsync(token));
        Assert.Equal(DisconnectReason.ConnectionLost, await client.Completion.WaitAsync(token));
    }
}

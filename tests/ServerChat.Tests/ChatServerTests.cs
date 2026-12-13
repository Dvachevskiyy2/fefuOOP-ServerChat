using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using ServerChat.Core;
using ServerChat.Protocol;
using ServerChat.Server;

namespace ServerChat.Tests;

public sealed class ChatServerTests
{
    [Fact]
    public async Task BroadcastIncludesAuthorServerTimeAndOrderedMembership()
    {
        await using var server = StartServer();
        using var alice = await Peer.ConnectAsync(server);
        using var bob = await Peer.ConnectAsync(server);
        var joinedAlice = await alice.JoinAsync("Алиса");
        var joinedBob = await bob.JoinAsync("Боб");
        var membership = (await alice.NextAsync()).ReadPayload<ChatEvent>();
        Assert.Equal("user_joined", membership.EventType);
        Assert.Equal(2, membership.Users!.Length);
        Assert.Equal(joinedBob.LastEventSequence, membership.Sequence);

        DateTimeOffset before = DateTimeOffset.UtcNow;
        Packet request = Packet.Create(PacketKind.SendMessage, new SendMessageRequest("Привет, Боб!"));
        await alice.SendAsync(request);
        var receivedAlice = (await alice.NextAsync()).ReadPayload<ChatEvent>();
        var receivedBob = (await bob.NextAsync()).ReadPayload<ChatEvent>();
        Assert.Equal(receivedAlice, receivedBob);
        Assert.Equal("message_created", receivedBob.EventType);
        Assert.True(receivedBob.Sequence > membership.Sequence);
        Assert.Equal(joinedAlice.SessionId, receivedBob.Message!.AuthorSessionId);
        Assert.Equal("Алиса", receivedBob.Message.AuthorName);
        Assert.Equal("Привет, Боб!", receivedBob.Message.Text);
        Assert.InRange(receivedBob.Message.SentAtUtc, before, DateTimeOffset.UtcNow);
        var acknowledgement = await alice.NextAsync();
        Assert.Equal(PacketKind.Acknowledged, acknowledgement.Kind);
        Assert.Equal(request.Id, acknowledgement.Id);
    }

    [Fact]
    public async Task ConcurrentDuplicateNamesAllowExactlyOneJoin()
    {
        await using var server = StartServer();
        using var first = await Peer.ConnectAsync(server);
        using var second = await Peer.ConnectAsync(server);
        await Task.WhenAll(
            first.SendAsync(Packet.Create(PacketKind.Join, new JoinRequest("  User  "))),
            second.SendAsync(Packet.Create(PacketKind.Join, new JoinRequest("USER"))));
        Packet[] results = await Task.WhenAll(first.NextAsync(), second.NextAsync());
        Assert.Single(results, packet => packet.Kind == PacketKind.Joined);
        Assert.Equal("name_in_use", Assert.Single(results, packet => packet.Kind == PacketKind.Error)
            .ReadPayload<ErrorResponse>().Code);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("123456789012345678901234567890123")]
    [InlineData("Пользователь\nДва")]
    public async Task InvalidNameCanBeCorrectedWithoutReconnecting(string name)
    {
        await using var server = StartServer();
        using var peer = await Peer.ConnectAsync(server);
        await peer.SendAsync(Packet.Create(PacketKind.Join, new JoinRequest(name)));
        Assert.Equal("invalid_name", (await peer.NextAsync()).ReadPayload<ErrorResponse>().Code);
        Assert.Equal("Корректное имя", (await peer.JoinAsync("Корректное имя")).Users[0].UserName);
    }

    [Fact]
    public async Task CommandsRequireJoinAndPayloadValidationDoesNotCrashServer()
    {
        await using var server = StartServer();
        using var peer = await Peer.ConnectAsync(server);
        await peer.SendAsync(Packet.Create(PacketKind.SendMessage, new SendMessageRequest("До входа")));
        Assert.Equal("not_joined", (await peer.NextAsync()).ReadPayload<ErrorResponse>().Code);
        await peer.JoinAsync("Тест");
        await peer.SendAsync(Packet.Create(PacketKind.SendMessage, new { text = 42 }));
        Assert.Equal("invalid_payload", (await peer.NextAsync()).ReadPayload<ErrorResponse>().Code);
        await peer.SendAsync(Packet.Create(PacketKind.GetImage, new GetImageRequest(Guid.NewGuid())));
        Assert.Equal("unsupported_command", (await peer.NextAsync()).ReadPayload<ErrorResponse>().Code);
        var ping = Packet.Create(PacketKind.Ping, new EmptyPayload());
        await peer.SendAsync(ping);
        Assert.Equal(ping.Id, (await peer.NextAsync()).Id);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" \t\r\n")]
    public async Task EmptyMessagesAreRejected(string text)
    {
        await using var server = StartServer();
        using var peer = await Peer.ConnectAsync(server);
        await peer.JoinAsync("Тест");
        await peer.SendAsync(Packet.Create(PacketKind.SendMessage, new SendMessageRequest(text)));
        Assert.Equal("invalid_text", (await peer.NextAsync()).ReadPayload<ErrorResponse>().Code);
    }

    [Fact]
    public async Task OversizedTextIsRejectedAndMaximumTextIsDelivered()
    {
        await using var server = StartServer();
        using var peer = await Peer.ConnectAsync(server);
        await peer.JoinAsync("Тест");
        await peer.SendAsync(Packet.Create(PacketKind.SendMessage,
            new SendMessageRequest(new string('x', ProtocolLimits.MaxTextLength + 1))));
        Assert.Equal("invalid_text", (await peer.NextAsync()).ReadPayload<ErrorResponse>().Code);
        await peer.SendAsync(Packet.Create(PacketKind.SendMessage,
            new SendMessageRequest(new string('я', ProtocolLimits.MaxTextLength))));
        Assert.Equal(ProtocolLimits.MaxTextLength, (await peer.NextAsync()).ReadPayload<ChatEvent>().Message!.Text.Length);
    }

    [Fact]
    public async Task AbruptDisconnectReleasesNameAndNotifiesOthersOnce()
    {
        await using var server = StartServer();
        using var alice = await Peer.ConnectAsync(server);
        await alice.JoinAsync("Алиса");
        using var bob = await Peer.ConnectAsync(server);
        var previousBob = await bob.JoinAsync("Боб");
        Assert.Equal("user_joined", (await alice.NextAsync()).ReadPayload<ChatEvent>().EventType);
        bob.Dispose();
        var left = (await alice.NextAsync()).ReadPayload<ChatEvent>();
        Assert.Equal("user_left", left.EventType);
        Assert.Single(left.Users!);

        using var newBob = await Peer.ConnectAsync(server);
        var rejoined = await newBob.JoinAsync("Боб");
        Assert.NotEqual(previousBob.SessionId, rejoined.SessionId);
        Assert.Equal("user_joined", (await alice.NextAsync()).ReadPayload<ChatEvent>().EventType);
        await newBob.SendAsync(Packet.Create(PacketKind.Leave, new EmptyPayload()));
        Assert.Equal(PacketKind.Acknowledged, (await newBob.NextAsync()).Kind);
        Assert.Equal("user_left", (await alice.NextAsync()).ReadPayload<ChatEvent>().EventType);
        await alice.SendAsync(Packet.Create(PacketKind.SendMessage, new SendMessageRequest("Ещё работаем")));
        Assert.Equal("message_created", (await alice.NextAsync()).ReadPayload<ChatEvent>().EventType);
    }

    [Fact]
    public async Task MalformedClientDoesNotDisconnectOtherParticipants()
    {
        await using var server = StartServer();
        using var alice = await Peer.ConnectAsync(server);
        using var broken = await Peer.ConnectAsync(server);
        await alice.JoinAsync("Алиса");
        await broken.JoinAsync("Повреждённый");
        await alice.NextAsync();
        byte[] badHeader = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(badHeader, -1);
        await broken.Stream.WriteAsync(badHeader);
        Assert.Equal("user_left", (await alice.NextAsync()).ReadPayload<ChatEvent>().EventType);
        await alice.SendAsync(Packet.Create(PacketKind.SendMessage, new SendMessageRequest("Сервер жив")));
        Assert.Equal("Сервер жив", (await alice.NextAsync()).ReadPayload<ChatEvent>().Message!.Text);
    }

    [Fact]
    public async Task StorageFailureProducesErrorWithoutPublishingOrAcknowledgingMessage()
    {
        await using var server = StartServer(repository: new FailOnceRepository());
        using var peer = await Peer.ConnectAsync(server);
        await peer.JoinAsync("Автор");
        await peer.SendAsync(Packet.Create(PacketKind.SendMessage, new SendMessageRequest("Не сохранено")));
        Assert.Equal("server_error", (await peer.NextAsync()).ReadPayload<ErrorResponse>().Code);
        await peer.SendAsync(Packet.Create(PacketKind.SendMessage, new SendMessageRequest("Сохранено")));
        var chatEvent = (await peer.NextAsync()).ReadPayload<ChatEvent>();
        Assert.Equal("Сохранено", chatEvent.Message!.Text);
        Assert.Equal(1, chatEvent.Message.Sequence);
        Assert.Equal(PacketKind.Acknowledged, (await peer.NextAsync()).Kind);
    }

    [Fact]
    public async Task JoinSnapshotIncludesPreviouslyAcceptedMessages()
    {
        await using var server = StartServer();
        using var first = await Peer.ConnectAsync(server);
        await first.JoinAsync("Первый");
        await first.SendAsync(Packet.Create(PacketKind.SendMessage, new SendMessageRequest("История")));
        var original = (await first.NextAsync()).ReadPayload<ChatEvent>();
        await first.NextAsync();
        using var second = await Peer.ConnectAsync(server);
        var joined = await second.JoinAsync("Второй");
        Assert.Equal(original.Message, Assert.Single(joined.History.Messages));
        Assert.True(joined.LastEventSequence > original.Sequence);
    }

    [Fact]
    public async Task ShutdownNotifiesClientsAndReleasesListeningPort()
    {
        await using var server = StartServer();
        using var peer = await Peer.ConnectAsync(server);
        await peer.JoinAsync("Тест");
        int port = server.EndPoint.Port;
        await server.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(PacketKind.ServerStopping, (await peer.NextAsync()).Kind);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.Null(await PacketStream.ReadAsync(peer.Stream, cancellation.Token));
        var replacement = new TcpListener(IPAddress.Loopback, port);
        try { replacement.Start(); }
        finally { replacement.Stop(); }
        await server.StopAsync(); // Repeated stop is harmless.
    }

    [Fact]
    public async Task UnjoinedAndSilentConnectionsTimeOut()
    {
        var options = new ServerOptions
        {
            Address = IPAddress.Loopback, Port = 0,
            JoinTimeout = TimeSpan.FromMilliseconds(500),
            HeartbeatInterval = TimeSpan.FromMilliseconds(25),
            IdleTimeout = TimeSpan.FromMilliseconds(750)
        };
        await using var server = StartServer(options);
        using var unjoined = await Peer.ConnectAsync(server);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.Null(await PacketStream.ReadAsync(unjoined.Stream, cancellation.Token));

        using var silent = await Peer.ConnectAsync(server);
        await silent.JoinAsync("Молчун");
        Packet? packet;
        do { packet = await PacketStream.ReadAsync(silent.Stream, cancellation.Token); }
        while (packet is not null); // Intentionally do not answer heartbeats.
    }

    [Fact]
    public async Task SimultaneousSendersProduceTheSameMessageOrderForEveryClient()
    {
        await using var server = StartServer();
        var peers = new List<Peer>();
        try
        {
            for (int index = 0; index < 10; index++)
            {
                Peer peer = await Peer.ConnectAsync(server);
                peers.Add(peer);
                await peer.JoinAsync($"Участник {index}");
            }
            await Task.WhenAll(peers.Select(async (peer, index) =>
            {
                for (int number = 0; number < 2; number++)
                    await peer.SendAsync(Packet.Create(PacketKind.SendMessage, new SendMessageRequest($"{index}:{number}")));
            }));
            long[][] sequences = await Task.WhenAll(peers.Select(async peer =>
            {
                var received = new List<long>();
                while (received.Count < 20)
                {
                    Packet packet = await peer.NextAsync();
                    if (packet.Kind == PacketKind.ChatEvent && packet.ReadPayload<ChatEvent>() is { Message: not null } chatEvent)
                        received.Add(chatEvent.Sequence);
                }
                return received.ToArray();
            }));
            Assert.Equal(20, sequences[0].Distinct().Count());
            Assert.True(sequences[0].SequenceEqual(sequences[0].Order()));
            foreach (long[] sequence in sequences) Assert.Equal(sequences[0], sequence);
        }
        finally
        {
            foreach (Peer peer in peers) peer.Dispose();
        }
    }

    private static ChatServer StartServer(ServerOptions? options = null, IMessageRepository? repository = null)
    {
        var server = new ChatServer(options ?? new ServerOptions { Address = IPAddress.Loopback, Port = 0 },
            repository ?? new InMemoryMessageRepository());
        server.Start();
        return server;
    }

    private sealed class FailOnceRepository : IMessageRepository
    {
        private readonly InMemoryMessageRepository _inner = new();
        private bool _failed;
        public ValueTask AddAsync(ChatMessage message, CancellationToken cancellationToken)
        {
            if (!_failed)
            {
                _failed = true;
                throw new IOException("Имитируем отказ хранилища.");
            }
            return _inner.AddAsync(message, cancellationToken);
        }
        public ValueTask<IReadOnlyList<ChatMessage>> GetRecentAsync(int count, CancellationToken cancellationToken, long? before = null) =>
            _inner.GetRecentAsync(count, cancellationToken, before);
        public ValueTask<ChatMessage?> ChangeAsync(Guid id, Guid session, string? replacement, CancellationToken token) =>
            _inner.ChangeAsync(id, session, replacement, token);
    }

    private sealed class Peer : IDisposable
    {
        private readonly TcpClient _client = new();
        public NetworkStream Stream => _client.GetStream();

        public static async Task<Peer> ConnectAsync(ChatServer server)
        {
            var peer = new Peer();
            await peer._client.ConnectAsync(server.EndPoint.Address, server.EndPoint.Port);
            return peer;
        }

        public async Task SendAsync(Packet packet)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await PacketStream.WriteAsync(Stream, packet, timeout.Token);
        }

        public async Task<Packet> NextAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (true)
            {
                Packet packet = await PacketStream.ReadAsync(Stream, timeout.Token)
                    ?? throw new EndOfStreamException("Неожиданное отключение тестового клиента.");
                if (packet.Kind != PacketKind.Ping) return packet;
                await PacketStream.WriteAsync(Stream,
                    Packet.Create(PacketKind.Pong, new EmptyPayload(), packet.Id), timeout.Token);
            }
        }

        public async Task<JoinedResponse> JoinAsync(string name)
        {
            await SendAsync(Packet.Create(PacketKind.Join, new JoinRequest(name)));
            var packet = await NextAsync();
            Assert.Equal(PacketKind.Joined, packet.Kind);
            return packet.ReadPayload<JoinedResponse>();
        }

        public void Dispose() => _client.Dispose();
    }
}

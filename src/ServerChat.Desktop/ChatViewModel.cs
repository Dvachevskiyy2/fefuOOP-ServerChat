using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using ServerChat.Client;
using ServerChat.Protocol;

namespace ServerChat.Desktop;

public sealed record ChatLine(string Author, string Time, string Text, bool IsMine, bool IsSystem);

public sealed class ChatViewModel : INotifyPropertyChanged
{
    private ChatClient? _client;
    private CancellationTokenSource? _attempt;
    private Task _session = Task.CompletedTask;
    private string _status = "Введите имя и подключитесь к серверу";
    private string _draft = "";
    private bool _sending;
    private bool _closing;

    public event PropertyChangedEventHandler? PropertyChanged;
    public ObservableCollection<ChatLine> Lines { get; } = new();
    public ObservableCollection<string> Users { get; } = new();
    public string Address { get; set; } = "127.0.0.1";
    public string Port { get; set; } = "5000";
    public string UserName { get; set; } = "";
    public string Status
    {
        get => _status;
        private set { _status = value; Notify(); }
    }

    public string Draft
    {
        get => _draft;
        set { _draft = value; Notify(); Notify(nameof(CanSend)); }
    }

    public bool Online => _client is not null && !_closing;
    public bool CanEdit => _attempt is null && _client is null && !_closing;
    public bool CanToggle => !_closing;
    public bool CanSend => Online && !_sending && !string.IsNullOrWhiteSpace(Draft);
    public string ActionText => _closing ? "Отключение…" : Online ? "Отключиться" :
        _attempt is null ? "Подключиться" : "Отменить";

    public Task ToggleAsync()
    {
        if (!CanEdit) return DisconnectAsync();
        if (!IPAddress.TryParse(Address.Trim(), out var address) ||
            !int.TryParse(Port, out int port) || port is < 1 or > 65535)
        {
            Status = "Проверьте IP-адрес и порт (1–65535)";
            return Task.CompletedTask;
        }
        if (string.IsNullOrWhiteSpace(UserName))
        {
            Status = "Введите имя для входа";
            return Task.CompletedTask;
        }
        var attempt = new CancellationTokenSource();
        _attempt = attempt;
        Status = "Подключение…";
        NotifyState();
        _session = RunSessionAsync(address, port, UserName.Trim(), attempt);
        return Task.CompletedTask;
    }

    private async Task RunSessionAsync(IPAddress address, int port, string name, CancellationTokenSource attempt)
    {
        try
        {
            await using var client = await ChatClient.ConnectAsync(address, port, name, attempt.Token);
            if (attempt.IsCancellationRequested)
            {
                Status = "Подключение отменено";
                return;
            }
            _client = client;
            Lines.Clear();
            Draft = "";
            SetUsers(client.Snapshot.Users);
            foreach (var message in client.Snapshot.History.Messages) AddMessage(message);
            Status = $"В чате · {name}";
            NotifyState();
            await foreach (var item in client.ReadEventsAsync())
            {
                if (item.Users is not null) SetUsers(item.Users);
                if (item.Message is not null) AddMessage(item.Message);
                else if (item.User is not null && item.EventType is "user_joined" or "user_left")
                {
                    string action = item.EventType == "user_joined" ? "входит в чат" : "покидает чат";
                    Lines.Add(new ChatLine("", LocalTime(item.OccurredAtUtc), $"{item.User.UserName} {action}", false, true));
                }
            }
            Status = (await client.Completion) switch
            {
                DisconnectReason.Local => "Вы отключились",
                DisconnectReason.ServerStopping => "Сервер остановлен",
                DisconnectReason.EventQueueFull => "Слишком много событий. Подключитесь снова",
                _ => "Связь с сервером потеряна"
            };
        }
        catch (OperationCanceledException) { Status = "Подключение отменено"; }
        catch (ChatRequestException error) { Status = error.Message; }
        catch (TimeoutException error) { Status = error.Message; }
        catch (SocketException) { Status = "Сервер недоступен. Проверьте адрес и порт"; }
        catch (IOException) { Status = "Ошибка соединения с сервером"; }
        finally
        {
            Users.Clear();
            _client = null;
            _attempt = null;
            attempt.Dispose();
            _closing = false;
            _sending = false;
            NotifyState();
        }
    }

    public async Task SendAsync()
    {
        if (!CanSend || _client is not { } client) return;
        string text = Draft;
        _sending = true;
        Notify(nameof(CanSend));
        try
        {
            await client.SendMessageAsync(text);
            if (_client != client) return;
            if (Draft == text) Draft = "";
            Status = $"В чате · {UserName.Trim()}";
        }
        catch (Exception error) when (error is ChatRequestException or TimeoutException or IOException
            or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            if (_client == client) Status = error is ChatRequestException ? error.Message : "Нет подтверждения отправки";
        }
        finally
        {
            if (_client == client)
            {
                _sending = false;
                Notify(nameof(CanSend));
            }
        }
    }

    public async Task DisconnectAsync()
    {
        if (_attempt is null) return;
        _closing = true;
        NotifyState();
        if (_client is { } client) await client.DisconnectAsync();
        else _attempt.Cancel();
        await _session;
    }

    private void SetUsers(IEnumerable<UserInfo> users)
    {
        Users.Clear();
        foreach (var user in users) Users.Add(user.UserName);
    }

    private void AddMessage(MessageInfo message) =>
        Lines.Add(new ChatLine(message.AuthorName, LocalTime(message.SentAtUtc), message.Text,
            message.AuthorSessionId == _client!.Snapshot.SessionId, false));

    private static string LocalTime(DateTimeOffset time) => time.ToLocalTime().ToString("HH:mm");

    private void NotifyState()
    {
        Notify(nameof(Online));
        Notify(nameof(CanEdit));
        Notify(nameof(CanToggle));
        Notify(nameof(CanSend));
        Notify(nameof(ActionText));
    }

    private void Notify([CallerMemberName] string? property = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}

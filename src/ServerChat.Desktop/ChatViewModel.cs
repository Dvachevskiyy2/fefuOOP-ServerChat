using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using ServerChat.Client;
using ServerChat.Protocol;

namespace ServerChat.Desktop;

public sealed record ChatLine(string Author, string Time, string Text, bool IsMine, bool IsSystem,
    Guid Id = default, long Sequence = 0, bool IsDeleted = false, AttachmentInfo? Attachment = null)
{
    public bool CanChange => IsMine && !IsDeleted;
}

public sealed class ChatViewModel : INotifyPropertyChanged
{
    private ChatClient? _client;
    private CancellationTokenSource? _attempt;
    private Task _session = Task.CompletedTask;
    private string _status = "Введите имя и подключитесь к серверу";
    private string _draft = "";
    private bool _sending;
    private bool _closing;
    private bool _hasEarlier;
    private Dictionary<Guid, MessageInfo>? _pageUpdates;
    public bool CanLoadEarlier => Online && _hasEarlier && _pageUpdates is null;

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
    public bool CanAttach => Online && !_sending;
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
            _hasEarlier = client.Snapshot.History.HasMore;
            foreach (var message in client.Snapshot.History.Messages) Lines.Add(ToLine(message));
            Status = $"В чате · {name}";
            NotifyState();
            await foreach (var item in client.ReadEventsAsync())
            {
                if (item.Users is not null) SetUsers(item.Users);
                if (item.Message is not null) ApplyMessage(item.Message);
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
            _pageUpdates = null;
            _attempt = null;
            attempt.Dispose();
            _closing = false;
            _sending = false;
            NotifyState();
        }
    }

    public Task SendAsync() => SendAsync(null);

    public async Task SendAsync(string? imagePath)
    {
        if (!(imagePath is null ? CanSend : CanAttach) || _client is not { } client) return;
        string text = Draft;
        _sending = true;
        Notify(nameof(CanSend));
        Notify(nameof(CanAttach));
        try
        {
            if (imagePath is null) await client.SendMessageAsync(text);
            else
            {
                Status = "Отправка изображения…";
                byte[] bytes = await Task.Run(async () =>
                {
                    await using var file = File.OpenRead(imagePath);
                    if (file.Length is 0 or > ProtocolLimits.MaxImageBytes)
                        throw new InvalidDataException("Выберите непустое изображение до 5 МБ.");
                    byte[] data = new byte[file.Length];
                    await file.ReadExactlyAsync(data);
                    return data;
                });
                if (_client != client) return;
                await client.UploadImageAsync(Path.GetFileName(imagePath), bytes, text);
            }
            if (_client != client) return;
            if (Draft == text) Draft = "";
            Status = $"В чате · {UserName.Trim()}";
        }
        catch (Exception error) when (IsRequestFailure(error) || error is UnauthorizedAccessException or InvalidDataException)
        {
            if (_client == client) Status = error is ChatRequestException or InvalidDataException
                ? error.Message : "Не удалось отправить сообщение";
        }
        finally
        {
            if (_client == client)
            {
                _sending = false;
                Notify(nameof(CanSend));
                Notify(nameof(CanAttach));
            }
        }
    }

    public async Task<byte[]?> DownloadAsync(AttachmentInfo image, bool thumbnail, CancellationToken token)
    {
        if (_client is not { } client || !Online) return null;
        try
        {
            var bytes = await client.GetImageAsync(image.Id, thumbnail, token);
            return _client == client ? bytes : null;
        }
        catch (Exception error) when (IsRequestFailure(error) || error is FormatException)
        {
            if (!token.IsCancellationRequested && _client == client) Status = "Не удалось получить изображение";
            return null;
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

    public async Task ChangeAsync(ChatLine line, string? text)
    {
        if (!Online || !line.CanChange || _client is not { } client || !Lines.Contains(line)) return;
        try
        {
            if (text is null) await client.DeleteMessageAsync(line.Id);
            else await client.EditMessageAsync(line.Id, text);
        }
        catch (Exception error) when (IsRequestFailure(error))
        {
            if (_client == client) Status = error is ChatRequestException ? error.Message : "Не удалось изменить сообщение";
        }
    }

    public async Task LoadEarlierAsync()
    {
        if (!CanLoadEarlier || _client is not { } client) return;
        var updates = new Dictionary<Guid, MessageInfo>();
        _pageUpdates = updates;
        Notify(nameof(CanLoadEarlier));
        try
        {
            var page = await client.GetHistoryAsync(Lines.First(line => !line.IsSystem).Sequence);
            if (_client != client) return;
            _hasEarlier = page.HasMore;
            foreach (var row in page.Messages.Reverse())
                Lines.Insert(0, ToLine(updates.GetValueOrDefault(row.Id, row)));
        }
        catch (Exception error) when (IsRequestFailure(error))
        {
            if (_client == client) Status = "Не удалось загрузить историю";
        }
        finally
        {
            if (_client == client)
            {
                _pageUpdates = null;
                Notify(nameof(CanLoadEarlier));
            }
        }
    }

    private static bool IsRequestFailure(Exception error) => error is ChatRequestException or TimeoutException
        or IOException or SocketException or ObjectDisposedException or OperationCanceledException;

    private void ApplyMessage(MessageInfo message)
    {
        if (!message.IsEdited && !message.IsDeleted)
        {
            Lines.Add(ToLine(message));
            return;
        }
        for (int i = Lines.Count - 1; i >= 0; i--)
        {
            if (Lines[i].Id != message.Id) continue;
            Lines[i] = ToLine(message);
            return;
        }
        // An event can arrive while a history page is still being dispatched to the UI.
        if (_pageUpdates is not null) _pageUpdates[message.Id] = message;
    }

    private ChatLine ToLine(MessageInfo message) =>
        new(message.AuthorName, LocalTime(message.SentAtUtc) + (message.IsEdited ? " · изм." : ""),
            message.IsDeleted ? "Сообщение удалено" : message.Text,
            message.AuthorSessionId == _client!.Snapshot.SessionId, false, message.Id, message.Sequence, message.IsDeleted, message.Attachment);

    private static string LocalTime(DateTimeOffset time) => time.ToLocalTime().ToString("HH:mm");

    private void NotifyState()
    {
        Notify(nameof(Online));
        Notify(nameof(CanAttach));
        Notify(nameof(CanLoadEarlier));
        Notify(nameof(CanEdit));
        Notify(nameof(CanToggle));
        Notify(nameof(CanSend));
        Notify(nameof(ActionText));
    }

    private void Notify([CallerMemberName] string? property = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}

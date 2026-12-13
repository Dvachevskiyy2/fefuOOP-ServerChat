using System.Net;
using System.Net.Sockets;
using ServerChat.Server;

if (args.Length > 2 || (args.Length > 0 && args[0] is "--help" or "-h"))
{
    Console.WriteLine("Запуск: dotnet run --project src/ServerChat.Server -- [IP] [порт]");
    Console.WriteLine("По умолчанию: 0.0.0.0:5000. Для проверки на одном компьютере используйте 127.0.0.1.");
    return args.Length > 2 ? 1 : 0;
}

IPAddress address = IPAddress.Any;
int port = 5000;
if (args.Length > 0)
{
    if (!IPAddress.TryParse(args[0], out var parsedAddress))
    {
        Console.Error.WriteLine("Укажите корректный IP-адрес. Справка: --help.");
        return 1;
    }
    address = parsedAddress;
}
if (args.Length > 1 && (!int.TryParse(args[1], out port) || port is < 1 or > 65535))
{
    Console.Error.WriteLine("Укажите корректные IP-адрес и порт от 1 до 65535. Справка: --help.");
    return 1;
}

using var stopping = new CancellationTokenSource();
ConsoleCancelEventHandler handler = (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    stopping.Cancel();
};
Console.CancelKeyPress += handler;
try
{
    var directory = Directory.CreateDirectory(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ServerChat"));
    string database = Path.Combine(directory.FullName, "history.db");
    using var repository = new SqliteMessageRepository(database);
    await using var server = new ChatServer(new ServerOptions { Address = address, Port = port },
        repository, log: Console.Error.WriteLine);
    server.Start();
    Console.WriteLine($"ServerChat слушает {server.EndPoint}. Для остановки нажмите Ctrl+C.");
    Console.WriteLine($"История сообщений хранится в {database}");
    try { await Task.Delay(Timeout.InfiniteTimeSpan, stopping.Token); }
    catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
    await server.StopAsync();
    return 0;
}
catch (Exception exception) when (exception is SocketException or IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
{
    Console.Error.WriteLine($"Не удалось запустить сервер: {exception.Message}");
    return 1;
}
finally
{
    Console.CancelKeyPress -= handler;
}

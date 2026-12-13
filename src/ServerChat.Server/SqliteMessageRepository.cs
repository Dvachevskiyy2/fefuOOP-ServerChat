using System.Globalization;
using Microsoft.Data.Sqlite;
using ServerChat.Core;

namespace ServerChat.Server;

// The room loop is the only consumer of this connection.
public sealed class SqliteMessageRepository : IMessageRepository, IDisposable
{
    private readonly SqliteConnection _connection;
    private const string Columns = "id, sequence, session, author, sent, body, edited, deleted";

    public SqliteMessageRepository(string path)
    {
        _connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Pooling = false, DefaultTimeout = 3
        }.ToString());
        try
        {
            _connection.Open();
            using var command = _connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS messages (
                    sequence INTEGER PRIMARY KEY,
                    id TEXT NOT NULL UNIQUE,
                    session TEXT NOT NULL,
                    author TEXT NOT NULL,
                    sent TEXT NOT NULL,
                    body TEXT NOT NULL,
                    edited INTEGER NOT NULL DEFAULT 0,
                    deleted INTEGER NOT NULL DEFAULT 0
                )
                """;
            command.ExecuteNonQuery();
        }
        catch
        {
            _connection.Dispose();
            throw;
        }
    }

    public ValueTask AddAsync(ChatMessage message, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var command = _connection.CreateCommand();
        command.CommandText = """
            INSERT INTO messages (sequence, id, session, author, sent, body)
            VALUES ($seq, $id, $session, $author, $sent, $body)
            """;
        command.Parameters.AddWithValue("$seq", message.Sequence);
        command.Parameters.AddWithValue("$id", message.Id);
        command.Parameters.AddWithValue("$session", message.AuthorSessionId);
        command.Parameters.AddWithValue("$author", message.AuthorName);
        command.Parameters.AddWithValue("$sent", message.SentAtUtc.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$body", message.Text);
        command.ExecuteNonQuery();
        return ValueTask.CompletedTask;
    }

    public ValueTask<IReadOnlyList<ChatMessage>> GetRecentAsync(int count, CancellationToken cancellationToken,
        long? before = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var command = _connection.CreateCommand();
        command.CommandText = $"SELECT {Columns} FROM messages WHERE sequence < $before ORDER BY sequence DESC LIMIT $count";
        command.Parameters.AddWithValue("$before", before ?? long.MaxValue);
        command.Parameters.AddWithValue("$count", count);
        using var reader = command.ExecuteReader();
        var rows = new List<ChatMessage>();
        while (reader.Read()) rows.Add(Read(reader));
        rows.Reverse();
        return ValueTask.FromResult<IReadOnlyList<ChatMessage>>(rows);
    }

    public ValueTask<ChatMessage?> ChangeAsync(Guid id, Guid session, string? replacement, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var command = _connection.CreateCommand();
        command.CommandText = $"""
            UPDATE messages SET body = $body, edited = $edited, deleted = $deleted
            WHERE id = $id AND session = $session AND deleted = 0
            RETURNING {Columns}
            """;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$session", session);
        command.Parameters.AddWithValue("$body", replacement ?? "");
        command.Parameters.AddWithValue("$edited", replacement is not null);
        command.Parameters.AddWithValue("$deleted", replacement is null);
        using var reader = command.ExecuteReader();
        return ValueTask.FromResult(reader.Read() ? Read(reader) : null);
    }

    private static ChatMessage Read(SqliteDataReader row) => new(
        row.GetGuid(0), row.GetInt64(1), row.GetGuid(2), row.GetString(3),
        DateTimeOffset.ParseExact(row.GetString(4), "O", CultureInfo.InvariantCulture),
        row.GetString(5), row.GetBoolean(6), row.GetBoolean(7));

    public void Dispose() => _connection.Dispose();
}

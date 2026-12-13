using System.Globalization;
using Microsoft.Data.Sqlite;
using ServerChat.Core;

namespace ServerChat.Server;

// The room loop is the only consumer of this connection.
public sealed class SqliteMessageRepository : IMessageRepository, IImageRepository, IDisposable
{
    private readonly SqliteConnection _connection;
    private const string Columns = "id, sequence, session, author, sent, body, edited, deleted, image_id, filename, mime, length(original)";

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
            command.CommandText = "PRAGMA user_version";
            if (Convert.ToInt32(command.ExecuteScalar()) == 0)
            {
                using var migration = _connection.BeginTransaction();
                command.Transaction = migration;
                command.CommandText = """
                    ALTER TABLE messages ADD COLUMN image_id TEXT;
                    ALTER TABLE messages ADD COLUMN filename TEXT;
                    ALTER TABLE messages ADD COLUMN mime TEXT;
                    ALTER TABLE messages ADD COLUMN original BLOB;
                    ALTER TABLE messages ADD COLUMN thumbnail BLOB;
                    CREATE UNIQUE INDEX image_ids ON messages(image_id) WHERE image_id IS NOT NULL;
                    PRAGMA user_version = 1;
                    """;
                command.ExecuteNonQuery();
                migration.Commit();
            }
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
        Insert(message, null);
        return ValueTask.CompletedTask;
    }

    public void AddImage(ChatMessage message, ImageData data) => Insert(message, data);

    private void Insert(ChatMessage message, ImageData? data)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            INSERT INTO messages (sequence, id, session, author, sent, body, image_id, filename, mime, original, thumbnail)
            VALUES ($seq, $id, $session, $author, $sent, $body, $image, $name, $mime, $original, $thumbnail)
            """;
        command.Parameters.AddWithValue("$image", (object?)message.Attachment?.Id ?? DBNull.Value);
        command.Parameters.AddWithValue("$name", (object?)message.Attachment?.FileName ?? DBNull.Value);
        command.Parameters.AddWithValue("$mime", (object?)message.Attachment?.MediaType ?? DBNull.Value);
        command.Parameters.AddWithValue("$original", (object?)data?.Original ?? DBNull.Value);
        command.Parameters.AddWithValue("$thumbnail", (object?)data?.Thumbnail ?? DBNull.Value);
        command.Parameters.AddWithValue("$seq", message.Sequence);
        command.Parameters.AddWithValue("$id", message.Id);
        command.Parameters.AddWithValue("$session", message.AuthorSessionId);
        command.Parameters.AddWithValue("$author", message.AuthorName);
        command.Parameters.AddWithValue("$sent", message.SentAtUtc.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$body", message.Text);
        command.ExecuteNonQuery();
    }

    public ImageContent? GetImage(Guid id, bool thumbnail)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = thumbnail
            ? "SELECT 'image/png', thumbnail FROM messages WHERE image_id = $id AND deleted = 0"
            : "SELECT mime, original FROM messages WHERE image_id = $id AND deleted = 0";
        command.Parameters.AddWithValue("$id", id);
        using var reader = command.ExecuteReader();
        return reader.Read() ? new ImageContent(reader.GetString(0), (byte[])reader[1]) : null;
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
            UPDATE messages SET body = $body, edited = $edited, deleted = $deleted,
                image_id = CASE WHEN NOT $deleted THEN image_id END,
                filename = CASE WHEN NOT $deleted THEN filename END,
                mime = CASE WHEN NOT $deleted THEN mime END,
                original = CASE WHEN NOT $deleted THEN original END,
                thumbnail = CASE WHEN NOT $deleted THEN thumbnail END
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
        row.GetString(5), row.GetBoolean(6), row.GetBoolean(7),
        row.IsDBNull(8) ? null : new ImageMetadata(row.GetGuid(8), row.GetString(9), row.GetString(10), row.GetInt32(11)));

    public void Dispose() => _connection.Dispose();
}

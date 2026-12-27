using System.Security.Cryptography;
using System.Text.Json;
using MailService.Api.Configuration;
using MailService.Api.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace MailService.Api.Outbox;

/// <summary>
/// Durable queue of accepted messages in SQLite.
/// </summary>
/// <remarks>
/// Two processes can share the database briefly while IIS recycles the application. Claims are therefore leases with an
/// expiry instead of being reset at startup, which would resend messages that the old process is still transmitting.
/// </remarks>
public sealed class OutboxStore
{
    private const string FinalStatuses = "'Sent', 'Failed', 'Unknown', 'Expired'";

    private const string Schema = """
        PRAGMA journal_mode = WAL;

        CREATE TABLE IF NOT EXISTS messages (
            id              TEXT    NOT NULL PRIMARY KEY,
            idempotency_key TEXT    NULL,
            content_hash    TEXT    NOT NULL,
            respond_async   INTEGER NOT NULL,
            from_email      TEXT    NOT NULL,
            subject         TEXT    NULL,
            text_body       TEXT    NULL,
            html_body       TEXT    NULL,
            created_at      INTEGER NOT NULL,
            expires_at      INTEGER NOT NULL,
            completed_at    INTEGER NULL
        ) STRICT;

        CREATE UNIQUE INDEX IF NOT EXISTS ux_messages_idempotency
            ON messages (idempotency_key) WHERE idempotency_key IS NOT NULL;

        CREATE TABLE IF NOT EXISTS deliveries (
            id                  TEXT    NOT NULL PRIMARY KEY,
            message_id          TEXT    NOT NULL REFERENCES messages (id) ON DELETE CASCADE,
            position            INTEGER NOT NULL,
            to_email            TEXT    NOT NULL,
            status              TEXT    NOT NULL,
            attempts            INTEGER NOT NULL DEFAULT 0,
            next_attempt_at     INTEGER NOT NULL,
            lease_expires_at    INTEGER NULL,
            error_code          TEXT    NULL,
            error_detail        TEXT    NULL,
            provider_message_id TEXT    NULL
        ) STRICT;

        CREATE INDEX IF NOT EXISTS ix_messages_completed ON messages (completed_at);
        CREATE INDEX IF NOT EXISTS ix_deliveries_message ON deliveries (message_id, position);
        CREATE INDEX IF NOT EXISTS ix_deliveries_due ON deliveries (status, next_attempt_at);
        """;

    private readonly string databasePath;
    private readonly string connectionString;
    private readonly MailServiceOptions options;
    private readonly TimeProvider timeProvider;

    public OutboxStore(DataDirectory dataDirectory, IOptions<MailServiceOptions> options, TimeProvider timeProvider)
    {
        this.options = options.Value;
        this.timeProvider = timeProvider;
        databasePath = dataDirectory.OutboxDatabase;
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            ForeignKeys = true,
            DefaultTimeout = 10
        }.ToString();
    }

    /// <summary>
    /// A claim lasts longer than any attempt can, so it only expires when the owning process has died.
    /// </summary>
    private TimeSpan LeaseDuration => options.AttemptTimeout + TimeSpan.FromMinutes(1);

    public void Initialize()
    {
        if (!OperatingSystem.IsWindows() && !File.Exists(databasePath))
        {
            // The outbox holds message contents. On Windows it inherits the permissions of the data directory.
            File.Open(databasePath, new FileStreamOptions
            {
                Mode = FileMode.OpenOrCreate,
                Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            }).Dispose();
        }

        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = Schema;
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Stores a message, or returns the earlier one when an idempotency key is repeated.
    /// </summary>
    public EnqueueResult Enqueue(NewMessage message)
    {
        var now = timeProvider.GetUtcNow();
        var contentHash = HashContent(message);

        using var connection = Open();
        // An immediate transaction serializes writers, so two equal keys cannot both be inserted.
        using var transaction = connection.BeginTransaction();

        if (message.IdempotencyKey is not null &&
            FindByIdempotencyKey(connection, message.IdempotencyKey) is { } existing)
        {
            return new EnqueueResult(
                existing.ContentHash == contentHash ? EnqueueOutcome.Replayed : EnqueueOutcome.KeyReused,
                existing.MessageId);
        }

        if (GetBacklog(connection).Pending + message.ToEmails.Count > options.MaxPendingDeliveries)
        {
            return new EnqueueResult(EnqueueOutcome.QueueFull, Guid.Empty);
        }

        var messageId = Guid.NewGuid();
        Execute(
            connection,
            """
            INSERT INTO messages (id, idempotency_key, content_hash, respond_async, from_email, subject, text_body, html_body, created_at, expires_at)
            VALUES ($id, $key, $hash, $async, $from, $subject, $text, $html, $created, $expires)
            """,
            ("$id", ToText(messageId)),
            ("$key", message.IdempotencyKey),
            ("$hash", contentHash),
            ("$async", message.RespondAsync ? 1 : 0),
            ("$from", message.FromEmail),
            ("$subject", message.Subject),
            ("$text", message.PlainTextBody),
            ("$html", message.HtmlBody),
            ("$created", now.ToUnixTimeMilliseconds()),
            ("$expires", now.AddHours(options.RetryWindowHours).ToUnixTimeMilliseconds()));

        for (var position = 0; position < message.ToEmails.Count; position++)
        {
            Execute(
                connection,
                """
                INSERT INTO deliveries (id, message_id, position, to_email, status, next_attempt_at)
                VALUES ($id, $message, $position, $to, 'Queued', $now)
                """,
                ("$id", ToText(Guid.NewGuid())),
                ("$message", ToText(messageId)),
                ("$position", position),
                ("$to", message.ToEmails[position]),
                ("$now", now.ToUnixTimeMilliseconds()));
        }

        transaction.Commit();
        return new EnqueueResult(EnqueueOutcome.Created, messageId);
    }

    /// <summary>
    /// Atomically claims the next due delivery.
    /// </summary>
    public ClaimedDelivery? ClaimNext()
    {
        var now = timeProvider.GetUtcNow();
        using var connection = Open();

        // Checked without a write lock first, because an idle worker asks several times per second.
        if (Scalar(connection, "SELECT EXISTS (SELECT 1 FROM deliveries WHERE status = 'Queued' AND next_attempt_at <= $now)",
                ("$now", now.ToUnixTimeMilliseconds())) is 0L)
        {
            return null;
        }

        using var transaction = connection.BeginTransaction();
        if (Scalar(
                connection,
                """
                UPDATE deliveries
                SET status = 'Sending', attempts = attempts + 1, lease_expires_at = $lease
                WHERE id = (
                    SELECT id FROM deliveries
                    WHERE status = 'Queued' AND next_attempt_at <= $now
                    ORDER BY next_attempt_at, position
                    LIMIT 1)
                RETURNING id
                """,
                ("$now", now.ToUnixTimeMilliseconds()),
                ("$lease", (now + LeaseDuration).ToUnixTimeMilliseconds())) is not string deliveryId)
        {
            return null;
        }

        ClaimedDelivery claimed;
        using (var command = CreateCommand(
            connection,
            """
            SELECT m.id, m.respond_async, m.from_email, d.to_email, m.subject, m.text_body, m.html_body, d.attempts, m.created_at, m.expires_at
            FROM deliveries d JOIN messages m ON m.id = d.message_id
            WHERE d.id = $id
            """,
            ("$id", deliveryId)))
        using (var reader = command.ExecuteReader())
        {
            reader.Read();
            claimed = new ClaimedDelivery(
                Guid.Parse(deliveryId),
                Guid.Parse(reader.GetString(0)),
                reader.GetInt64(1) != 0,
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                GetNullableString(reader, 5),
                GetNullableString(reader, 6),
                reader.GetInt32(7),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(8)),
                DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(9)));
        }

        transaction.Commit();
        return claimed;
    }

    /// <summary>
    /// Records that the message is about to be handed over, so a crash from here on is reported as unknown, not repeated.
    /// </summary>
    /// <exception cref="DeliveryClaimLostException">Thrown when this process no longer owns the delivery.</exception>
    public void MarkTransmitting(Guid deliveryId)
    {
        using var connection = Open();
        if (Execute(
                connection,
                "UPDATE deliveries SET status = 'Transmitting' WHERE id = $id AND status = 'Sending'",
                ("$id", ToText(deliveryId))) == 0)
        {
            throw new DeliveryClaimLostException(deliveryId);
        }
    }

    /// <summary>
    /// Puts a delivery back in the queue.
    /// </summary>
    /// <param name="countAttempt">False when the provider was never contacted.</param>
    public void Reschedule(Guid deliveryId, DateTimeOffset nextAttemptAt, string? errorCode, string? errorDetail, bool countAttempt)
    {
        using var connection = Open();
        Execute(
            connection,
            """
            UPDATE deliveries
            SET status = 'Queued', next_attempt_at = $next, lease_expires_at = NULL, attempts = attempts - $uncounted,
                error_code = COALESCE($code, error_code), error_detail = COALESCE($detail, error_detail)
            WHERE id = $id AND status IN ('Sending', 'Transmitting')
            """,
            ("$id", ToText(deliveryId)),
            ("$next", nextAttemptAt.ToUnixTimeMilliseconds()),
            ("$uncounted", countAttempt ? 0 : 1),
            ("$code", errorCode),
            ("$detail", errorDetail));
    }

    /// <summary>
    /// Records a final result and removes the message content once no recipient needs it any more.
    /// </summary>
    public void Complete(Guid deliveryId, DeliveryStatus status, string? errorCode, string? errorDetail, string? providerMessageId)
    {
        using var connection = Open();
        using var transaction = connection.BeginTransaction();
        Execute(
            connection,
            $"""
            UPDATE deliveries
            SET status = $status, lease_expires_at = NULL, error_code = $code, error_detail = $detail, provider_message_id = $provider
            WHERE id = $id AND status NOT IN ({FinalStatuses})
            """,
            ("$id", ToText(deliveryId)),
            ("$status", status.ToString()),
            ("$code", errorCode),
            ("$detail", errorDetail),
            ("$provider", providerMessageId));
        ClearCompletedContent(connection, "AND id = (SELECT message_id FROM deliveries WHERE id = $id)", ("$id", ToText(deliveryId)));
        transaction.Commit();
    }

    /// <summary>
    /// Resolves claims whose process has died.
    /// </summary>
    /// <returns>Deliveries whose outcome is unknown because the process died while transmitting.</returns>
    public IReadOnlyList<Guid> RecoverExpiredLeases()
    {
        var now = timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        using var connection = Open();
        using var transaction = connection.BeginTransaction();

        Execute(
            connection,
            "UPDATE deliveries SET status = 'Queued', next_attempt_at = $now, lease_expires_at = NULL WHERE status = 'Sending' AND lease_expires_at < $now",
            ("$now", now));

        var unknown = new List<Guid>();
        using (var command = CreateCommand(
            connection,
            """
            UPDATE deliveries
            SET status = 'Unknown', lease_expires_at = NULL, error_code = 'outcome_unknown',
                error_detail = 'The service stopped while the message was being transmitted.'
            WHERE status = 'Transmitting' AND lease_expires_at < $now
            RETURNING id
            """,
            ("$now", now)))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                unknown.Add(Guid.Parse(reader.GetString(0)));
            }
        }

        ClearCompletedContent(connection);
        transaction.Commit();
        return unknown;
    }

    /// <summary>
    /// Deletes messages whose results are older than the retention period.
    /// </summary>
    public int DeleteOldMessages()
    {
        using var connection = Open();
        return Execute(
            connection,
            "DELETE FROM messages WHERE completed_at < $limit",
            ("$limit", timeProvider.GetUtcNow().AddHours(-options.RetentionHours).ToUnixTimeMilliseconds()));
    }

    /// <returns>The message, or null when it does not exist.</returns>
    public MessageState? GetMessage(Guid messageId)
    {
        using var connection = Open();
        if (Scalar(
                connection,
                "SELECT created_at FROM messages WHERE id = $id",
                ("$id", ToText(messageId))) is not long createdAt)
        {
            return null;
        }

        var deliveries = new List<DeliveryState>();
        using var command = CreateCommand(
            connection,
            """
            SELECT to_email, status, attempts, error_code, error_detail, provider_message_id, next_attempt_at
            FROM deliveries WHERE message_id = $id ORDER BY position
            """,
            ("$id", ToText(messageId)));
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var status = Enum.Parse<DeliveryStatus>(reader.GetString(1));
            deliveries.Add(new DeliveryState(
                reader.GetString(0),
                status,
                reader.GetInt32(2),
                GetNullableString(reader, 3),
                GetNullableString(reader, 4),
                GetNullableString(reader, 5),
                status == DeliveryStatus.Queued ? DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(6)) : null));
        }

        return new MessageState(messageId, DateTimeOffset.FromUnixTimeMilliseconds(createdAt), deliveries);
    }

    public OutboxBacklog GetBacklog()
    {
        using var connection = Open();
        return GetBacklog(connection);
    }

    private static OutboxBacklog GetBacklog(SqliteConnection connection)
    {
        using var command = CreateCommand(
            connection,
            """
            SELECT COUNT(*), MIN(m.created_at)
            FROM deliveries d JOIN messages m ON m.id = d.message_id
            WHERE d.status IN ('Queued', 'Sending', 'Transmitting')
            """);
        using var reader = command.ExecuteReader();
        reader.Read();
        return new OutboxBacklog(
            reader.GetInt64(0),
            reader.IsDBNull(1) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1)));
    }

    private static (Guid MessageId, string ContentHash)? FindByIdempotencyKey(SqliteConnection connection, string key)
    {
        using var command = CreateCommand(
            connection,
            "SELECT id, content_hash FROM messages WHERE idempotency_key = $key",
            ("$key", key));
        using var reader = command.ExecuteReader();
        return reader.Read() ? (Guid.Parse(reader.GetString(0)), reader.GetString(1)) : null;
    }

    private void ClearCompletedContent(SqliteConnection connection, string filter = "", params (string Name, object? Value)[] parameters) =>
        Execute(
            connection,
            $"""
            UPDATE messages
            SET subject = NULL, text_body = NULL, html_body = NULL, completed_at = $now
            WHERE completed_at IS NULL
              AND NOT EXISTS (SELECT 1 FROM deliveries d WHERE d.message_id = messages.id AND d.status NOT IN ({FinalStatuses}))
              {filter}
            """,
            [("$now", timeProvider.GetUtcNow().ToUnixTimeMilliseconds()), .. parameters]);

    private static string HashContent(NewMessage message) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            message.FromEmail,
            message.ToEmails,
            message.Subject,
            message.PlainTextBody,
            message.HtmlBody
        })));

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(connectionString);
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            // FULL makes an accepted message survive a power failure; secure_delete overwrites removed message content.
            command.CommandText = "PRAGMA synchronous = FULL; PRAGMA secure_delete = ON;";
            command.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static SqliteCommand CreateCommand(SqliteConnection connection, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
#pragma warning disable CA2100 // Every statement in this class is a constant; values are always passed as parameters.
        command.CommandText = sql;
#pragma warning restore CA2100
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }

    private static int Execute(SqliteConnection connection, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = CreateCommand(connection, sql, parameters);
        return command.ExecuteNonQuery();
    }

    private static object? Scalar(SqliteConnection connection, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = CreateCommand(connection, sql, parameters);
        return command.ExecuteScalar();
    }

    private static string? GetNullableString(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private static string ToText(Guid id) => id.ToString("D");
}

public sealed class DeliveryClaimLostException(Guid deliveryId)
    : Exception($"Delivery {deliveryId} is no longer owned by this process.");

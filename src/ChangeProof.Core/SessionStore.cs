using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace ChangeProof.Core;

public sealed record SessionSummary(string Id, DateTimeOffset StartedAt, SessionStatus Status,
    string Executable, string WorkingDirectory, int ChangeCount);
public sealed record SessionSummaryPage(IReadOnlyList<SessionSummary> Items, string? NextCursor);

public sealed class SessionSaveException : IOException
{
    public string SessionId { get; }

    internal SessionSaveException(string sessionId, string message)
        : base($"Session {sessionId}: {message}") => SessionId = sessionId;
}

public sealed class SessionStore
{
    public const int DefaultPageSize = 50;
    public const int MaximumPageSize = 100;
    private const int MaxIdLength = 128;
    private const string RunningDisclosure = "A persisted Running record may still be active or may have been interrupted. Completion and evidence coverage are not established.";
    public string Root { get; }
    private readonly string connectionString;

    public SessionStore(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        Root = Path.GetFullPath(root);
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(Root, "sessions.db"),
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();
    }

    internal async Task SaveCheckpointAsync(SessionReceipt receipt, string impact, bool initial = false)
    {
        int written;
        try { written = await WriteAsync(receipt, updateOnly: !initial, CancellationToken.None); }
        catch (Exception error) when (error is SqliteException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // SQLite errors can contain paths or arbitrary text supplied by the database.
            var recovery = error is SqliteException { SqliteErrorCode: 13 }
                ? "Storage is full (SQLITE_FULL). Free space or check the storage quota."
                : "Check available space and write access to session storage.";
            throw new SessionSaveException(receipt.Id, $"{impact} {recovery} " +
                "Reopen local history and search for this session ID. Check workload state before rerunning.");
        }
        if (written != 1)
            throw new SessionSaveException(receipt.Id, $"{impact} The receipt may have been deleted or the write ignored. " +
                "Check write access and review local history before rerunning.");
    }

    public async Task SaveAsync(SessionReceipt receipt, CancellationToken cancellationToken = default)
    {
        if (await WriteAsync(receipt, updateOnly: false, cancellationToken) != 1)
            throw new IOException("The session store did not write the receipt.");
    }

    private async Task<int> WriteAsync(SessionReceipt receipt, bool updateOnly, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        ValidateId(receipt.Id);
        var safe = DisclosePartial(Redactor.RedactReceipt(receipt));
        var json = JsonSerializer.Serialize(safe, ReceiptJson.Options);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        // A later checkpoint must not recreate a session removed by deletion or retention.
        command.CommandText = updateOnly ? """
            UPDATE sessions SET ended_at = $ended, status = $status, receipt = $receipt
            WHERE id = $id AND started_at = $started;
            """ : """
            INSERT INTO sessions (id, started_at, ended_at, status, receipt)
            VALUES ($id, $started, $ended, $status, $receipt)
            ON CONFLICT(id) DO UPDATE SET started_at = excluded.started_at,
                ended_at = excluded.ended_at, status = excluded.status, receipt = excluded.receipt;
            """;
        command.Parameters.AddWithValue("$id", safe.Id);
        command.Parameters.AddWithValue("$started", safe.StartedAt.UtcTicks);
        command.Parameters.AddWithValue("$ended", (object?)safe.EndedAt?.UtcTicks ?? DBNull.Value);
        command.Parameters.AddWithValue("$status", safe.Status.ToString());
        command.Parameters.AddWithValue("$receipt", json);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<SessionReceipt>> ListAsync(string? search = null,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT receipt FROM sessions
            WHERE $search IS NULL OR instr(lower(receipt), lower($search)) > 0
            ORDER BY started_at DESC, id;
            """;
        command.Parameters.AddWithValue("$search", string.IsNullOrEmpty(search) ? DBNull.Value : search);
        var receipts = new List<SessionReceipt>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            receipts.Add(Deserialize(reader.GetString(0)));
        return receipts;
    }

    public async Task<SessionSummaryPage> ListSummariesAsync(string? search = null, int limit = DefaultPageSize,
        string? cursor = null, CancellationToken cancellationToken = default)
    {
        if (limit is < 1 or > MaximumPageSize)
            throw new ArgumentOutOfRangeException(nameof(limit), $"Page size must be between 1 and {MaximumPageSize}.");
        var (ticks, id) = ParseCursor(cursor);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        // Seek by the stored UTC sort key, not the continued existence of the previous row.
        command.CommandText = """
            SELECT id, started_at, status, json_extract(receipt, '$.startedAt'),
                   json_extract(receipt, '$.launch.executable'), json_extract(receipt, '$.launch.workingDirectory'),
                   json_array_length(receipt, '$.changes')
            FROM sessions
            WHERE started_at <= $ticks AND (started_at < $ticks OR id > $id)
                AND ($search IS NULL OR instr(lower(receipt), lower($search)) > 0)
            ORDER BY started_at DESC, id
            LIMIT $take;
            """;
        command.Parameters.AddWithValue("$ticks", ticks);
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$search", string.IsNullOrEmpty(search) ? DBNull.Value : search);
        command.Parameters.AddWithValue("$take", limit + 1);
        var items = new List<SessionSummary>(limit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (items.Count == limit)
                return new(items, FormattableString.Invariant($"{ticks}:{id}"));
            id = reader.GetString(0);
            ticks = reader.GetInt64(1);
            if (!ValidId(id) || ticks < 0 || ticks > DateTimeOffset.MaxValue.UtcTicks)
                throw new InvalidDataException("Stored session ordering key is invalid.");
            if (!Enum.TryParse<SessionStatus>(reader.GetString(2), true, out var status) || !Enum.IsDefined(status))
                throw new InvalidDataException("Stored session status is invalid.");
            items.Add(new(id, reader.GetDateTimeOffset(3), status, Redactor.Redact(reader.GetString(4)),
                Redactor.Redact(reader.GetString(5)), reader.GetInt32(6)));
        }
        return new(items, null);
    }

    private static (long Ticks, string Id) ParseCursor(string? cursor)
    {
        if (cursor is null) return (DateTimeOffset.MaxValue.UtcTicks, "");
        var separator = cursor.Length <= 19 + 1 + MaxIdLength ? cursor.IndexOf(':') : -1;
        if (separator is > 0 and <= 19 &&
            long.TryParse(cursor.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) &&
            ticks <= DateTimeOffset.MaxValue.UtcTicks &&
            cursor.AsSpan(0, separator).SequenceEqual(ticks.ToString(CultureInfo.InvariantCulture)))
        {
            var id = cursor[(separator + 1)..];
            if (ValidId(id)) return (ticks, id);
        }
        throw new ArgumentException("Invalid history cursor. Use the nextCursor returned by sessions list --summary.", nameof(cursor));
    }

    public async Task<SessionReceipt?> GetAsync(string id, CancellationToken cancellationToken = default)
    {
        ValidateId(id);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT receipt FROM sessions WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        var result = await command.ExecuteScalarAsync(cancellationToken);
        return result is string json ? Deserialize(json) : null;
    }

    public async Task DeleteAsync(string id, CancellationToken cancellationToken = default)
    {
        ValidateId(id);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM sessions WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<int> ApplyRetentionAsync(int days, CancellationToken cancellationToken = default)
    {
        if (days < 0 || days > 365000)
            throw new ArgumentOutOfRangeException(nameof(days));
        var cutoff = DateTimeOffset.UtcNow.AddDays(-days).UtcTicks;
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        // Partial/running records have no completed lifetime and must remain recoverable.
        command.CommandText = """
            DELETE FROM sessions WHERE ended_at IS NOT NULL AND ended_at < $cutoff
                AND status <> $running;
            """;
        command.Parameters.AddWithValue("$cutoff", cutoff);
        command.Parameters.AddWithValue("$running", SessionStatus.Running.ToString());
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(Root);
        var connection = new SqliteConnection(connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA secure_delete = ON;
                CREATE TABLE IF NOT EXISTS sessions (
                    id TEXT PRIMARY KEY NOT NULL,
                    started_at INTEGER NOT NULL,
                    ended_at INTEGER NULL,
                    status TEXT NOT NULL,
                    receipt TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS ix_sessions_history ON sessions(started_at DESC, id);
                """;
            await command.ExecuteNonQueryAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static SessionReceipt Deserialize(string json) => DisclosePartial(
        JsonSerializer.Deserialize<SessionReceipt>(json, ReceiptJson.Options)
        ?? throw new InvalidDataException("Stored receipt is empty or invalid."));

    private static SessionReceipt DisclosePartial(SessionReceipt receipt)
    {
        if (receipt.Status != SessionStatus.Running) return receipt;
        return receipt with
        {
            Summary = string.IsNullOrWhiteSpace(receipt.Summary) ? RunningDisclosure : receipt.Summary,
            Limitations = receipt.Limitations.Contains(RunningDisclosure) ? receipt.Limitations
                : receipt.Limitations.Append(RunningDisclosure).ToArray()
        };
    }

    private static bool ValidId(string id) =>
        id.Length is > 0 and <= MaxIdLength && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static void ValidateId(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        if (!ValidId(id))
            throw new ArgumentException("Session IDs may contain only ASCII letters, digits, hyphens and underscores (maximum 128).", nameof(id));
    }
}

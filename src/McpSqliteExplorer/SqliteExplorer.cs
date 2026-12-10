using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace McpSqliteExplorer;

/// <summary>
/// Read-only façade over a single SQLite database file. Every method here opens
/// the file in <c>Mode=ReadOnly</c> so nothing this class does can mutate the
/// database, and non-SELECT statements are rejected before they ever reach the
/// engine.
/// </summary>
public sealed partial class SqliteExplorer : IDisposable, ISqliteCatalog
{
    private readonly string _connectionString;
    private readonly string _validatedDatabasePath;
    private readonly ISqliteCatalog _catalog;
    private readonly ILogger _logger;
    private bool _disposed;

    private static readonly Action<ILogger, string, bool, Exception?> DatabaseOpenedLog =
        LoggerMessage.Define<string, bool>(
            LogLevel.Information,
            new EventId(1, "DatabaseOpened"),
            "Database opened at {DatabasePath} in read-only mode: {ReadOnly}");

    private static readonly Action<ILogger, string, long, int, bool, Exception?> QueryExecutedLog =
        LoggerMessage.Define<string, long, int, bool>(
            LogLevel.Debug,
            new EventId(2, "QueryExecuted"),
            "Query executed: {StatementKind}, elapsed {ElapsedMilliseconds} ms, rows {RowCount}, truncated {Truncated}");

    private static readonly Action<ILogger, string, Exception?> QueryRejectedLog =
        LoggerMessage.Define<string>(
            LogLevel.Warning,
            new EventId(3, "QueryRejected"),
            "Query rejected by validation: {Reason}");

    private static readonly Action<ILogger, int, int, Exception?> QueryTimeoutLog =
        LoggerMessage.Define<int, int>(
            LogLevel.Warning,
            new EventId(4, "QueryTimeout"),
            "Query timeout hit after {TimeBudgetSeconds} seconds with {RowCount} rows read");

    /// <summary>
    /// Finalizer to ensure resources are released if Dispose is not called.
    /// </summary>
    ~SqliteExplorer()
    {
        Dispose(false);
    }

    /// <summary>Hard cap on rows returned by any query, regardless of caller input.</summary>
    public const int MaxRowCap = 1000; // Changed to ensure limit parameter is enforced

    /// <summary>Default row cap when the caller does not specify one.</summary>
    public const int DefaultRowCap = 100;

    /// <summary>Row cap for CSV export. Larger than <see cref="MaxRowCap"/> so exports can carry more data than interactive queries.</summary>
    public const int MaxExportRowCap = 10000;

    /// <summary>
    /// Configurable query timeout in seconds. Default is 10 seconds.
    /// </summary>
    public int QueryTimeoutSeconds { get; set; } = 10;

    /// <summary>
    /// Validates that a database path names an existing regular file and returns its absolute path with
    /// symlinks followed to the final target. Any location is accepted: the operator chooses the path, and
    /// the database is always opened read-only.
    /// </summary>
    /// <param name="databasePath">The database path to validate.</param>
    /// <returns>The absolute path of the resolved database file.</returns>
    /// <exception cref="ArgumentException">Thrown when the path is blank, names a directory, cannot be resolved (for example a symlink loop), or resolves to a device node instead of a regular file.</exception>
    /// <exception cref="FileNotFoundException">Thrown when the path, after following symlinks, does not name an existing file.</exception>
    private static string ValidateDatabasePath(string databasePath)
    {
        ArgumentException.ThrowIfNullOrEmpty(databasePath, nameof(databasePath));

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(databasePath.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ArgumentException($"Invalid database path: {databasePath}", nameof(databasePath), ex);
        }

        if (Directory.Exists(fullPath))
        {
            throw new ArgumentException(
                $"Database path '{databasePath}' resolves to a directory, not a file.",
                nameof(databasePath));
        }

        string resolvedPath;
        try
        {
            resolvedPath = ResolveSymlinks(fullPath);
        }
        catch (IOException ex)
        {
            throw new ArgumentException(
                $"Database path '{databasePath}' could not be resolved.",
                nameof(databasePath),
                ex);
        }

        if (!File.Exists(resolvedPath))
        {
            throw new FileNotFoundException($"SQLite database not found: {resolvedPath}", resolvedPath);
        }

        if (IsDeviceFile(resolvedPath))
        {
            throw new ArgumentException(
                $"Database path '{databasePath}' resolves to '{resolvedPath}', which is a device rather than a regular file.",
                nameof(databasePath));
        }

        return resolvedPath;
    }

    /// <summary>
    /// Reports whether a resolved path is a device node rather than a regular file. .NET has no public
    /// file-type API for Unix character or block devices, so on Unix this checks the <c>/dev/</c> prefix
    /// together with <see cref="FileAttributes.Device"/>. Device nodes outside <c>/dev/</c> are not detected.
    /// </summary>
    /// <param name="path">The absolute, symlink-resolved path to check.</param>
    /// <returns>True if the path is a device; false otherwise.</returns>
    private static bool IsDeviceFile(string path)
    {
        if ((new FileInfo(path).Attributes & FileAttributes.Device) != 0)
        {
            return true;
        }

        return !OperatingSystem.IsWindows() && path.StartsWith("/dev/", StringComparison.Ordinal);
    }

    /// <summary>
    /// Follows the symlink chain at <paramref name="path"/> to its final target.
    /// </summary>
    /// <param name="path">The absolute path to resolve.</param>
    /// <returns>The absolute path of the final target, or <paramref name="path"/> itself when it is not a symlink.
    /// A dangling link returns the path of its missing target.</returns>
    /// <exception cref="IOException">Thrown when the link chain cannot be followed, for example because it loops.</exception>
    private static string ResolveSymlinks(string path)
    {
        var info = new FileInfo(path);
        if (info.LinkTarget is null)
        {
            return path;
        }

        return info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? path;
    }

    public SqliteExplorer(string databasePath)
        : this(databasePath, null)
    {
    }

    /// <summary>
    /// Creates a read-only SQLite explorer with optional structured logging.
    /// </summary>
    /// <param name="databasePath">Path to the SQLite database.</param>
    /// <param name="logger">Logger used for database and query events, or null to disable logging.</param>
    public SqliteExplorer(string databasePath, ILogger? logger)
        : this(databasePath, logger, TimeSpan.Zero)
    {
    }

    /// <summary>
    /// Creates a read-only SQLite explorer with optional structured logging and a schema cache TTL.
    /// </summary>
    /// <param name="databasePath">Path to the SQLite database.</param>
    /// <param name="logger">Logger used for database and query events, or null to disable logging.</param>
    /// <param name="catalogCacheTtl">How long schema metadata may be served before the file's schema version is
    /// checked again. <see cref="TimeSpan.Zero"/> checks on every call.</param>
    /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="catalogCacheTtl"/> is negative.</exception>
    public SqliteExplorer(string databasePath, ILogger? logger, TimeSpan catalogCacheTtl)
    {
        if (string.IsNullOrWhiteSpace(databasePath))
            throw new ArgumentException("Database path must not be empty.", nameof(databasePath));

        _logger = logger ?? NullLogger.Instance;

        // Validate the database path to prevent path traversal attacks
        _validatedDatabasePath = ValidateDatabasePath(databasePath);

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _validatedDatabasePath,
            Mode = SqliteOpenMode.ReadOnly,
            // Read-only handles never take a write lock; this keeps us out of the
            // way of any process actively writing to the file.
            Cache = SqliteCacheMode.Shared,
        }.ToString();

        // Create the catalog that centralizes all schema access
        var baseCatalog = new SqliteCatalog(_validatedDatabasePath);
        _catalog = new MemoizingSqliteCatalog(baseCatalog, catalogCacheTtl);
    }

    /// <summary>
    /// Disposes the SqliteExplorer and cleans up any resources.
    /// </summary>
    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Disposes resources.
    /// </summary>
    /// <param name="disposing">True if called from Dispose, false if called from finalizer.</param>
    private void Dispose(bool disposing)
    {
        if (_disposed)
            return;

        if (disposing)
        {
            // Dispose managed resources
            _catalog?.Dispose();
        }

        _disposed = true;
    }

    /// <summary>Capped exponential backoff (in milliseconds) applied between retry attempts by <see cref="ExecuteWithRetryAsync{T}"/>.</summary>
    private static readonly int[] RetryDelaysMilliseconds = [50, 150, 400];

    /// <summary>
    /// Opens a connection with the engine-level read-only settings from
    /// <see cref="SqliteReadOnlyConnection"/>. <see cref="ExecuteWithRetryAsync{T}"/>
    /// covers the case where SQLite's busy wait is not enough because a writer
    /// holds the lock longer.
    /// </summary>
    /// <returns>An open connection that cannot modify the database file.</returns>
    internal SqliteConnection OpenConnection()
    {
        var connection = SqliteReadOnlyConnection.Open(_connectionString);
        DatabaseOpenedLog(_logger, _validatedDatabasePath, true, null);

        return connection;
    }

    /// <summary>
    /// Executes <paramref name="operation"/>, retrying with capped exponential
    /// backoff (50ms, 150ms, 400ms) when SQLite reports <c>SQLITE_BUSY</c> (5) or
    /// <c>SQLITE_LOCKED</c> (6) - the transient errors expected when another
    /// process is writing to the same database file. Any other exception, or a
    /// busy/locked error on the final attempt, propagates to the caller.
    /// </summary>
    /// <typeparam name="T">Return type of <paramref name="operation"/>.</typeparam>
    /// <param name="operation">The synchronous SQLite operation to run.</param>
    /// <param name="cancellationToken">Token observed both before each attempt and while waiting between retries.</param>
    /// <returns>The result of the first successful invocation of <paramref name="operation"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="operation"/> is null.</exception>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is cancelled.</exception>
    /// <exception cref="SqliteException">Rethrown when a non-retriable SQLite error occurs, or a busy/locked error persists past the last retry.</exception>
    public static async Task<T> ExecuteWithRetryAsync<T>(Func<T> operation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);

        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                return operation();
            }
            catch (SqliteException ex) when (IsBusyOrLocked(ex) && attempt < RetryDelaysMilliseconds.Length)
            {
                await Task.Delay(RetryDelaysMilliseconds[attempt], cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Returns true when the SQLite error indicates a transient lock held by another connection (SQLITE_BUSY or SQLITE_LOCKED).</summary>
    private static bool IsBusyOrLocked(SqliteException ex) => ex.SqliteErrorCode is 5 or 6;

    /// <summary>Lists user tables and views, skipping SQLite's internal bookkeeping tables.</summary>
    public IReadOnlyList<TableInfo> ListTables()
    {
        return ExecuteWithRetryAsync(() =>
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText =
            """
            SELECT name, type
            FROM sqlite_master
            WHERE type IN ('table', 'view')
            AND name NOT LIKE 'sqlite_%'
            ORDER BY type, name;
            """;

            var tables = new List<TableInfo>();
            using var reader = command.ExecuteReader();
            while (reader.Read())
                tables.Add(new TableInfo(reader.GetString(0), reader.GetString(1)));

            return tables;
        }).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Returns the column layout for a table or view using <c>PRAGMA table_info</c>.
    /// </summary>
    public IReadOnlyList<ColumnInfo> DescribeTable(string table)
    {
        return ExecuteWithRetryAsync(() =>
        {
            var safeName = RequireExistingTable(table);

            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            // PRAGMA does not accept bound parameters for the identifier, so the name
            // is validated against sqlite_master first and quoted here.
            command.CommandText = $"PRAGMA table_info({QuoteIdentifier(safeName)});";

            var columns = new List<ColumnInfo>();
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                columns.Add(new ColumnInfo(
                    Name: reader.GetString(reader.GetOrdinal("name")),
                    Type: reader.IsDBNull(reader.GetOrdinal("type")) ? "" : reader.GetString(reader.GetOrdinal("type")),
                    NotNull: reader.GetInt64(reader.GetOrdinal("notnull")) != 0,
                    DefaultValue: reader.IsDBNull(reader.GetOrdinal("dflt_value")) ? null : reader.GetString(reader.GetOrdinal("dflt_value")),
                    PrimaryKey: reader.GetInt64(reader.GetOrdinal("pk")) != 0));
            }

            return columns;
        }).GetAwaiter().GetResult();
    }

    /// <summary>Returns up to <paramref name="limit"/> sample rows from a table.</summary>
    /// <param name="table">Name of the table or view to sample.</param>
    /// <param name="limit">Maximum number of rows to return (1-1000, default 100).</param>
    /// <param name="timeBudgetSeconds">Maximum execution time in seconds (default 15). Set to 0 to disable timeout.</param>
    /// <returns>A <see cref="QueryResult"/> containing the sampled rows and metadata.</returns>
    public QueryResult SampleRows(string table, int limit = DefaultRowCap, int timeBudgetSeconds = 15)
    {
        var safeName = RequireExistingTable(table);
        var cap = ClampLimit(limit);
        var sql = $"SELECT * FROM {QuoteIdentifier(safeName)} LIMIT {cap};";
        return ExecuteReadOnly(sql, cap, timeBudgetSeconds);
    }

    /// <summary>Returns the number of rows in a table or view. Each call is a full scan.</summary>
    /// <param name="table">Name of the table or view to count.</param>
    /// <returns>The number of rows.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="table"/> is empty or does not exist.</exception>
    public long CountRows(string table)
    {
        var safeName = RequireExistingTable(table);

        return ExecuteWithRetryAsync(() =>
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT COUNT(*) FROM {QuoteIdentifier(safeName)};";
            return Convert.ToInt64(command.ExecuteScalar());
        }).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Runs a single read-only <c>SELECT</c> (or <c>WITH ... SELECT</c>) statement,
    /// capping the number of rows materialised.
    /// </summary>
    /// <param name="sql">The SQL query to execute.</param>
    /// <param name="limit">Maximum number of rows to return (1-1000, default 100).</param>
    /// <param name="timeBudgetSeconds">Maximum execution time in seconds (default 15). Set to 0 to disable timeout.</param>
    /// <returns>A <see cref="QueryResult"/> containing the query results and metadata.</returns>
    public QueryResult RunSelect(string sql, int limit = DefaultRowCap, int timeBudgetSeconds = 15)
    {
        try
        {
            GuardSelectOnly(sql);
        }
        catch (ArgumentException ex)
        {
            QueryRejectedLog(_logger, ex.Message, ex);
            throw;
        }

        var cap = ClampLimit(limit);
        return ExecuteReadOnly(sql, cap, timeBudgetSeconds);
    }

    /// <summary>
    /// Runs a single read-only <c>SELECT</c> (or <c>WITH ... SELECT</c>) statement for export,
    /// capping the number of rows at <see cref="MaxExportRowCap"/>.
    /// </summary>
    /// <param name="sql">The SQL query to execute.</param>
    /// <param name="timeBudgetSeconds">Maximum execution time in seconds (default 15). Set to 0 to disable timeout.</param>
    /// <returns>A <see cref="QueryResult"/> containing up to <see cref="MaxExportRowCap"/> rows and metadata.</returns>
    public QueryResult ExportSelect(string sql, int timeBudgetSeconds = 15)
    {
        try
        {
            GuardSelectOnly(sql);
        }
        catch (ArgumentException ex)
        {
            QueryRejectedLog(_logger, ex.Message, ex);
            throw;
        }

        return ExecuteReadOnly(sql, MaxExportRowCap, timeBudgetSeconds);
    }

    /// <summary>
    /// Returns basic statistics for a table: total row count and, for the first
    /// up‑to‑20 columns, the number of rows where that column is NULL.
    /// </summary>
    /// <param name="table">Name of the table or view to analyse.</param>
    /// <returns>A <see cref="TableProfile"/> containing row count, column profiles for the first 20 columns,
    /// and basic statistics including null counts and rates.</returns>
    /// <exception cref="ArgumentException">Thrown when the table does not exist.</exception>
    public TableProfile TableStats(string table)
    {
        ArgumentException.ThrowIfNullOrEmpty(table);

        var safeName = RequireExistingTable(table);

        // Get column information and limit to the first 20 columns.
        var allColumns = DescribeTable(table);
        var columns = allColumns.Take(20).ToList();

        // Build a single aggregated query that returns the row count and the NULL
        // count for each of the selected columns.
        var sb = new StringBuilder();
        sb.Append("SELECT COUNT(*) AS rowCount");
        for (var i = 0; i < columns.Count; i++)
        {
            // Use a CASE expression to count NULLs per column. Aliases are positional
            // so they cannot collide with real column names; values are read by ordinal.
            sb.Append($", SUM(CASE WHEN {QuoteIdentifier(columns[i].Name)} IS NULL THEN 1 ELSE 0 END) AS {QuoteIdentifier($"n{i}")}");
        }
        sb.Append($" FROM {QuoteIdentifier(safeName)};");

        var sql = sb.ToString();

        // Execute the query (it is read-only by construction).
        var result = ExecuteReadOnly(sql, DefaultRowCap);

        // The result will contain exactly one row.
        var row = result.Rows[0];
        var rowCount = ToCount(row[0]);

        var profiles = new List<ColumnProfile>();
        for (int i = 0; i < columns.Count; i++)
        {
            // SUM over an empty table yields NULL, which counts as zero.
            var nullCount = ToCount(row[i + 1]);
            var nullRate = rowCount == 0 ? 0.0 : Math.Round((double)nullCount / rowCount, 4);
            profiles.Add(new ColumnProfile(
                Name: columns[i].Name,
                Type: columns[i].Type,
                NullCount: nullCount,
                NullRate: nullRate,
                DistinctCount: 0, // Not computed for basic stats to keep it fast
                Min: null,
                Max: null,
                TopValues: Array.Empty<ValueFrequency>()
            ));
        }

        return new TableProfile(safeName, rowCount, profiles, IsSampled: false, RowsScanned: rowCount);
    }

    private QueryResult ExecuteReadOnly(string sql, int cap, int timeBudgetSeconds = 15)
    {
        try
        {
            return ExecuteReadOnlyCore(sql, cap, timeBudgetSeconds);
        }
        catch (SqliteException ex)
        {
            throw new InvalidOperationException(DescribeSqliteError(ex), ex);
        }
    }

    private QueryResult ExecuteReadOnlyCore(string sql, int cap, int timeBudgetSeconds = 15)
    {
        var stopwatch = Stopwatch.StartNew();
        var statementKind = GetStatementKind(sql);
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;

        // Apply the configurable timeout (in seconds) to the command.
        // Note: CommandTimeout is in seconds, but we use it as a fallback
        command.CommandTimeout = timeBudgetSeconds > 0 ? timeBudgetSeconds : QueryTimeoutSeconds;

        var columns = new List<string>();
        var rows = new List<IReadOnlyList<object?>>();
        var truncated = false;
        var timedOut = false;
        string? timeoutMessage = null;
        int rowsBeforeTimeout = 0;

        // Create cancellation token with the specified time budget
        // Use linked token source to combine time-based and manual cancellation
        using var cts = timeBudgetSeconds > 0
            ? new CancellationTokenSource(TimeSpan.FromSeconds(timeBudgetSeconds))
            : new CancellationTokenSource();

        // Register command.Cancel() to be called when cancellation is requested
        // This interrupts the SQLite engine mid-execution
        var cancellationTokenRegistration = cts.Token.Register(() =>
        {
            try
            {
                command.Cancel();
            }
            catch
            {
                // Ignore cancellation errors - we're already handling timeout
            }
        });

        try
        {
            // ExecuteReaderAsync respects the cancellation token.
            // Use async/await properly to ensure cancellation works correctly
            using var reader = command.ExecuteReaderAsync(cts.Token).GetAwaiter().GetResult();

            for (var i = 0; i < reader.FieldCount; i++)
                columns.Add(reader.GetName(i));

            while (reader.Read())
            {
                if (rows.Count >= cap)
                {
                    truncated = true;
                    break;
                }

                // Check for cancellation before processing each row
                if (cts.IsCancellationRequested)
                {
                    timedOut = true;
                    rowsBeforeTimeout = rows.Count;
                    break;
                }

                var values = new object?[reader.FieldCount];
                for (var i = 0; i < reader.FieldCount; i++)
                    values[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);

                rows.Add(values);
            }
        }
        // Catch the more specific exception first, then the base.
        catch (TaskCanceledException) when (cts.IsCancellationRequested)
        {
            timedOut = true;
            rowsBeforeTimeout = rows.Count;
            timeoutMessage = $"Query exceeded time budget of {timeBudgetSeconds} seconds.";
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            timedOut = true;
            rowsBeforeTimeout = rows.Count;
            timeoutMessage = $"Query exceeded time budget of {timeBudgetSeconds} seconds.";
        }
        catch (SqliteException ex) when (cts.IsCancellationRequested &&
            (ex.SqliteErrorCode == 9 || ex.Message.Contains("interrupt")))
        {
            // SQLite error 9 is SQLITE_INTERRUPT - query was interrupted
            timedOut = true;
            rowsBeforeTimeout = rows.Count;
            timeoutMessage = $"Query exceeded time budget of {timeBudgetSeconds} seconds.";
        }
        finally
        {
            // Clean up the cancellation registration
            cancellationTokenRegistration.Dispose();
        }

        if (timedOut)
        {
            stopwatch.Stop();
            QueryTimeoutLog(_logger, timeBudgetSeconds, rowsBeforeTimeout, null);
            var result = new QueryResult(
                Columns: columns,
                Rows: rows,
                AppliedRowCap: cap,
                Truncated: false, // Don't report truncation when timeout occurs
                TimedOut: true,
                TimeoutMessage: timeoutMessage ?? $"Query exceeded time budget of {timeBudgetSeconds} seconds.",
                RowsBeforeTimeout: rowsBeforeTimeout
            );
            QueryExecutedLog(_logger, statementKind, stopwatch.ElapsedMilliseconds, result.Rows.Count, result.Truncated, null);
            return result;
        }

        stopwatch.Stop();
        var completedResult = new QueryResult(
            Columns: columns,
            Rows: rows,
            AppliedRowCap: cap,
            Truncated: truncated,
            RowsBeforeTimeout: 0
        );
        QueryExecutedLog(_logger, statementKind, stopwatch.ElapsedMilliseconds, completedResult.Rows.Count, completedResult.Truncated, null);
        return completedResult;
    }

    private static string GetStatementKind(string sql)
    {
        return StripComments(sql).TrimStart()
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault()?.ToUpperInvariant() ?? "UNKNOWN";
    }

    private string RequireExistingTable(string table)
    {
        if (string.IsNullOrWhiteSpace(table))
            throw new ArgumentException("Table name must not be empty.", nameof(table));

        return ExecuteWithRetryAsync(() =>
        {
            using var connection = OpenConnection();
            using var command = connection.CreateCommand();
            command.CommandText =
            """
            SELECT name FROM sqlite_master
            WHERE type IN ('table', 'view') AND name = $name
            LIMIT 1;
            """;
            command.Parameters.AddWithValue("$name", table);

            var resolved = command.ExecuteScalar() as string;
            if (resolved is null)
                throw new ArgumentException($"No such table or view: '{table}'.", nameof(table));

            return resolved;
        }).GetAwaiter().GetResult();
    }

    internal static int ClampLimit(int limit)
    {
        if (limit <= 0)
            return DefaultRowCap;
        return Math.Min(limit, MaxRowCap);
    }

    /// <summary>
    /// Rejects anything that is not a plain read query. This is defence in depth on
    /// top of the read-only connection: it gives a clear error instead of a SQLite
    /// "attempt to write a readonly database" and blocks multi-statement payloads.
    /// </summary>
    internal static void GuardSelectOnly(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
            throw new ArgumentException("SQL statement must not be empty.", nameof(sql));

        var tokens = TokenizeSql(sql)
            .Where(token => token.Kind is not (SqlTokenKind.Whitespace or SqlTokenKind.Comment))
            .ToList();
        if (tokens.Count == 0)
            throw new ArgumentException("SQL statement must not be empty.", nameof(sql));

        // Disallow batching: one statement per call. Trailing semicolons are fine.
        var separatorSeen = false;
        foreach (var token in tokens)
        {
            if (separatorSeen && token.Text != ";")
                throw new ArgumentException("Only a single SQL statement is allowed.", nameof(sql));
            separatorSeen |= token.Text == ";";
        }

        var firstWord = tokens[0].Kind == SqlTokenKind.Word ? tokens[0].Text.ToUpperInvariant() : null;
        var isRead = firstWord is "SELECT" or "WITH";
        if (!isRead)
            throw new ArgumentException(
                "Only read-only SELECT (or WITH ... SELECT) statements are permitted.", nameof(sql));

        // A CTE could still wrap a writing statement (WITH ... DELETE ...). Only bare words are
        // checked, so literals, quoted identifiers and function names such as replace(...) pass.
        if (ContainsWriteKeyword(tokens))
            throw new ArgumentException(
                "Statement contains a write operation, which is not permitted.", nameof(sql));
    }

    // Keywords that start a write statement wherever they appear as a bare word.
    private static readonly string[] WriteKeywords =
    [
        "INSERT", "UPDATE", "DELETE", "DROP", "ALTER", "CREATE",
        "TRUNCATE", "ATTACH", "DETACH", "REINDEX", "VACUUM", "PRAGMA",
    ];

    /// <summary>
    /// Returns <c>true</c> when a bare word in <paramref name="tokens"/> is a write keyword.
    /// <c>REPLACE</c> is only a statement keyword in statement position (first token, or right
    /// after the closing parenthesis of a CTE body, as in <c>WITH x AS (...) REPLACE INTO t</c>).
    /// </summary>
    private static bool ContainsWriteKeyword(IReadOnlyList<SqlToken> tokens)
    {
        // One entry per open parenthesis: true when it opens a top-level CTE body ("AS (").
        var parens = new Stack<bool>();
        SqlToken? previous = null;
        var previousClosedCte = false;

        foreach (var token in tokens)
        {
            if (token.Kind == SqlTokenKind.Word)
            {
                var upper = token.Text.ToUpperInvariant();
                if (Array.IndexOf(WriteKeywords, upper) >= 0)
                    return true;
                if (upper == "REPLACE" && previousClosedCte)
                    return true;
            }

            var closedCte = false;
            if (token.Kind == SqlTokenKind.Punctuation && token.Text == "(")
            {
                var opensCte = parens.Count == 0
                    && previous is { Kind: SqlTokenKind.Word } p
                    && p.Text.Equals("AS", StringComparison.OrdinalIgnoreCase);
                parens.Push(opensCte);
            }
            else if (token.Kind == SqlTokenKind.Punctuation && token.Text == ")" && parens.Count > 0)
            {
                closedCte = parens.Pop();
            }

            previousClosedCte = closedCte;
            previous = token;
        }

        return false;
    }

    private enum SqlTokenKind
    {
        Whitespace,
        Comment,
        /// <summary>A bare keyword, identifier, number or parameter name.</summary>
        Word,
        /// <summary>A string literal, quoted identifier, or bracket/backtick identifier, including its delimiters.</summary>
        Delimited,
        /// <summary>Any other single character.</summary>
        Punctuation,
    }

    private readonly record struct SqlToken(SqlTokenKind Kind, string Text);

    /// <summary>
    /// Splits SQL text into tokens. String literals ('...'), quoted identifiers ("..."), bracket
    /// identifiers ([...]) and backtick identifiers (`...`) are returned as single
    /// <see cref="SqlTokenKind.Delimited"/> tokens, so their contents never look like keywords or
    /// separators. Doubled quotes inside a delimited token are treated as escapes.
    /// </summary>
    private static List<SqlToken> TokenizeSql(string sql)
    {
        var tokens = new List<SqlToken>();
        var i = 0;
        while (i < sql.Length)
        {
            var start = i;
            var c = sql[i];
            SqlTokenKind kind;

            if (char.IsWhiteSpace(c))
            {
                while (i < sql.Length && char.IsWhiteSpace(sql[i]))
                    i++;
                kind = SqlTokenKind.Whitespace;
            }
            else if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                while (i < sql.Length && sql[i] != '\n')
                    i++;
                kind = SqlTokenKind.Comment;
            }
            else if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                var end = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = end < 0 ? sql.Length : end + 2;
                kind = SqlTokenKind.Comment;
            }
            else if (c is '\'' or '"' or '`')
            {
                i++;
                while (i < sql.Length)
                {
                    if (sql[i] == c)
                    {
                        if (i + 1 < sql.Length && sql[i + 1] == c)
                        {
                            i += 2;
                            continue;
                        }
                        i++;
                        break;
                    }
                    i++;
                }
                kind = SqlTokenKind.Delimited;
            }
            else if (c == '[')
            {
                var end = sql.IndexOf(']', i + 1);
                i = end < 0 ? sql.Length : end + 1;
                kind = SqlTokenKind.Delimited;
            }
            else if (char.IsLetterOrDigit(c) || c is '_' or '$' || c > 127)
            {
                while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] is '_' or '$' || sql[i] > 127))
                    i++;
                kind = SqlTokenKind.Word;
            }
            else
            {
                i++;
                kind = SqlTokenKind.Punctuation;
            }

            tokens.Add(new SqlToken(kind, sql[start..i]));
        }

        return tokens;
    }

    /// <summary>
    /// Replaces each comment with a single space and leaves string literals and quoted
    /// identifiers untouched, so <c>'--'</c> inside a literal is not treated as a comment.
    /// </summary>
    private static string StripComments(string sql)
    {
        var builder = new StringBuilder(sql.Length);
        foreach (var token in TokenizeSql(sql))
            builder.Append(token.Kind == SqlTokenKind.Comment ? " " : token.Text);

        return builder.ToString();
    }

    /// <summary>
    /// Translates a raw <see cref="SqliteException"/> into a message that tells the
    /// calling agent what went wrong and, where possible, which tool to use next.
    /// </summary>
    internal static string DescribeSqliteError(SqliteException ex)
    {
        var message = ex.Message;

        if (message.Contains("no such table", StringComparison.OrdinalIgnoreCase))
            return $"{message}. Use list_tables to see the tables and views that exist in this database.";

        if (message.Contains("no such column", StringComparison.OrdinalIgnoreCase))
            return $"{message}. Use describe_table to see the columns of the table you are querying.";

        if (message.Contains("no such function", StringComparison.OrdinalIgnoreCase))
            return $"{message}. Only SQLite's built-in SQL functions are available here.";

        return ex.SqliteErrorCode switch
        {
            5 or 6 => $"{message}. The database is locked by another process; retry once the writer has finished.",
            11 => $"{message}. The database file appears to be corrupted; run 'PRAGMA integrity_check' with the sqlite3 CLI to confirm.",
            14 => $"{message}. The database file could not be opened; check that the path is correct and readable.",
            26 => $"{message}. The file exists but is not a SQLite database (or is encrypted).",
            _ => message,
        };
    }

    private static string QuoteIdentifier(string identifier) =>
        '"' + identifier.Replace("\"", "\"\"") + '"';

    private static long ToCount(object? value) =>
        value is null or DBNull ? 0L : Convert.ToInt64(value);

    /// <inheritdoc />
    public IReadOnlyList<TableInfo> GetTables() => _catalog.GetTables();

    /// <inheritdoc />
    public IReadOnlyList<ColumnInfo> GetColumns(string table) => _catalog.GetColumns(table);

    /// <inheritdoc />
    public IReadOnlyList<ForeignKeyInfo> GetForeignKeys(string table) => _catalog.GetForeignKeys(table);

    /// <inheritdoc />
    public IReadOnlyList<IndexInfo> GetIndexes(string table) => _catalog.GetIndexes(table);

    /// <inheritdoc />
    public IReadOnlyList<ForeignKeyInfo> GetForeignKeyGraph() => _catalog.GetForeignKeyGraph();

    /// <inheritdoc />
    public string GetSchemaVersion() => _catalog.GetSchemaVersion();
}

public sealed record TableInfo(string Name, string Type);

public sealed record ColumnInfo(
    string Name,
    string Type,
    bool NotNull,
    string? DefaultValue,
    bool PrimaryKey);

public sealed record QueryResult(
    IReadOnlyList<string> Columns,
    IReadOnlyList<IReadOnlyList<object?>> Rows,
    int AppliedRowCap,
    bool Truncated,
    bool TimedOut = false,
    string? TimeoutMessage = null,
    int RowsBeforeTimeout = 0);

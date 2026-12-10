using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using ModelContextProtocol.Server;

namespace McpSqliteExplorer;

/// <summary>
/// MCP tool surface. Each method is a thin adapter around <see cref="SqliteExplorer"/>
/// that shapes the result into JSON an agent can read. All operations are read-only.
/// </summary>
[McpServerToolType]
public sealed class SqliteTools
{
    private static readonly JsonSerializerOptions JsonOptions = SqliteValueConverter.CreateJsonOptions(
        camelCaseProperties: true,
        writeIndented: true,
        includeObjectConverter: false);

    /// <summary>
    /// List the tables and views in the SQLite database (internal sqlite_* objects are hidden).
    /// </summary>
    /// <param name="explorer">The <see cref="SqliteExplorer"/> instance to query.</param>
    /// <returns>A JSON string containing the count and list of tables.</returns>
    [McpServerTool(Name = "list_tables")]
    [Description("List the tables and views in the SQLite database (internal sqlite_* objects are hidden).")]
    public static string ListTables(SqliteExplorer explorer) =>
        Guarded(() =>
        {
            ArgumentNullException.ThrowIfNull(explorer);
            var tables = explorer.ListTables();
            return new { count = tables.Count, tables };
        });

    /// <summary>
    /// Describe the columns of a table or view: name, declared type, nullability, default value and primary-key flag.
    /// </summary>
    /// <param name="explorer">The <see cref="SqliteExplorer"/> instance to query.</param>
    /// <param name="table">Name of the table or view to describe.</param>
    /// <returns>A JSON string containing the table name, column count, and column details.</returns>
    [McpServerTool(Name = "describe_table")]
    [Description("Describe the columns of a table or view: name, declared type, nullability, default value and primary-key flag.")]
    public static string DescribeTable(
        SqliteExplorer explorer,
        [Description("Name of the table or view to describe.")] string table) =>
        Guarded(() =>
        {
            ArgumentNullException.ThrowIfNull(explorer);
            ArgumentException.ThrowIfNullOrEmpty(table);
            var columns = explorer.DescribeTable(table);
            return new { table, columnCount = columns.Count, columns };
        });

    /// <summary>
    /// Search column names across all tables and views using a case-insensitive substring match.
    /// </summary>
    /// <param name="explorer">The <see cref="SqliteExplorer"/> instance to query.</param>
    /// <param name="pattern">The substring to search for in column names.</param>
    /// <returns>A JSON string containing the pattern, match count, and matching columns.</returns>
    [McpServerTool(Name = "search_columns")]
    [Description("Search column names across all tables and views using a case-insensitive substring match.")]
    public static string SearchColumns(
        SqliteExplorer explorer,
        [Description("The substring to search for in column names.")] string pattern) =>
        Guarded(() =>
        {
            ArgumentNullException.ThrowIfNull(explorer);
            ArgumentException.ThrowIfNullOrEmpty(pattern);
            var matches = explorer.ListTables()
                .SelectMany(table => explorer.DescribeTable(table.Name)
                    .Where(column => column.Name.Contains(pattern, StringComparison.OrdinalIgnoreCase))
                    .Select(column => new
                    {
                        table = table.Name,
                        column = column.Name,
                        type = column.Type
                    }))
                .ToList();
            return new { pattern, matchCount = matches.Count, matches };
        });

    /// <summary>
    /// List the indexes defined on a table or view, including uniqueness, origin, partial flag and the indexed columns.
    /// </summary>
    /// <param name="explorer">The <see cref="SqliteExplorer"/> instance to query.</param>
    /// <param name="table">Name of the table or view whose indexes should be listed.</param>
    /// <returns>A JSON string containing the table name, index count, and index details.</returns>
    [Description("List the indexes defined on a table or view, including uniqueness, origin, partial flag and the indexed columns.")]
    public static string ListIndexes(
        SqliteExplorer explorer,
        [Description("Name of the table or view whose indexes should be listed.")] string table) =>
        Guarded(() =>
        {
            ArgumentNullException.ThrowIfNull(explorer);
            ArgumentException.ThrowIfNullOrEmpty(table);
            var indexes = explorer.ListIndexes(table);
            return new { table, indexCount = indexes.Count, indexes };
        });

    /// <summary>
    /// Return a small sample of rows from a table so the agent can see representative data.
    /// </summary>
    /// <param name="explorer">The <see cref="SqliteExplorer"/> instance to query.</param>
    /// <param name="table">Name of the table or view to sample.</param>
    /// <param name="limit">Maximum number of rows to return (1-1000, default 100).</param>
    /// <param name="timeBudgetSeconds">Maximum execution time in seconds (default 15). Set to 0 to disable timeout.</param>
    /// <returns>A JSON string containing the sampled rows and related metadata.</returns>
    [McpServerTool(Name = "sample_rows")]
    [Description("Return a small sample of rows from a table so the agent can see representative data.")]
    public static string SampleRows(
        SqliteExplorer explorer,
        [Description("Name of the table or view to sample.")] string table,
        [Description("Maximum number of rows to return (1-1000, default 100).")] int limit = SqliteExplorer.DefaultRowCap,
        [Description("Maximum execution time in seconds (default 15). Set to 0 to disable timeout.")] int timeBudgetSeconds = 15) =>
        Guarded(() =>
        {
            ArgumentNullException.ThrowIfNull(explorer);
            ArgumentException.ThrowIfNullOrEmpty(table);
            return ToPayload(explorer.SampleRows(table, limit, timeBudgetSeconds));
        });

    /// <summary>
    /// Run a single read-only SELECT (or WITH ... SELECT) query and return the rows, capped for safety. Write statements are rejected.
    /// </summary>
    /// <param name="explorer">The <see cref="SqliteExplorer"/> instance to query.</param>
    /// <param name="sql">A single SELECT or WITH ... SELECT statement. No INSERT/UPDATE/DELETE/DDL and no multiple statements.</param>
    /// <param name="limit">Maximum number of rows to return (1-1000, default 100).</param>
    /// <param name="timeBudgetSeconds">Maximum execution time in seconds (default 15). Set to 0 to disable timeout.</param>
    /// <returns>A JSON string containing the query result payload.</returns>
    [McpServerTool(Name = "run_select")]
    [Description("Run a single read-only SELECT (or WITH ... SELECT) query and return the rows, capped for safety. Write statements are rejected.")]
    public static string RunSelect(
        SqliteExplorer explorer,
        [Description("A single SELECT or WITH ... SELECT statement. No INSERT/UPDATE/DELETE/DDL and no multiple statements.")] string sql,
        [Description("Maximum number of rows to return (1-1000, default 100).")] int limit = SqliteExplorer.DefaultRowCap,
        [Description("Maximum execution time in seconds (default 15). Set to 0 to disable timeout.")] int timeBudgetSeconds = 15) =>
        Guarded(() =>
        {
            ArgumentNullException.ThrowIfNull(explorer);
            ArgumentException.ThrowIfNullOrEmpty(sql);
            return ToPayload(explorer.RunSelect(sql, limit, timeBudgetSeconds));
        });

    /// <summary>
    /// Run a single read-only SELECT (or WITH ... SELECT) query and return the result as CSV text, capped at 10000 rows.
    /// </summary>
    /// <param name="explorer">The <see cref="SqliteExplorer"/> instance to query.</param>
    /// <param name="sql">A single SELECT or WITH ... SELECT statement. No INSERT/UPDATE/DELETE/DDL and no multiple statements.</param>
    /// <param name="timeBudgetSeconds">Maximum execution time in seconds (default 15). Set to 0 to disable timeout.</param>
    /// <returns>RFC 4180 CSV text (header row, then data rows), or a JSON error payload when the query is rejected.</returns>
    [McpServerTool(Name = "export_query_csv")]
    [Description("Run a single read-only SELECT (or WITH ... SELECT) query and return the result as CSV text (RFC 4180: header row, then data rows). Capped at 10000 rows; if truncated, a final line starting with '#' says so. Write statements are rejected.")]
    public static string ExportQueryCsv(
        SqliteExplorer explorer,
        [Description("A single SELECT or WITH ... SELECT statement. No INSERT/UPDATE/DELETE/DDL and no multiple statements.")] string sql,
        [Description("Maximum execution time in seconds (default 15). Set to 0 to disable timeout.")] int timeBudgetSeconds = 15) =>
        GuardedText(() =>
        {
            ArgumentNullException.ThrowIfNull(explorer);
            ArgumentException.ThrowIfNullOrEmpty(sql);
            return SqliteCsv.Format(explorer.ExportSelect(sql, timeBudgetSeconds));
        });

    /// <summary>
    /// Run EXPLAIN QUERY PLAN for a SELECT statement and return the execution plan.
    /// </summary>
    /// <param name="explorer">The <see cref="SqliteExplorer"/> instance to query.</param>
    /// <param name="sql">A single SELECT statement to analyze. Only SELECT statements are permitted.</param>
    /// <returns>A JSON string containing the plan count and plan details.</returns>
    [McpServerTool(Name = "explain_query")]
    [Description("Run EXPLAIN QUERY PLAN for a SELECT statement and return the execution plan.")]
    public static string ExplainQuery(
        SqliteExplorer explorer,
        [Description("A single SELECT statement to analyze. Only SELECT statements are permitted.")] string sql) =>
        Guarded(() =>
        {
            ArgumentNullException.ThrowIfNull(explorer);
            ArgumentException.ThrowIfNullOrEmpty(sql);
            var plan = explorer.ExplainQueryPlan(sql);
            return new { planCount = plan.Count, plan };
        });

    /// <summary>
    /// Return basic statistics for a table: total row count and, for the first up‑to‑20 columns, the number of NULL values per column.
    /// </summary>
    /// <param name="explorer">The <see cref="SqliteExplorer"/> instance to query.</param>
    /// <param name="table">Name of the table or view to analyse.</param>
    /// <returns>A JSON string containing the table name, row count, and column statistics.</returns>
    [Description("Return basic statistics for a table: total row count and, for the first up‑to‑20 columns, the number of NULL values per column.")]
    public static string TableStats(
        SqliteExplorer explorer,
        [Description("Name of the table or view to analyse.")] string table) =>
        Guarded(() =>
        {
            ArgumentNullException.ThrowIfNull(explorer);
            ArgumentException.ThrowIfNullOrEmpty(table);
            var profile = explorer.TableStats(table);
            return new
            {
                table = profile.Table,
                rowCount = profile.RowCount,
                columnStats = profile.Columns.Select(c => new
                {
                    c.Name,
                    nullCount = c.NullCount
                }).ToList()
            };
        });

    /// <summary>
    /// Runs a tool body and serialises its result. Validation and lookup failures
    /// (bad table name, rejected write statement) are returned as a structured
    /// <c>{ "error": ... }</c> payload so the calling agent gets an actionable
    /// message instead of an opaque framework error. The body is executed through
    /// <see cref="SqliteExplorer.ExecuteWithRetryAsync{T}"/>, so transient
    /// <c>SQLITE_BUSY</c>/<c>SQLITE_LOCKED</c> errors from a concurrent writer are
    /// retried with backoff before either succeeding or surfacing a clear "database
    /// busy" error instead of a raw exception.
    /// </summary>
    /// <param name="body">The tool logic to execute; its return value is serialised as JSON.</param>
    /// <returns>A JSON payload with either the tool's result or a structured error.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="body"/> is null.</exception>
    internal static string Guarded(Func<object> body)
    {
        ArgumentNullException.ThrowIfNull(body);

        try
        {
            var result = SqliteExplorer.ExecuteWithRetryAsync(body).GetAwaiter().GetResult();
            return Serialize(result);
        }
        // ArgumentNullException is a programmer error (a null explorer), not bad input, so it propagates.
        catch (Exception ex) when (ex is (ArgumentException and not ArgumentNullException) or FileNotFoundException or InvalidOperationException)
        {
            return Serialize(new { error = ex.Message });
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
        {
            return Serialize(new { error = "database busy: the SQLite file is locked by another process; retry the call once the writer has finished." });
        }
    }

    /// <summary>
    /// Text counterpart of <see cref="Guarded"/> for tools whose success output is plain text (CSV) rather than JSON.
    /// Errors are still returned as the same structured <c>{ "error": ... }</c> JSON payload, so callers can tell them apart.
    /// </summary>
    /// <param name="body">The tool logic to execute; its return value is returned verbatim.</param>
    /// <returns>The tool's text output, or a JSON error payload.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="body"/> is null.</exception>
    internal static string GuardedText(Func<string> body)
    {
        ArgumentNullException.ThrowIfNull(body);

        try
        {
            return SqliteExplorer.ExecuteWithRetryAsync(body).GetAwaiter().GetResult();
        }
        // ArgumentNullException is a programmer error (a null explorer), not bad input, so it propagates.
        catch (Exception ex) when (ex is (ArgumentException and not ArgumentNullException) or FileNotFoundException or InvalidOperationException)
        {
            return Serialize(new { error = ex.Message });
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
        {
            return Serialize(new { error = "database busy: the SQLite file is locked by another process; retry the call once the writer has finished." });
        }
    }

    /// <summary>
    /// Makes result column names unique so they can serve as JSON keys and CSV headers without losing values.
    /// The first occurrence of a name is kept; each repeat gets the lowest <c>_N</c> suffix (N ≥ 2) that is not
    /// another column name in the result, so <c>id, id</c> becomes <c>id, id_2</c>.
    /// </summary>
    /// <param name="columns">Column names as returned by SQLite, in column order.</param>
    /// <returns>The same number of names, in the same order, with every name unique (ordinal, case-sensitive).</returns>
    internal static IReadOnlyList<string> UniqueColumnNames(IReadOnlyList<string> columns)
    {
        var taken = new HashSet<string>(columns, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var names = new string[columns.Count];

        for (var i = 0; i < columns.Count; i++)
        {
            var name = columns[i];
            if (seen.Add(name))
            {
                names[i] = name;
                continue;
            }

            var suffix = 2;
            string candidate;
            do
            {
                candidate = $"{name}_{suffix}";
                suffix++;
            }
            while (taken.Contains(candidate));

            taken.Add(candidate);
            seen.Add(candidate);
            names[i] = candidate;
        }

        return names;
    }

    internal static object ToPayload(QueryResult result)
    {
        var columns = UniqueColumnNames(result.Columns);
        var rows = result.Rows
            .Select(row =>
            {
                var dict = new Dictionary<string, object?>(columns.Count);
                for (var i = 0; i < columns.Count; i++)
                    dict[columns[i]] = row[i];
                return dict;
            })
            .ToList();

        return new
        {
            columns,
            rowCount = rows.Count,
            appliedRowCap = result.AppliedRowCap,
            truncated = result.Truncated,
            timedOut = result.TimedOut,
            timeoutMessage = result.TimeoutMessage,
            rowsBeforeTimeout = result.RowsBeforeTimeout,
            rows,
        };
    }

    internal static string Serialize(object payload) =>
        JsonSerializer.Serialize(payload, JsonOptions);
}

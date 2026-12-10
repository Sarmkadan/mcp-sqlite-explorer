using System;
using System.ComponentModel;
using ModelContextProtocol.Server;

namespace McpSqliteExplorer;

/// <summary>
/// MCP tool surface for schema exploration and analysis. Thin adapters over
/// <see cref="SqliteExplorer"/>, same shape as <see cref="SqliteTools"/>.
/// All operations are read‑only.
/// </summary>
[McpServerToolType]
public sealed class SqliteAnalysisTools
{
    // ------------------------------------------------------------------------
    // Private helpers – consolidate repeated validation and Guarded logic
    // ------------------------------------------------------------------------

    private static void ValidateExplorer(SqliteExplorer explorer)
    {
        ArgumentNullException.ThrowIfNull(explorer);
    }

    private static void ValidateString(string? value, string paramName)
    {
        ArgumentException.ThrowIfNullOrEmpty(value, paramName);
    }

    private static string Guarded(Func<object> payloadFactory) =>
        SqliteTools.Guarded(() => payloadFactory());

    // ------------------------------------------------------------------------
    // Public tool methods – behavior unchanged, now using helpers above
    // ------------------------------------------------------------------------

    [McpServerTool(Name = "list_indexes")]
    [Description("List the indexes on a table: name, uniqueness, origin (explicit, UNIQUE constraint or primary key), partial flag and indexed columns.")]
    public static string ListIndexes(
        SqliteExplorer explorer,
        [Description("Name of the table whose indexes to list.")] string table)
    {
        return Guarded(() =>
        {
            ValidateExplorer(explorer);
            ValidateString(table, nameof(table));
            var indexes = explorer.ListIndexes(table);
            return new { table, count = indexes.Count, indexes };
        });
    }

    [McpServerTool(Name = "list_foreign_keys")]
    [Description("List the foreign keys declared on a table: referencing column, referenced table/column, and ON UPDATE / ON DELETE actions.")]
    public static string ListForeignKeys(
        SqliteExplorer explorer,
        [Description("Name of the table whose foreign keys to list.")] string table)
    {
        return Guarded(() =>
        {
            ValidateExplorer(explorer);
            ValidateString(table, nameof(table));
            var foreignKeys = explorer.ListForeignKeys(table);
            return new { table, count = foreignKeys.Count, foreignKeys };
        });
    }

    [McpServerTool(Name = "foreign_key_graph")]
    [Description("Return every foreign-key relationship in the database as a flat edge list - the full relationship graph in one call.")]
    public static string ForeignKeyGraph(SqliteExplorer explorer)
    {
        return Guarded(() =>
        {
            ValidateExplorer(explorer);
            var edges = explorer.GetForeignKeyGraph();
            return new { count = edges.Count, edges };
        });
    }

    [McpServerTool(Name = "foreign_key_chain")]
    [Description("Walk the foreign-key graph outward from a table, in both directions (referenced and referencing), up to a maximum depth. Answers 'what is connected to this table?'.")]
    public static string ForeignKeyChain(
        SqliteExplorer explorer,
        [Description("Table to start from.")] string table,
        [Description("Maximum number of hops to follow (default 3).")] int maxDepth = 3)
    {
        return Guarded(() =>
        {
            ValidateExplorer(explorer);
            ValidateString(table, nameof(table));
            var hops = explorer.ExploreForeignKeyChain(table, maxDepth);
            return new { table, maxDepth, count = hops.Count, hops };
        });
    }

    [McpServerTool(Name = "generate_erd")]
    [Description("Render the whole schema as a Mermaid erDiagram: every table with typed columns (PK/FK markers) plus one relationship line per foreign key. Paste the output into any Mermaid renderer.")]
    public static string GenerateErd(SqliteExplorer explorer)
    {
        return Guarded(() =>
        {
            ValidateExplorer(explorer);
            return new { format = "mermaid", diagram = explorer.GenerateErd() };
        });
    }

    [McpServerTool(Name = "explain_query_plan")]
    [Description("Run EXPLAIN QUERY PLAN for a read‑only SELECT and return SQLite's plan tree (scans, index usage, join order) without executing the query.")]
    public static string ExplainQueryPlan(
        SqliteExplorer explorer,
        [Description("A single SELECT or WITH ... SELECT statement to explain.")] string sql)
    {
        return Guarded(() =>
        {
            ValidateExplorer(explorer);
            ValidateString(sql, nameof(sql));
            var plan = explorer.ExplainQueryPlan(sql);
            return new { sql, nodes = plan };
        });
    }

    [McpServerTool(Name = "profile_table")]
    [Description("Profile every column of a table: row count, null count and rate, distinct cardinality, min/max, and the most frequent values, computed in a single pass over the data. Tables larger than sampleRows are profiled from a leading sample instead of a full scan, with the result flagged as sampled. Text longer than 256 characters and blobs longer than 256 bytes are counted as non-null but excluded from min/max and value frequencies. The call fails with an error if it exceeds the server's query time budget.")]
    public static string ProfileTable(
        SqliteExplorer explorer,
        [Description("Name of the table to profile.")] string table,
        [Description("Row budget before switching to a sample instead of a full scan (default 100000, maximum 1000000).")] long sampleRows = SqliteExplorer.DefaultProfileSampleRows)
    {
        return Guarded(() =>
        {
            ValidateExplorer(explorer);
            ValidateString(table, nameof(table));
            return explorer.ProfileTable(table, sampleRows);
        });
    }

    [McpServerTool(Name = "table_stats")]
    [Description("Without a table: per‑table size overview (row count, column count, index count and on‑disk size estimate when the SQLite build exposes dbstat). With a table: that table's total row count and NULL count for each of its first 20 columns.")]
    public static string TableStatsOverview(
        SqliteExplorer explorer,
        [Description("Optional table or view name. Omit for the all-tables overview; provide it for the per-column NULL counts of that table.")] string? table = null)
    {
        return Guarded(() =>
        {
            ValidateExplorer(explorer);
            if (table is null)
            {
                var stats = explorer.GetTableStats();
                return new { count = stats.Count, tables = stats };
            }

            ValidateString(table, nameof(table));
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
    }

    [McpServerTool(Name = "suggest_indexes")]
    [Description("Analyse a SELECT's query plan for full table scans and suggest candidate CREATE INDEX statements for the un‑indexed columns the query touches. Suggestions are verified by running EXPLAIN QUERY PLAN on a scratch copy of the schema with the proposed index applied.")]
    public static string SuggestIndexes(
        SqliteExplorer explorer,
        [Description("A single SELECT or WITH ... SELECT statement to analyse.")] string sql) =>
        Guarded(() =>
        {
            ValidateExplorer(explorer);
            ValidateString(sql, nameof(sql));

            var suggestions = explorer.SuggestIndexes(sql);
            return new { sql, count = suggestions.Count, suggestions };
        });

    [McpServerTool(Name = "analyze_missing_indexes")]
    [Description("Check the WHERE clause of a SELECT for filtered columns that no index leads with (read from PRAGMA index_list and index_info) and suggest a single-column CREATE INDEX for each. Only the outer WHERE is analysed; subquery filters and comma-separated joins are not followed. Suggestions are not executed.")]
    public static string AnalyzeMissingIndexes(
        SqliteExplorer explorer,
        [Description("A single SELECT or WITH ... SELECT statement whose WHERE clause should be checked.")] string sql) =>
        Guarded(() =>
        {
            ValidateExplorer(explorer);
            ValidateString(sql, nameof(sql));

            var suggestions = explorer.AnalyzeMissingIndexes(sql);
            return new { sql, count = suggestions.Count, suggestions };
        });

    [McpServerTool(Name = "migration_history")]
    [Description("If this is an EF Core database, list the applied migrations from __EFMigrationsHistory (migration id and EF product version). Reports hasHistoryTable=false for non‑EF databases.")]
    public static string MigrationHistory(SqliteExplorer explorer) =>
        Guarded(() =>
        {
            ValidateExplorer(explorer);
            return explorer.GetMigrationHistory();
        });
}

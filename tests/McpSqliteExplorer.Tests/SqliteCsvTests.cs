using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace McpSqliteExplorer.Tests;

/// <summary>
/// Tests for <see cref="SqliteCsv"/>: RFC 4180 quoting, NULL/BLOB/REAL rendering, and the
/// footer lines for truncated or rejected exports.
/// </summary>
public sealed class SqliteCsvTests : IDisposable
{
    private readonly TestDatabase _db;
    private readonly SqliteExplorer _explorer;

    public SqliteCsvTests()
    {
        _db = new TestDatabase();
        _explorer = new SqliteExplorer(_db.Path);
    }

    public void Dispose()
    {
        _explorer.Dispose();
        _db.Dispose();
    }

    [Fact]
    public void Format_EmbeddedQuotes_AreQuotedAndDoubled()
    {
        var csv = SqliteTools.ExportQueryCsv(_explorer, @"SELECT 'say ""hi""' AS v");

        Assert.Equal("v\r\n\"say \"\"hi\"\"\"\r\n", csv);
    }

    [Fact]
    public void Format_EmbeddedCrLf_IsQuoted()
    {
        var csv = SqliteTools.ExportQueryCsv(_explorer, "SELECT 'a' || char(13,10) || 'b' AS v");

        Assert.Equal("v\r\n\"a\r\nb\"\r\n", csv);
    }

    [Fact]
    public void Format_HeaderWithComma_IsQuoted()
    {
        var csv = SqliteTools.ExportQueryCsv(_explorer, @"SELECT 1 AS ""a,b"", 2 AS c");

        Assert.Equal("\"a,b\",c\r\n1,2\r\n", csv);
    }

    [Fact]
    public void Format_NullAndEmptyString_BothRenderAsEmptyField()
    {
        // Known limitation: CSV has no NULL marker, so NULL and '' are indistinguishable in the output.
        // This test pins the current behaviour; changing it would be a format change for consumers.
        var result = new QueryResult(
            new[] { "a", "b", "c" },
            new List<IReadOnlyList<object?>> { new object?[] { null, string.Empty, "x" } },
            AppliedRowCap: 10,
            Truncated: false);

        var csv = SqliteCsv.Format(result);

        Assert.Equal("a,b,c\r\n,,x\r\n", csv);
    }

    [Fact]
    public void Format_RealValue_IsInvariantEvenUnderGermanCulture()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            var result = new QueryResult(
                new[] { "r" },
                new List<IReadOnlyList<object?>> { new object?[] { 1.5d } },
                AppliedRowCap: 10,
                Truncated: false);

            var csv = SqliteCsv.Format(result);

            Assert.Equal("r\r\n1.5\r\n", csv);
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }

    [Fact]
    public void ExportQueryCsv_BlobValue_IsBase64()
    {
        var csv = SqliteTools.ExportQueryCsv(_explorer, "SELECT X'48656C6C6F' AS b");

        Assert.Equal("b\r\nSGVsbG8=\r\n", csv);
    }

    [Fact]
    public void ExportQueryCsv_ResultAtExportCap_AppendsTruncatedFooter()
    {
        const string sql =
            "WITH RECURSIVE c(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM c WHERE n < 10001) SELECT n FROM c";

        var csv = SqliteTools.ExportQueryCsv(_explorer, sql);

        Assert.StartsWith("n\r\n1\r\n2\r\n", csv, StringComparison.Ordinal);
        Assert.EndsWith(
            "10000\r\n# truncated: returned the first 10000 rows (export cap 10000); narrow the query or add a WHERE clause to see the rest.\r\n",
            csv,
            StringComparison.Ordinal);
    }

    [Fact]
    public void ExportQueryCsv_ResultBelowExportCap_HasNoFooter()
    {
        var csv = SqliteTools.ExportQueryCsv(_explorer, "WITH RECURSIVE c(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM c WHERE n < 10000) SELECT n FROM c");

        Assert.DoesNotContain("# ", csv, StringComparison.Ordinal);
        Assert.EndsWith("10000\r\n", csv, StringComparison.Ordinal);
    }

    [Fact]
    public void ExportQueryCsv_DeleteStatement_ReturnsJsonErrorAndLeavesDataIntact()
    {
        var payload = SqliteTools.ExportQueryCsv(_explorer, "DELETE FROM authors");

        using var doc = JsonDocument.Parse(payload);
        Assert.True(doc.RootElement.TryGetProperty("error", out var error));
        Assert.False(string.IsNullOrWhiteSpace(error.GetString()));

        var count = SqliteTools.ExportQueryCsv(_explorer, "SELECT COUNT(*) AS n FROM authors");
        Assert.Equal("n\r\n3\r\n", count);
    }
}

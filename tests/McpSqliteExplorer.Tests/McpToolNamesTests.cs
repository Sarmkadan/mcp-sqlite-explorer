using System.Linq;
using System.Reflection;
using ModelContextProtocol.Server;
using Xunit;

namespace McpSqliteExplorer.Tests;

/// <summary>
/// Guards the MCP tool surface: <c>WithToolsFromAssembly()</c> registers every
/// <see cref="McpServerToolAttribute"/> method in the assembly, so two methods
/// sharing a name would collide at registration.
/// </summary>
public sealed class McpToolNamesTests
{
    [Fact]
    public void EveryMcpToolName_IsUniqueAcrossAssembly()
    {
        var names = typeof(SqliteTools).Assembly
            .GetTypes()
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .SelectMany(method => method.GetCustomAttributes<McpServerToolAttribute>())
            .Select(attribute => attribute.Name)
            .ToList();

        Assert.NotEmpty(names);

        var duplicates = names
            .GroupBy(name => name, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => $"{group.Key} (x{group.Count()})")
            .ToList();

        Assert.Empty(duplicates);
    }
}

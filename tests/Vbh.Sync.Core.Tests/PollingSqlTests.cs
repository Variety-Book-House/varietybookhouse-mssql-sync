using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Vbh.Sync.Core;
using Xunit;

namespace Vbh.Sync.Core.Tests;

/// <summary>The SQL text polling mode sends: read-only, and the hash is the view's body.</summary>
public class PollingSqlTests
{
    private static readonly string[] AllStatements =
    {
        PollingSql.ProbeSql, PollingSql.FullHashSql, PollingSql.WritePermissionSql, PollingSql.InfoSql,
    };

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "VbhSync.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }

    private static string Normalise(string sql) => Regex.Replace(sql, @"\s+", " ").Trim();

    [Fact]
    public void Every_statement_is_a_plain_select_with_no_write_keyword()
    {
        var forbidden = new Regex(@"\b(INSERT|UPDATE|DELETE|MERGE|TRUNCATE|CREATE|ALTER|DROP|EXEC|EXECUTE|GRANT|REVOKE|DENY|BACKUP|RESTORE|INTO|BEGIN|COMMIT|ROLLBACK|WAITFOR|RECEIVE|SEND|OPENROWSET|OPENQUERY|xp_\w+|sp_\w+)\b", RegexOptions.IgnoreCase);
        foreach (var sql in AllStatements)
        {
            // Only SET options (per connection) may precede the SELECT.
            // string literals (such as the permission names HAS_PERMS_BY_NAME takes) are data, not statements
            var body = Regex.Replace(sql.Substring(sql.IndexOf("SELECT", StringComparison.Ordinal)), @"N?'[^']*'", "''");
            var prefix = sql.Substring(0, sql.IndexOf("SELECT", StringComparison.Ordinal));
            Assert.Matches(@"^(SET (NOCOUNT ON|DEADLOCK_PRIORITY LOW|LOCK_TIMEOUT \d+); ?)+$", prefix.Trim());
            Assert.False(forbidden.IsMatch(body), "write keyword in: " + Normalise(body));
            Assert.DoesNotContain("#", body);      // no temp tables
            Assert.DoesNotContain("--", body);
        }
    }

    [Fact]
    public void Only_the_five_billing_tables_are_touched()
    {
        var allowed = new[] { "product_info", "admin_stock", "publication_master", "subjaect_master", "author_master" };
        foreach (var sql in AllStatements)
        {
            foreach (Match m in Regex.Matches(sql, @"\b(?:FROM|JOIN)\s+([\w\.\(]+)", RegexOptions.IgnoreCase))
            {
                var name = m.Groups[1].Value.ToLowerInvariant();
                if (name.StartsWith("(")) continue;   // a derived table
                Assert.StartsWith("dbo.", name);
                Assert.Contains(name.Substring(4), allowed);
            }
            Assert.DoesNotContain("VBH_", sql);
        }
    }

    [Fact]
    public void Statements_use_only_functions_that_exist_on_sql_server_2008_r2()
    {
        foreach (var sql in AllStatements)
            Assert.False(Regex.IsMatch(sql, @"\b(IIF|CONCAT|FORMAT|TRY_CAST|TRY_CONVERT|TRY_PARSE|PARSE|STRING_AGG|STRING_SPLIT|THROW|CHOOSE|EOMONTH|OFFSET)\b", RegexOptions.IgnoreCase), sql);
    }

    [Fact]
    public void The_probe_covers_the_tables_the_hash_reads()
    {
        foreach (var t in new[] { "dbo.Product_Info", "dbo.Admin_Stock", "dbo.Publication_Master", "dbo.Subjaect_Master", "dbo.Author_Master" })
        {
            Assert.Contains(t, PollingSql.ProbeSql);
            Assert.Contains(t, PollingSql.FullHashSql);
        }
        foreach (var col in new[] { "Product_Title", "Product_Barcode", "Pro_MRP", "Qty", "Publication", "Subjaect", "Author" })
            Assert.Contains(col, PollingSql.ProbeSql);
    }

    [Fact]
    public void The_hash_select_is_the_body_of_the_view_in_install_sql()
    {
        var install = File.ReadAllText(Path.Combine(Root(), "sql", "install.sql"));
        var start = install.IndexOf("ALTER VIEW dbo.VBH_Product_Hash", StringComparison.Ordinal);
        Assert.True(start > 0, "view definition not found in install.sql");
        var afterAs = install.IndexOf("AS", start, StringComparison.Ordinal) + 2;
        var end = install.IndexOf("\nGO", afterAs, StringComparison.Ordinal);
        var viewBody = Normalise(install.Substring(afterAs, end - afterAs)).TrimEnd(';').Trim();

        Assert.Equal(viewBody, Normalise(PollingSql.FullHashSelect));
        Assert.Equal(Normalise(PollingSql.FullHashSelect), Normalise(PollingSql.FullHashSql.Substring(PollingSql.SessionPrefix.Length)).Replace(" OPTION (MAXDOP 1);", ""));
    }

    [Fact]
    public void The_full_pass_filters_unusable_barcodes_like_the_view()
    {
        Assert.Contains("NOT IN ('', '0')", PollingSql.FullHashSelect);
        Assert.Contains("GROUP BY x.Product_ID", PollingSql.FullHashSelect);
        Assert.Contains("CHAR(31)", PollingSql.FullHashSelect);
    }
}

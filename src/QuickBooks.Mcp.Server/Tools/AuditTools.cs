using System.ComponentModel;
using System.Globalization;
using ModelContextProtocol.Server;
using QuickBooks.Mcp.Core.Audit;
using QuickBooks.Mcp.Core.Session;
using QuickBooks.Mcp.Server.Writes;

namespace QuickBooks.Mcp.Server.Tools;

/// <summary>Automated internal audit over a period (see docs/AUDIT-SPEC.md).</summary>
[McpServerToolType]
public sealed class AuditTools(IQbClient qb)
{
    /// <summary>Runs the audit checks.</summary>
    [McpServerTool(Name = "get_audit_review", ReadOnly = true)]
    [Description("Run internal-audit checks over a period (suspense accounts, duplicate bills, deleted or closed-period entries, negative and round amounts...) and return findings ranked by severity with the documents involved. Read only.")]
    public Task<string> GetAuditReview(
        [Description("Period start (yyyy-MM-dd).")] string from,
        [Description("Period end (yyyy-MM-dd); balances are as of this date.")] string to,
        [Description("Only these checks; default all. Unknown names return the list.")] string[]? checks = null,
        [Description("high, medium, low (default) or info.")] string? minSeverity = null,
        [Description("Findings per page (default 100, max 500).")] int? maxResults = null,
        [Description("next_cursor from a previous call.")] string? cursor = null,
        CancellationToken cancellationToken = default) =>
        ToolErrors.RunAsync(async () =>
        {
            var context = new AuditContext(qb, ParseDate(from, "from"), ParseDate(to, "to"),
                new AuditOptions { TxnDelTypes = WriteSchema.Instance.TxnDelTypes });
            var report = await AuditRunner.RunAsync(context, checks, AuditRunner.ParseSeverity(minSeverity), maxResults ?? 100, cursor, cancellationToken);
            return report.ToJsonString(new() { WriteIndented = true });
        });

    private static DateOnly ParseDate(string text, string name) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d
            : throw new ArgumentException($"{name} must be a date in yyyy-MM-dd form, not '{text}'.");
}

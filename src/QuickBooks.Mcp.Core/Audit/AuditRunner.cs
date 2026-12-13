using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using QuickBooks.Mcp.Core.QbXml;

namespace QuickBooks.Mcp.Core.Audit;

/// <summary>Runs the selected checks over one period and returns a sorted, paged report.</summary>
public static class AuditRunner
{
    /// <summary>Every check, in the order they run. Phase 1 of the audit specification (docs/AUDIT-SPEC.md).</summary>
    public static IReadOnlyList<IAuditCheck> All { get; } =
    [
        new AuditTrailDisabledCheck(),
        new ClosedPeriodChangesCheck(),
        new SuspenseAccountsCheck(),
        new NegativeBalancesCheck(),
        new DuplicateBillsCheck(),
        new DeletedTransactionsCheck(),
        new RoundAmountsCheck(),
    ];

    /// <summary>
    /// Runs <paramref name="checkIds"/> (all when null or empty) and returns
    /// <c>{ period, checks_run, checks_skipped, summary, findings, next_cursor }</c>.
    /// A check that fails is reported in <c>checks_skipped</c> with the reason; the others still run.
    /// </summary>
    public static async Task<JsonObject> RunAsync(
        AuditContext context,
        IReadOnlyList<string>? checkIds,
        AuditSeverity minSeverity,
        int maxResults,
        string? cursor,
        CancellationToken cancellationToken = default)
    {
        var selected = Select(checkIds);
        var skip = 0;
        if (cursor is not null && !int.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out skip))
            throw new ArgumentException("cursor must be the next_cursor value from a previous call.");

        var findings = new List<AuditFinding>();
        var run = new JsonArray();
        var skipped = new JsonArray();
        foreach (var check in selected)
        {
            try
            {
                findings.AddRange(await check.RunAsync(context, cancellationToken));
                run.Add(check.Id);
            }
            catch (Exception ex) when (ex is AuditCheckSkippedException or QbException or InvalidOperationException or FormatException or COMException)
            {
                skipped.Add(new JsonObject { ["check"] = check.Id, ["reason"] = ex.Message });
            }
        }

        var kept = findings
            .Where(f => f.Severity <= minSeverity)
            .OrderBy(f => f.Severity)
            .ThenByDescending(f => Math.Abs(f.Amount ?? 0m))
            .ThenBy(f => f.Check, StringComparer.Ordinal)
            .ThenBy(f => f.Detail, StringComparer.Ordinal)
            .ToList();
        var size = Math.Clamp(maxResults, 1, 500);
        var page = kept.Skip(skip).Take(size).ToList();

        return new JsonObject
        {
            ["period"] = new JsonObject { ["from"] = AuditContext.Iso(context.From), ["to"] = context.AsOf },
            ["checks_run"] = run,
            ["checks_skipped"] = skipped,
            ["summary"] = new JsonObject
            {
                ["high"] = kept.Count(f => f.Severity == AuditSeverity.High),
                ["medium"] = kept.Count(f => f.Severity == AuditSeverity.Medium),
                ["low"] = kept.Count(f => f.Severity == AuditSeverity.Low),
                ["info"] = kept.Count(f => f.Severity == AuditSeverity.Info),
            },
            ["findings"] = new JsonArray(page.Select((f, i) => (JsonNode)ToJson(f, skip + i + 1)).ToArray()),
            ["next_cursor"] = skip + page.Count < kept.Count ? (skip + page.Count).ToString(CultureInfo.InvariantCulture) : null,
        };
    }

    /// <summary>Resolves check ids, refusing unknown ones with the list of valid ids.</summary>
    public static IReadOnlyList<IAuditCheck> Select(IReadOnlyList<string>? checkIds)
    {
        if (checkIds is null || checkIds.Count == 0) return All;
        return checkIds.Select(id => All.FirstOrDefault(c => c.Id.Equals(id.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"Unknown check '{id}'. Use: {string.Join(", ", All.Select(c => c.Id))}."))
            .Distinct()
            .ToList();
    }

    /// <summary>Parses high, medium, low or info.</summary>
    public static AuditSeverity ParseSeverity(string? text) => (text ?? "low").Trim().ToLowerInvariant() switch
    {
        "high" => AuditSeverity.High,
        "medium" => AuditSeverity.Medium,
        "low" => AuditSeverity.Low,
        "info" => AuditSeverity.Info,
        _ => throw new ArgumentException("minSeverity must be high, medium, low or info."),
    };

    private static JsonObject ToJson(AuditFinding f, int number) => new()
    {
        ["id"] = $"{f.Check}-{number.ToString("000", CultureInfo.InvariantCulture)}",
        ["check"] = f.Check,
        ["severity"] = f.Severity.ToString().ToLowerInvariant(),
        ["title"] = TextSanitizer.Clean(f.Title),
        ["detail"] = TextSanitizer.Clean(f.Detail),
        ["amount"] = f.Amount,
        ["currency"] = f.Currency,
        ["as_of"] = f.AsOf,
        ["data_basis"] = f.Basis.ToString().ToLowerInvariant(),
        ["evidence"] = new JsonArray(f.Evidence.Select(e => (JsonNode)new JsonObject
        {
            ["txnType"] = e.TxnType,
            ["txnId"] = e.TxnId,
            ["refNumber"] = e.RefNumber,
            ["date"] = e.Date,
        }).ToArray()),
        ["suggested_action"] = f.SuggestedAction,
    };
}

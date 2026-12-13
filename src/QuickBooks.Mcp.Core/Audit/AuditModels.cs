namespace QuickBooks.Mcp.Core.Audit;

/// <summary>How serious a finding is; the order is the sort order of the report.</summary>
public enum AuditSeverity
{
    /// <summary>Likely error or control failure; look at it first.</summary>
    High,

    /// <summary>Worth checking.</summary>
    Medium,

    /// <summary>Unusual but often legitimate.</summary>
    Low,

    /// <summary>Context, not a problem.</summary>
    Info,
}

/// <summary>Whether a finding describes the books as of the period end or as they are now.</summary>
public enum DataBasis
{
    /// <summary>Values as of the audit period's end date.</summary>
    Historical,

    /// <summary>Values as they were when the audit ran (only some data exists no other way).</summary>
    Current,
}

/// <summary>One source document behind a finding.</summary>
/// <param name="TxnType">Transaction type, e.g. Bill, Check, JournalEntry; or "Account" / "Preference".</param>
/// <param name="TxnId">QuickBooks TxnID (or ListID for list records), usable with open_in_quickbooks.</param>
/// <param name="RefNumber">The document number, if any.</param>
/// <param name="Date">Transaction date (yyyy-MM-dd), if any.</param>
public sealed record AuditEvidence(string TxnType, string? TxnId, string? RefNumber, string? Date);

/// <summary>One audit finding.</summary>
/// <param name="Check">Stable id of the check that produced it, e.g. <c>duplicates</c>.</param>
/// <param name="Severity">How serious it is.</param>
/// <param name="Title">One-line summary.</param>
/// <param name="Detail">The specifics (names, amounts, dates).</param>
/// <param name="Amount">Amount concerned, or null when unknown (deleted transactions carry none).</param>
/// <param name="Currency">Currency of <paramref name="Amount"/>; null means the home currency.</param>
/// <param name="AsOf">Date (or time) the data describes.</param>
/// <param name="Basis">Historical (as of the period end) or current (as of the audit run).</param>
/// <param name="Evidence">Every document involved.</param>
/// <param name="SuggestedAction">What a person should do next; never an automatic correction.</param>
public sealed record AuditFinding(
    string Check,
    AuditSeverity Severity,
    string Title,
    string Detail,
    decimal? Amount,
    string? Currency,
    string AsOf,
    DataBasis Basis,
    IReadOnlyList<AuditEvidence> Evidence,
    string SuggestedAction);

/// <summary>Thresholds and word lists for the checks. Defaults suit a small HTG/USD company.</summary>
public sealed class AuditOptions
{
    /// <summary>Amounts at or above this are candidates for the round-amount check.</summary>
    public decimal RoundAmountMin { get; init; } = 1000m;

    /// <summary>An amount is "round" when it is a multiple of this.</summary>
    public decimal RoundAmountMultiple { get; init; } = 100m;

    /// <summary>How far back to look for an earlier copy of a vendor bill.</summary>
    public int DuplicateLookbackMonths { get; init; } = 12;

    /// <summary>Account-name fragments (English and French, lower case) of accounts that should be empty.</summary>
    public IReadOnlyList<string> SuspenseKeywords { get; init; } =
    [
        "undeposited", "opening balance equity", "uncategorized", "ask my accountant", "suspense",
        "fonds non déposés", "fonds non deposes", "capitaux propres d'ouverture", "non catégoris", "non categoris", "attente",
    ];

    /// <summary>Transaction types to ask TxnDeletedQuery about (the server fills this from the qbXML schema).</summary>
    public IReadOnlyList<string> TxnDelTypes { get; init; } = [];
}

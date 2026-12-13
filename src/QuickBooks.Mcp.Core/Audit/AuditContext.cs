using System.Globalization;
using System.Xml.Linq;
using QuickBooks.Mcp.Core.QbXml;
using QuickBooks.Mcp.Core.Session;

namespace QuickBooks.Mcp.Core.Audit;

/// <summary>A chart-of-accounts entry.</summary>
/// <param name="ListId">QuickBooks ListID.</param>
/// <param name="FullName">Full account name (Parent:Child).</param>
/// <param name="AccountType">qbXML account type, e.g. Bank, OtherCurrentAsset, Equity.</param>
public sealed record AuditAccount(string? ListId, string FullName, string AccountType);

/// <summary>The data common to every transaction, as TransactionQuery returns it.</summary>
/// <param name="TxnType">Transaction type.</param>
/// <param name="TxnId">TxnID.</param>
/// <param name="TxnDate">Transaction date.</param>
/// <param name="TimeCreated">When it was entered.</param>
/// <param name="TimeModified">When it was last changed.</param>
/// <param name="EntityName">Customer, vendor, employee or other name, if any.</param>
/// <param name="RefNumber">Document number, if any.</param>
/// <param name="Amount">Amount in the transaction's currency.</param>
/// <param name="Currency">Currency name for foreign-currency transactions; null for the home currency.</param>
public sealed record AuditTxn(
    string TxnType, string? TxnId, DateOnly? TxnDate, DateTime? TimeCreated, DateTime? TimeModified,
    string? EntityName, string? RefNumber, decimal? Amount, string? Currency);

/// <summary>A trial balance line as of the period end; positive is a debit balance.</summary>
/// <param name="Account">Account full name as the report shows it.</param>
/// <param name="Balance">Debit minus credit.</param>
public sealed record AuditBalance(string Account, decimal Balance);

/// <summary>
/// What every check shares: the period and lazily loaded data, each read from QuickBooks at most once per audit.
/// Balances come from reports dated at <see cref="To"/>, never from list balances, which are today's.
/// </summary>
public sealed class AuditContext(IQbClient qb, DateOnly from, DateOnly to, AuditOptions? options = null)
{
    private XElement? _preferences;
    private IReadOnlyList<AuditAccount>? _accounts;
    private IReadOnlyList<AuditTxn>? _transactions;
    private IReadOnlyList<AuditBalance>? _trialBalance;

    /// <summary>The QuickBooks client (read-only when the audit lock is on).</summary>
    public IQbClient Qb { get; } = qb;

    /// <summary>First day of the audited period.</summary>
    public DateOnly From { get; } = from <= to ? from : throw new ArgumentException("from must be on or before to.");

    /// <summary>Last day of the audited period; historical findings are as of this date.</summary>
    public DateOnly To { get; } = to;

    /// <summary>Thresholds and word lists.</summary>
    public AuditOptions Options { get; } = options ?? new AuditOptions();

    /// <summary><see cref="To"/> as yyyy-MM-dd.</summary>
    public string AsOf => Iso(To);

    /// <summary>Formats a date as yyyy-MM-dd.</summary>
    public static string Iso(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>The PreferencesRet element.</summary>
    public async Task<XElement?> PreferencesAsync(CancellationToken cancellationToken)
    {
        if (_preferences is not null) return _preferences;
        var response = await Qb.SendAsync("PreferencesQueryRq", cancellationToken: cancellationToken);
        return _preferences = response.Records.FirstOrDefault(r => r.Name.LocalName == "PreferencesRet");
    }

    /// <summary>The whole chart of accounts, inactive accounts included (types only; balances come from <see cref="TrialBalanceAsync"/>).</summary>
    public async Task<IReadOnlyList<AuditAccount>> AccountsAsync(CancellationToken cancellationToken)
    {
        if (_accounts is not null) return _accounts;
        var response = await Qb.SendAsync("AccountQueryRq",
        [
            new XElement("ActiveStatus", "All"),
            new XElement("IncludeRetElement", "ListID"),
            new XElement("IncludeRetElement", "FullName"),
            new XElement("IncludeRetElement", "AccountType"),
        ], cancellationToken);
        return _accounts = response.Records
            .Select(a => new AuditAccount((string?)a.Element("ListID"), (string?)a.Element("FullName") ?? "", (string?)a.Element("AccountType") ?? ""))
            .Where(a => a.FullName.Length > 0)
            .ToList();
    }

    /// <summary>Every transaction dated in the period (summary level: one row per transaction).</summary>
    public async Task<IReadOnlyList<AuditTxn>> TransactionsAsync(CancellationToken cancellationToken) =>
        _transactions ??= await QueryTransactionsAsync(dated: (From, To), modified: null, cancellationToken);

    /// <summary>Transactions dated in <paramref name="dated"/>, optionally only those last modified within <paramref name="modified"/>.</summary>
    public async Task<IReadOnlyList<AuditTxn>> QueryTransactionsAsync(
        (DateOnly From, DateOnly To) dated, (DateTime From, DateTime To)? modified, CancellationToken cancellationToken)
    {
        var children = new List<XElement>();
        if (modified is { } m)
            children.Add(new XElement("TransactionModifiedDateRangeFilter",
                new XElement("FromModifiedDate", Stamp(m.From)),
                new XElement("ToModifiedDate", Stamp(m.To))));
        children.Add(new XElement("TransactionDateRangeFilter",
            new XElement("FromTxnDate", Iso(dated.From)),
            new XElement("ToTxnDate", Iso(dated.To))));
        var response = await Qb.SendAsync("TransactionQueryRq", children, cancellationToken);
        return response.Records.Where(r => r.Name.LocalName == "TransactionRet").Select(ParseTxn).ToList();
    }

    /// <summary>Trial balance as of <see cref="To"/> (balance sheet accounts cumulative, income and expense accounts for the fiscal year to date).</summary>
    public async Task<IReadOnlyList<AuditBalance>> TrialBalanceAsync(CancellationToken cancellationToken)
    {
        if (_trialBalance is not null) return _trialBalance;
        var response = await Qb.SendAsync("GeneralSummaryReportQueryRq",
        [
            new XElement("GeneralSummaryReportType", "TrialBalance"),
            new XElement("ReportPeriod", new XElement("FromReportDate", Iso(From)), new XElement("ToReportDate", Iso(To))),
        ], cancellationToken);
        var report = response.Records.FirstOrDefault(r => r.Name.LocalName == "ReportRet")
            ?? throw new InvalidOperationException("QuickBooks returned no trial balance.");
        return _trialBalance = ParseTrialBalance(report);
    }

    /// <summary>Reads Debit and Credit columns by title or type (both spellings appear across QuickBooks versions).</summary>
    public static IReadOnlyList<AuditBalance> ParseTrialBalance(XElement report)
    {
        int? Column(string word) => report.Elements("ColDesc")
            .Where(c => string.Equals((string?)c.Element("ColType"), word, StringComparison.OrdinalIgnoreCase)
                || c.Elements("ColTitle").Any(t => string.Equals(((string?)t.Attribute("value"))?.Trim(), word, StringComparison.OrdinalIgnoreCase)))
            .Select(c => (int?)c.Attribute("colID"))
            .FirstOrDefault();
        var debit = Column("Debit");
        var credit = Column("Credit");
        if (debit is null && credit is null) throw new InvalidOperationException("The trial balance has no Debit or Credit column.");

        decimal Value(XElement row, int? col) =>
            col is null ? 0m : Money(row.Elements("ColData").FirstOrDefault(d => (int?)d.Attribute("colID") == col)?.Attribute("value")?.Value) ?? 0m;

        return (report.Element("ReportData")?.Elements("DataRow") ?? [])
            .Select(row => new AuditBalance(
                TextSanitizer.Clean((string?)row.Element("RowData")?.Attribute("value") ?? ""),
                Value(row, debit) - Value(row, credit)))
            .Where(b => b.Account.Length > 0)
            .ToList();
    }

    /// <summary>Parses a TransactionRet (or any *Ret with the same common fields).</summary>
    public static AuditTxn ParseTxn(XElement r) => new(
        (string?)r.Element("TxnType") ?? r.Name.LocalName.Replace("Ret", "", StringComparison.Ordinal),
        (string?)r.Element("TxnID"),
        DateOnly.TryParse((string?)r.Element("TxnDate"), CultureInfo.InvariantCulture, out var d) ? d : null,
        Time((string?)r.Element("TimeCreated")),
        Time((string?)r.Element("TimeModified")),
        Text(r.Element("EntityRef")?.Element("FullName") ?? r.Element("VendorRef")?.Element("FullName")),
        Text(r.Element("RefNumber")),
        Money((string?)r.Element("Amount") ?? (string?)r.Element("AmountDue")),
        Text(r.Element("CurrencyRef")?.Element("FullName")));

    /// <summary>Parses a qbXML amount; null when absent or unreadable.</summary>
    public static decimal? Money(string? text) =>
        decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? v : null;

    // QuickBooks timestamps carry a UTC offset; the local clock time is what the closing date is compared with.
    private static DateTime? Time(string? text) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t.DateTime : null;

    private static string Stamp(DateTime t) => t.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);

    private static string? Text(XElement? e) => e is null ? null : TextSanitizer.Clean(e.Value);
}

using System.Xml.Linq;
using QuickBooks.Mcp.Core.Audit;
using QuickBooks.Mcp.Core.Session;

namespace QuickBooks.Mcp.Core.Tests;

public class AuditTests
{
    /// <summary>Answers each request name with a canned body and records every request (all must pass the audit lock).</summary>
    private sealed class FakeQb(Dictionary<string, string> bodies) : IQbClient
    {
        public List<XDocument> Requests { get; } = [];

        public Task<string> SendAsync(Func<string, string> buildRequest, CancellationToken cancellationToken = default)
        {
            var xml = buildRequest("16.0");
            ReadOnlyQbClient.EnsureReadOnly(xml);
            var doc = XDocument.Parse(xml);
            Requests.Add(doc);
            var name = doc.Root!.Element("QBXMLMsgsRq")!.Elements().First().Name.LocalName;
            var rs = name[..^2] + "Rs";
            var body = bodies.TryGetValue(name, out var b) ? b : "";
            var code = body.Length == 0 ? "1" : "0";
            return Task.FromResult($"<?xml version=\"1.0\"?><QBXML><QBXMLMsgsRs><{rs} requestID=\"1\" statusCode=\"{code}\" statusSeverity=\"Info\" statusMessage=\"ok\">{body}</{rs}></QBXMLMsgsRs></QBXML>");
        }

        public XElement Sent(string name) =>
            Requests.Select(r => r.Root!.Element("QBXMLMsgsRq")!.Elements().First()).First(e => e.Name.LocalName == name);
    }

    private static readonly DateOnly Nov1 = new(2026, 11, 1);
    private static readonly DateOnly Nov30 = new(2026, 11, 30);

    private static AuditContext Context(FakeQb qb, AuditOptions? options = null) => new(qb, Nov1, Nov30, options);

    private static string Prefs(string? closingDate, string auditTrail = "true") =>
        $"<PreferencesRet><AccountingPreferences><IsUsingAuditTrail>{auditTrail}</IsUsingAuditTrail>"
        + (closingDate is null ? "" : $"<ClosingDate>{closingDate}</ClosingDate>")
        + "</AccountingPreferences></PreferencesRet>";

    private static string TrialBalance(params (string Account, string Debit, string Credit)[] rows) =>
        "<ReportRet><ReportTitle>Trial Balance</ReportTitle>"
        + "<ColDesc colID=\"1\" dataType=\"STR255TYPE\"><ColTitle titleRow=\"1\" value=\"\"/><ColType>Label</ColType></ColDesc>"
        + "<ColDesc colID=\"2\" dataType=\"AMTTYPE\"><ColTitle titleRow=\"1\" value=\"Debit\"/><ColType>Debit</ColType></ColDesc>"
        + "<ColDesc colID=\"3\" dataType=\"AMTTYPE\"><ColTitle titleRow=\"1\" value=\"Credit\"/><ColType>Credit</ColType></ColDesc>"
        + "<ReportData>"
        + string.Concat(rows.Select((r, i) =>
            $"<DataRow rowNumber=\"{i + 1}\"><RowData rowType=\"account\" value=\"{r.Account}\"/>"
            + (r.Debit.Length > 0 ? $"<ColData colID=\"2\" value=\"{r.Debit}\"/>" : "")
            + (r.Credit.Length > 0 ? $"<ColData colID=\"3\" value=\"{r.Credit}\"/>" : "")
            + "</DataRow>"))
        + "<TotalRow><RowData rowType=\"total\" value=\"TOTAL\"/></TotalRow></ReportData></ReportRet>";

    private static string Bill(string id, string date, string vendor, string? reference, string amount) =>
        $"<BillRet><TxnID>{id}</TxnID><TxnDate>{date}</TxnDate><VendorRef><FullName>{vendor}</FullName></VendorRef>"
        + (reference is null ? "" : $"<RefNumber>{reference}</RefNumber>")
        + $"<AmountDue>{amount}</AmountDue></BillRet>";

    private static string Txn(string type, string id, string date, string amount, string created = "2026-11-02T10:00:00-05:00", string? modified = null) =>
        $"<TransactionRet><TxnID>{id}</TxnID><TxnType>{type}</TxnType><TxnDate>{date}</TxnDate>"
        + $"<TimeCreated>{created}</TimeCreated><TimeModified>{modified ?? created}</TimeModified>"
        + $"<EntityRef><FullName>Digicel</FullName></EntityRef><RefNumber>{id}</RefNumber><Amount>{amount}</Amount></TransactionRet>";

    [Fact]
    public async Task Duplicate_bills_are_found_across_the_lookback_window_and_reported_once()
    {
        var qb = new FakeQb(new()
        {
            ["BillQueryRq"] = Bill("A-1", "2026-10-07", "Digicel", "F-88", "5000.00")
                + Bill("A-2", "2026-11-07", "Digicel", "f 88", "5000.00")
                + Bill("A-3", "2026-11-08", "Digicel", null, "5000.00")
                + Bill("A-4", "2026-11-08", "EDH", "F-88", "300.00"),
        });

        var findings = await new DuplicateBillsCheck().RunAsync(Context(qb), default);

        var f = Assert.Single(findings);
        Assert.Equal(AuditSeverity.High, f.Severity);
        Assert.Equal(["A-1", "A-2"], f.Evidence.Select(e => e.TxnId));
        Assert.Equal("2025-11-01", (string?)qb.Sent("BillQueryRq").Element("TxnDateRangeFilter")!.Element("FromTxnDate"));
    }

    [Fact]
    public async Task Duplicates_entirely_before_the_period_are_not_reported_again()
    {
        var qb = new FakeQb(new()
        {
            ["BillQueryRq"] = Bill("A-1", "2026-09-07", "Digicel", "F-88", "5000.00") + Bill("A-2", "2026-10-07", "Digicel", "F-88", "5000.00"),
        });

        Assert.Empty(await new DuplicateBillsCheck().RunAsync(Context(qb), default));
    }

    [Fact]
    public async Task Suspense_accounts_use_the_trial_balance_at_the_period_end_in_english_and_french()
    {
        var qb = new FakeQb(new()
        {
            ["GeneralSummaryReportQueryRq"] = TrialBalance(
                ("Undeposited Funds", "3400.00", ""),
                ("Fonds non déposés HTG", "", "125.50"),
                ("Opening Balance Equity", "", ""),
                ("Banque Unibank USD", "48250.00", "")),
        });

        var findings = await new SuspenseAccountsCheck().RunAsync(Context(qb), default);

        Assert.Equal(["Undeposited Funds", "Fonds non déposés HTG"], findings.Select(f => f.Evidence[0].RefNumber));
        Assert.Equal(-125.50m, findings[1].Amount);
        Assert.All(findings, f => Assert.Equal(DataBasis.Historical, f.Basis));
        Assert.Equal("2026-11-30", (string?)qb.Sent("GeneralSummaryReportQueryRq").Element("ReportPeriod")!.Element("ToReportDate"));
    }

    [Fact]
    public async Task Negative_balances_only_flag_asset_accounts_and_skip_accumulated_depreciation()
    {
        var qb = new FakeQb(new()
        {
            ["GeneralSummaryReportQueryRq"] = TrialBalance(("Banque Unibank USD", "", "200.00"), ("Accumulated Depreciation", "", "900.00"), ("Accounts Payable", "", "500.00")),
            ["AccountQueryRq"] = "<AccountRet><ListID>1</ListID><FullName>Banque Unibank USD</FullName><AccountType>Bank</AccountType></AccountRet>"
                + "<AccountRet><ListID>2</ListID><FullName>Fixed Assets:Accumulated Depreciation</FullName><AccountType>FixedAsset</AccountType></AccountRet>"
                + "<AccountRet><ListID>3</ListID><FullName>Accounts Payable</FullName><AccountType>AccountsPayable</AccountType></AccountRet>",
        });

        var f = Assert.Single(await new NegativeBalancesCheck().RunAsync(Context(qb), default));

        Assert.Equal("Banque Unibank USD", f.Evidence[0].RefNumber);
        Assert.Equal(-200m, f.Amount);
    }

    [Fact]
    public async Task Deleted_transactions_have_no_amount()
    {
        var qb = new FakeQb(new()
        {
            ["TxnDeletedQueryRq"] = "<TxnDeletedRet><TxnDelType>Invoice</TxnDelType><TxnID>1A-9</TxnID><TimeDeleted>2026-11-10T10:00:00</TimeDeleted><RefNumber>1009</RefNumber></TxnDeletedRet>",
        });

        var f = Assert.Single(await new DeletedTransactionsCheck().RunAsync(Context(qb, new AuditOptions { TxnDelTypes = ["Invoice", "Bill"] }), default));

        Assert.Null(f.Amount);
        Assert.Equal(AuditSeverity.Medium, f.Severity);
        Assert.Equal(["Invoice", "Bill"], qb.Sent("TxnDeletedQueryRq").Elements("TxnDelType").Select(e => e.Value));
    }

    [Fact]
    public async Task No_closing_date_is_itself_a_high_finding()
    {
        var qb = new FakeQb(new() { ["PreferencesQueryRq"] = Prefs(null) });

        var f = Assert.Single(await new ClosedPeriodChangesCheck().RunAsync(Context(qb), default));

        Assert.Equal(AuditSeverity.High, f.Severity);
        Assert.DoesNotContain(qb.Requests, r => r.ToString().Contains("TransactionQueryRq", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Entries_created_after_the_close_are_high_and_merely_modified_ones_are_medium()
    {
        var qb = new FakeQb(new()
        {
            ["PreferencesQueryRq"] = Prefs("2026-10-31"),
            ["TransactionQueryRq"] = Txn("JournalEntry", "JE-1", "2026-10-15", "800.00", created: "2026-11-20T09:00:00-05:00")
                + Txn("Invoice", "1042", "2026-10-03", "2500.00", created: "2026-10-03T09:00:00-05:00", modified: "2026-11-12T15:00:00-05:00"),
        });

        var findings = await new ClosedPeriodChangesCheck().RunAsync(Context(qb), default);

        Assert.Equal([AuditSeverity.High, AuditSeverity.Medium], findings.Select(f => f.Severity));
        var sent = qb.Sent("TransactionQueryRq");
        Assert.Equal("2026-11-01T00:00:00", (string?)sent.Element("TransactionModifiedDateRangeFilter")!.Element("FromModifiedDate"));
        Assert.Equal("2026-10-31", (string?)sent.Element("TransactionDateRangeFilter")!.Element("ToTxnDate"));
    }

    [Theory]
    [InlineData("false", 1)]
    [InlineData("true", 0)]
    public async Task A_disabled_audit_trail_is_reported(string value, int expected)
    {
        var qb = new FakeQb(new() { ["PreferencesQueryRq"] = Prefs("2026-10-31", value) });

        Assert.Equal(expected, (await new AuditTrailDisabledCheck().RunAsync(Context(qb), default)).Count);
    }

    [Fact]
    public async Task Round_amounts_respect_the_threshold_and_the_multiple()
    {
        var qb = new FakeQb(new()
        {
            ["TransactionQueryRq"] = Txn("Check", "1", "2026-11-03", "5000.00") + Txn("Check", "2", "2026-11-04", "999.00")
                + Txn("Check", "3", "2026-11-05", "1250.50") + Txn("Check", "4", "2026-11-06", "-2000.00"),
        });

        var findings = await new RoundAmountsCheck().RunAsync(Context(qb), default);

        Assert.Equal(["1", "4"], findings.Select(f => f.Evidence[0].TxnId));
    }

    [Fact]
    public async Task The_runner_sorts_by_severity_reports_failed_checks_and_pages()
    {
        var qb = new FakeQb(new()
        {
            ["PreferencesQueryRq"] = Prefs(null, "false"),
            ["TransactionQueryRq"] = Txn("Check", "1", "2026-11-03", "5000.00"),
        });

        var report = await AuditRunner.RunAsync(Context(qb), ["round_amounts", "audit_trail_disabled", "suspense_accounts"], AuditSeverity.Low, 1, null);

        Assert.Equal("high", (string?)report["findings"]![0]!["severity"]);
        Assert.Equal("1", (string?)report["next_cursor"]);
        Assert.Equal("suspense_accounts", (string?)report["checks_skipped"]![0]!["check"]);
        Assert.Equal(1, (int?)report["summary"]!["medium"]);
    }

    [Fact]
    public void Unknown_checks_and_severities_are_refused_with_the_valid_names()
    {
        var ex = Assert.Throws<ArgumentException>(() => AuditRunner.Select(["nope"]));
        Assert.Contains("duplicates", ex.Message, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => AuditRunner.ParseSeverity("urgent"));
    }

    [Fact]
    public async Task A_full_audit_only_ever_sends_read_requests()
    {
        var qb = new FakeQb(new() { ["PreferencesQueryRq"] = Prefs("2026-10-31") });

        await AuditRunner.RunAsync(Context(qb, new AuditOptions { TxnDelTypes = ["Invoice"] }), null, AuditSeverity.Info, 100, null);

        Assert.NotEmpty(qb.Requests);
        Assert.All(qb.Requests, r => ReadOnlyQbClient.EnsureReadOnly(r.ToString()));
    }
}

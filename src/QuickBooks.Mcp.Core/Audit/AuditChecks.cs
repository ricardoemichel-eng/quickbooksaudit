using System.Globalization;
using System.Xml.Linq;
using QuickBooks.Mcp.Core.Session;

namespace QuickBooks.Mcp.Core.Audit;

/// <summary>One audit control. Checks only read: they send queries and reports, never changes.</summary>
public interface IAuditCheck
{
    /// <summary>Stable id used in tool arguments and findings, e.g. <c>duplicates</c>.</summary>
    string Id { get; }

    /// <summary>Runs the check over the context's period.</summary>
    Task<IReadOnlyList<AuditFinding>> RunAsync(AuditContext context, CancellationToken cancellationToken);
}

/// <summary>Raised by a check that cannot run here (missing data, unsupported by this QuickBooks); the runner reports it as skipped.</summary>
public sealed class AuditCheckSkippedException(string reason) : Exception(reason);

/// <summary>The audit trail preference is off, so QuickBooks keeps only the latest version of each transaction.</summary>
public sealed class AuditTrailDisabledCheck : IAuditCheck
{
    /// <inheritdoc />
    public string Id => "audit_trail_disabled";

    /// <inheritdoc />
    public async Task<IReadOnlyList<AuditFinding>> RunAsync(AuditContext context, CancellationToken cancellationToken)
    {
        var value = (string?)(await context.PreferencesAsync(cancellationToken))?.Element("AccountingPreferences")?.Element("IsUsingAuditTrail");
        if (value is null) throw new AuditCheckSkippedException("QuickBooks did not return the IsUsingAuditTrail preference.");
        if (!string.Equals(value, "false", StringComparison.OrdinalIgnoreCase)) return [];
        return
        [
            new AuditFinding(Id, AuditSeverity.High,
                "Historique d'audit (Audit Trail) désactivé",
                "QuickBooks ne conserve que la dernière version de chaque transaction : les modifications antérieures ne sont plus traçables, et tout contrôle « qui a modifié quoi » est partiel.",
                null, null, AuditContext.Iso(DateOnly.FromDateTime(DateTime.Now)), DataBasis.Current,
                [new AuditEvidence("Preference", null, "AccountingPreferences.IsUsingAuditTrail", null)],
                "Demander à l'administrateur QuickBooks d'activer l'historique d'audit (Préférences > Comptabilité)."),
        ];
    }
}

/// <summary>Suspense-type accounts (Undeposited Funds, Opening Balance Equity, Uncategorized...) not at zero at the period end.</summary>
public sealed class SuspenseAccountsCheck : IAuditCheck
{
    /// <inheritdoc />
    public string Id => "suspense_accounts";

    /// <inheritdoc />
    public async Task<IReadOnlyList<AuditFinding>> RunAsync(AuditContext context, CancellationToken cancellationToken)
    {
        var balances = await context.TrialBalanceAsync(cancellationToken);
        return balances
            .Where(b => Math.Abs(b.Balance) >= 0.005m && Matches(b.Account, context.Options.SuspenseKeywords))
            .Select(b => new AuditFinding(Id, AuditSeverity.High,
                $"Compte d'attente non soldé : {b.Account}",
                $"Solde de {b.Balance.ToString("N2", CultureInfo.InvariantCulture)} au {context.AsOf} (balance de vérification ; pour un compte de résultat, cumul de l'exercice).",
                b.Balance, null, context.AsOf, DataBasis.Historical,
                [new AuditEvidence("Account", null, b.Account, null)],
                "Analyser les écritures du compte et les reclasser vers les bons comptes."))
            .ToList();
    }

    /// <summary>True when the account name contains one of the keywords (case-insensitive).</summary>
    public static bool Matches(string account, IReadOnlyList<string> keywords) =>
        keywords.Any(k => account.Contains(k, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Bank and asset accounts with a credit (negative) balance at the period end.</summary>
public sealed class NegativeBalancesCheck : IAuditCheck
{
    private static readonly HashSet<string> AssetTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Bank", "AccountsReceivable", "OtherCurrentAsset", "FixedAsset", "OtherAsset",
    };

    /// <inheritdoc />
    public string Id => "negative_balances";

    /// <inheritdoc />
    public async Task<IReadOnlyList<AuditFinding>> RunAsync(AuditContext context, CancellationToken cancellationToken)
    {
        var accounts = await context.AccountsAsync(cancellationToken);
        var balances = await context.TrialBalanceAsync(cancellationToken);
        var findings = new List<AuditFinding>();
        foreach (var b in balances.Where(b => b.Balance <= -0.005m))
        {
            var account = Find(accounts, b.Account);
            // Accumulated depreciation is a normal credit balance inside fixed assets.
            if (account is null || !AssetTypes.Contains(account.AccountType) || IsContraAsset(account.FullName)) continue;
            findings.Add(new AuditFinding(Id, AuditSeverity.Medium,
                $"Solde créditeur sur un compte d'actif : {account.FullName}",
                $"{account.AccountType} à {b.Balance.ToString("N2", CultureInfo.InvariantCulture)} au {context.AsOf}.",
                b.Balance, null, context.AsOf, DataBasis.Historical,
                [new AuditEvidence("Account", account.ListId, account.FullName, null)],
                account.AccountType.Equals("Bank", StringComparison.OrdinalIgnoreCase)
                    ? "Vérifier le rapprochement bancaire : chèques saisis en double, dépôts manquants ou découvert réel."
                    : "Vérifier les écritures qui ont fait passer ce compte en négatif."));
        }

        return findings;
    }

    /// <summary>Matches a report row label to an account by full name, then by its last segment.</summary>
    public static AuditAccount? Find(IReadOnlyList<AuditAccount> accounts, string label) =>
        accounts.FirstOrDefault(a => a.FullName.Equals(label, StringComparison.OrdinalIgnoreCase))
        ?? accounts.FirstOrDefault(a => a.FullName.Split(':')[^1].Trim().Equals(label.Split(':')[^1].Trim(), StringComparison.OrdinalIgnoreCase));

    private static bool IsContraAsset(string name) =>
        name.Contains("depreciation", StringComparison.OrdinalIgnoreCase) || name.Contains("amortissement", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Large round amounts in the period.</summary>
public sealed class RoundAmountsCheck : IAuditCheck
{
    /// <inheritdoc />
    public string Id => "round_amounts";

    /// <inheritdoc />
    public async Task<IReadOnlyList<AuditFinding>> RunAsync(AuditContext context, CancellationToken cancellationToken)
    {
        var o = context.Options;
        if (o.RoundAmountMultiple <= 0) throw new AuditCheckSkippedException("RoundAmountMultiple must be positive.");
        return (await context.TransactionsAsync(cancellationToken))
            .Where(t => t.Amount is { } a && Math.Abs(a) >= o.RoundAmountMin && Math.Abs(a) % o.RoundAmountMultiple == 0)
            .Select(t => new AuditFinding(Id, AuditSeverity.Medium,
                $"Montant rond élevé : {t.TxnType} {t.Amount!.Value.ToString("N2", CultureInfo.InvariantCulture)}",
                $"{t.TxnType} n° {t.RefNumber ?? "—"} du {Date(t.TxnDate)}, {t.EntityName ?? "sans tiers"}.",
                t.Amount, t.Currency, context.AsOf, DataBasis.Historical,
                [new AuditEvidence(t.TxnType, t.TxnId, t.RefNumber, Date(t.TxnDate))],
                "Vérifier la pièce justificative (facture, contrat). Les loyers et salaires fixes sont souvent ronds et légitimes."))
            .ToList();
    }

    internal static string? Date(DateOnly? d) => d is { } v ? AuditContext.Iso(v) : null;
}

/// <summary>
/// Vendor bills entered twice: same vendor and same non-empty vendor reference number on two different bills.
/// Bills of the period are compared with the months before it, so a copy entered a month later is still caught.
/// </summary>
public sealed class DuplicateBillsCheck : IAuditCheck
{
    /// <inheritdoc />
    public string Id => "duplicates";

    /// <inheritdoc />
    public async Task<IReadOnlyList<AuditFinding>> RunAsync(AuditContext context, CancellationToken cancellationToken)
    {
        var lookbackStart = context.From.AddMonths(-Math.Max(0, context.Options.DuplicateLookbackMonths));
        var response = await context.Qb.SendAsync("BillQueryRq",
        [
            new XElement("TxnDateRangeFilter",
                new XElement("FromTxnDate", AuditContext.Iso(lookbackStart)),
                new XElement("ToTxnDate", context.AsOf)),
            .. new[] { "TxnID", "TxnDate", "VendorRef", "RefNumber", "AmountDue", "CurrencyRef", "TimeCreated" }
                .Select(f => new XElement("IncludeRetElement", f)),
        ], cancellationToken);

        var bills = response.Records.Where(r => r.Name.LocalName == "BillRet").Select(AuditContext.ParseTxn).ToList();
        var findings = new List<AuditFinding>();
        foreach (var group in bills
            .Where(b => !string.IsNullOrWhiteSpace(b.RefNumber) && b.EntityName is not null && b.TxnId is not null)
            .GroupBy(b => (Vendor: b.EntityName!.Trim().ToUpperInvariant(), Ref: Normalize(b.RefNumber!))))
        {
            var copies = group.DistinctBy(b => b.TxnId).OrderBy(b => b.TxnDate).ToList();
            // Report a group once, and only when at least one copy belongs to the audited period.
            if (copies.Count < 2 || !copies.Any(b => b.TxnDate >= context.From && b.TxnDate <= context.To)) continue;
            var first = copies[0];
            findings.Add(new AuditFinding(Id, AuditSeverity.High,
                $"Facture fournisseur probablement saisie {copies.Count} fois : {first.EntityName}, réf. {first.RefNumber}",
                string.Join(" ; ", copies.Select(b => $"{RoundAmountsCheck.Date(b.TxnDate)} : {b.Amount?.ToString("N2", CultureInfo.InvariantCulture) ?? "?"}{(b.Currency is null ? "" : " " + b.Currency)}")),
                first.Amount, first.Currency, context.AsOf, DataBasis.Historical,
                copies.Select(b => new AuditEvidence("Bill", b.TxnId, b.RefNumber, RoundAmountsCheck.Date(b.TxnDate))).ToList(),
                "Comparer les pièces et vérifier auprès du fournisseur AVANT toute annulation ; si c'est un doublon, annuler (void) la copie, ne pas la supprimer."));
        }

        return findings;
    }

    /// <summary>Reference numbers compared without case, spaces, dashes or slashes ("F-88" equals "f 88").</summary>
    public static string Normalize(string reference) =>
        new(reference.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
}

/// <summary>Transactions deleted during the period. QuickBooks keeps no amount for them.</summary>
public sealed class DeletedTransactionsCheck : IAuditCheck
{
    /// <inheritdoc />
    public string Id => "deleted_transactions";

    /// <inheritdoc />
    public async Task<IReadOnlyList<AuditFinding>> RunAsync(AuditContext context, CancellationToken cancellationToken)
    {
        if (context.Options.TxnDelTypes.Count == 0) throw new AuditCheckSkippedException("No transaction types to ask about.");
        var response = await context.Qb.SendAsync("TxnDeletedQueryRq",
        [
            .. context.Options.TxnDelTypes.Select(t => new XElement("TxnDelType", t)),
            new XElement("DeletedDateRangeFilter",
                new XElement("FromDeletedDate", AuditContext.Iso(context.From) + "T00:00:00"),
                new XElement("ToDeletedDate", context.AsOf + "T23:59:59")),
        ], cancellationToken);

        return response.Records.Where(r => r.Name.LocalName == "TxnDeletedRet").Select(r =>
        {
            var type = (string?)r.Element("TxnDelType") ?? "Transaction";
            var reference = (string?)r.Element("RefNumber");
            var deleted = (string?)r.Element("TimeDeleted");
            return new AuditFinding(Id, AuditSeverity.Medium,
                $"{type} supprimé(e) pendant la période",
                $"{type} n° {reference ?? "—"} supprimé(e) le {deleted ?? "?"}. Montant inconnu : QuickBooks ne le conserve pas pour une suppression.",
                null, null, context.AsOf, DataBasis.Historical,
                [new AuditEvidence(type, (string?)r.Element("TxnID"), reference, null)],
                "Demander qui a supprimé la pièce et pourquoi ; une erreur se corrige normalement par annulation (void), qui garde une trace.");
        }).ToList();
    }
}

/// <summary>
/// Transactions dated on or before the closing date that were created (high) or modified (medium) during the period.
/// A modification alone can come from QuickBooks itself (for example a payment applied to an old invoice), so it is
/// reported as medium until the audit trail confirms who changed what.
/// </summary>
public sealed class ClosedPeriodChangesCheck : IAuditCheck
{
    /// <inheritdoc />
    public string Id => "closed_period_changes";

    /// <inheritdoc />
    public async Task<IReadOnlyList<AuditFinding>> RunAsync(AuditContext context, CancellationToken cancellationToken)
    {
        var text = (string?)(await context.PreferencesAsync(cancellationToken))?.Element("AccountingPreferences")?.Element("ClosingDate");
        var today = AuditContext.Iso(DateOnly.FromDateTime(DateTime.Now));
        if (!DateOnly.TryParse(text, CultureInfo.InvariantCulture, out var closing))
        {
            return
            [
                new AuditFinding(Id, AuditSeverity.High,
                    "Aucune date de clôture définie",
                    "Sans date de clôture, les écritures des périodes déjà arrêtées peuvent être modifiées sans avertissement.",
                    null, null, today, DataBasis.Current,
                    [new AuditEvidence("Preference", null, "AccountingPreferences.ClosingDate", null)],
                    "Définir une date de clôture protégée par mot de passe après chaque arrêté mensuel."),
            ];
        }

        // Only changes made during the audited period, after the books were closed.
        var start = new[] { closing.AddDays(1), context.From }.Max().ToDateTime(TimeOnly.MinValue);
        var end = context.To.ToDateTime(new TimeOnly(23, 59, 59));
        if (start > end) return [];

        var changed = await context.QueryTransactionsAsync((new DateOnly(1900, 1, 1), closing), (start, end), cancellationToken);
        return changed.Select(t =>
        {
            var created = t.TimeCreated is { } c && c >= start;
            return new AuditFinding(Id, created ? AuditSeverity.High : AuditSeverity.Medium,
                created ? $"Écriture créée dans une période clôturée : {t.TxnType}" : $"Écriture d'une période clôturée modifiée : {t.TxnType}",
                $"{t.TxnType} n° {t.RefNumber ?? "—"} datée du {RoundAmountsCheck.Date(t.TxnDate)} (clôture au {AuditContext.Iso(closing)}), "
                    + (created ? $"créée le {t.TimeCreated:yyyy-MM-dd HH:mm}." : $"modifiée le {t.TimeModified:yyyy-MM-dd HH:mm}."),
                t.Amount, t.Currency, context.AsOf, DataBasis.Historical,
                [new AuditEvidence(t.TxnType, t.TxnId, t.RefNumber, RoundAmountsCheck.Date(t.TxnDate))],
                created
                    ? "Vérifier qui a contourné la date de clôture et pourquoi (rapport Audit Trail)."
                    : "Confirmer dans le rapport Audit Trail s'il s'agit d'une vraie modification ou d'une mise à jour automatique (paiement appliqué).");
        }).ToList();
    }
}

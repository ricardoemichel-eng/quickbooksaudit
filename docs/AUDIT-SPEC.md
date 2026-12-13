# Cahier des charges — quickbooksaudit (QuickBooks Desktop Audit MCP)

> **Document métier destiné à être analysé par Cursor et ChatGPT avant développement.**
> Porteur : Ricardo-Emmanuel Michel — ITHOUSE / Seven Pixels Technology (Pétion-Ville, Haïti)
> Version : 0.3 — 13 décembre 2026 (revue ChatGPT + analyse critique, cf. §13)
> Base technique : fork de [`devwithmj/quickbooks-mcp`](https://github.com/devwithmj/quickbooks-mcp) (MIT, .NET 10, commit `e548d0b`, 28/11/2026)

---

## 0. Instructions pour l'IA qui analyse ce document

Tu es un relecteur technique et métier. Merci de :

1. **Vérifier la faisabilité** de chaque contrôle (§5) avec le SDK QuickBooks Desktop (qbXML 13–16). Signale tout élément qbXML cité qui n'existe pas ou se comporte autrement (les points marqués **⚠ À VALIDER** en priorité).
2. **Repérer les trous métier** : contrôles d'audit courants absents, faux positifs probables, seuils mal choisis.
3. **Critiquer l'architecture** (§7) au regard des règles du dépôt amont (`docs/TOOL-GUIDELINES.md`, `docs/SECURITY-MODEL.md`, `docs/SCOPE.md`).
4. **Trancher ou commenter les décisions ouvertes** (§10).
5. Rendre ta réponse sous forme : *Problèmes bloquants* → *Améliorations recommandées* → *Questions*. Ne réécris pas tout le document.

---

## 1. Contexte

- Entreprise(s) utilisant **QuickBooks Desktop** (Windows) en Haïti : comptabilité multi-devises **HTG / USD**, exercice fiscal haïtien **1er octobre → 30 septembre**, plan comptable souvent **en français** ou mixte FR/EN.
- Objectif : permettre à un assistant IA (Claude Desktop, Cursor, etc.) de **réaliser un audit comptable interne** et un **bilan d'utilisation des fonctionnalités** de QuickBooks, en langage naturel, **sans jamais modifier les données**.
- Le connecteur officiel Intuit pour Claude ne couvre que QuickBooks **Online** → il faut un serveur MCP local pour Desktop.

## 2. Existant : ce que `devwithmj/quickbooks-mcp` fait déjà

| Besoin | Couvert ? | Par quoi |
|---|---|---|
| Connexion locale QBXMLRP2, autorisation, verrouillage, retries | ✅ | `ComQbClient`, `LockingQbClient`, `--authorize`, `--doctor` |
| Lecture seule par défaut, écritures opt-in avec preview/audit log | ✅ | `SECURITY-MODEL.md`, `WriteExecutor` |
| Masquage PII (NIF, comptes bancaires), paie désactivée | ✅ | `RedactingQbClient` |
| Préférences de l'entreprise | ✅ | `get_preferences` |
| Plan comptable + soldes | ✅ | `search_accounts` |
| Tous les rapports (Balance, Bilan, P&L, GL, AuditTrail, MissingChecks, Journal, TxnListByDate, Aging…) | ✅ | `get_report`, `get_trial_balance`, `get_general_ledger`, `get_aged_*` |
| Transactions par type, recherche | ✅ | `search_transactions`, `search_sales_transactions`, `search_purchase_transactions` |
| Enregistrements supprimés / modifiés depuis une date | ✅ | `get_deleted_records`, `get_changes_since` |
| Paiements en attente de dépôt (Undeposited Funds) | ✅ | `get_payments_to_deposit` |
| Multi-devises | ✅ | `CurrencyContext` |
| Prompts de workflow | ✅ partiel | `month_end_review`, `ar_collections_follow_up`, `find_duplicate_vendors` |
| Fixtures de test, validation schéma qbXML | ✅ | `FixtureQbClient`, `QbXmlSchema` |

**Conclusion** : on ne réécrit rien de la connexion, de la sécurité ni des rapports. On ajoute une **couche d'analyse** qui fait les calculs côté serveur (fiables, reproductibles, économes en tokens) au lieu de laisser le modèle parcourir des milliers de lignes.

## 3. Écarts à combler (le périmètre du projet)

| # | Fonctionnalité | Priorité |
|---|---|---|
| F1 | **Contrôles d'audit automatisés** calculés côté serveur, résultat normalisé (constats + gravité + preuves) | P0 |
| F2 | **Bilan d'utilisation des fonctionnalités** QuickBooks (préférences × usage réel × listes) | P0 |
| F3 | **Paramétrage local** (seuils, mots-clés FR/EN, jours fériés haïtiens, devises) | P0 |
| F4 | **Prompts** `audit_review` et `feature_adoption_review` (sortie en français) | P1 |
| F5 | **Commande CLI** `--audit-report` produisant un rapport Markdown/CSV dans un dossier (pour le Planificateur de tâches Windows) — **phase 3** : le SDK exige une session Windows interactive ; tester la tâche planifiée avec le compte Windows et le fichier QuickBooks réels avant de promettre un envoi sans intervention | P2 |
| F6 | Documentation `docs/AUDIT.md` + exemples (`ToolExamples`) + régénération `docs/TOOLS.md` | P0 |

Hors périmètre : écritures/corrections automatiques, QuickBooks Online, Mac, exécution en service Windows (limite du SDK, cf. `SCOPE.md`), suivi des actions utilisateurs à l'écran (le SDK ne l'expose pas).

## 4. Utilisateurs et cas d'usage

| Acteur | Exemple de demande en langage naturel | Outil(s) attendu(s) |
|---|---|---|
| Dirigeant / IT | « Audite novembre 2026 et dis-moi ce qui cloche. » | `get_audit_review(from, to)` |
| Comptable | « Y a-t-il des doublons de factures fournisseurs ce trimestre ? » | `get_audit_review(checks: [duplicates])` |
| Dirigeant | « Est-ce qu'on utilise vraiment tout ce qu'on paie dans QuickBooks ? » | `get_audit_review(checks: [feature_usage])` |
| Auditeur externe | « Quelles écritures ont été modifiées après la date de clôture ? » | `get_audit_review(checks: [closed_period_changes])` |
| Automatisation | Rapport mensuel le 2 de chaque mois, sans intervention | `quickbooks-mcp --audit-report` (F5) |

## 5. Règles métier — catalogue des contrôles (F1)

Chaque contrôle a un identifiant stable (`check`), une gravité par défaut et produit des **constats** (`findings`) au format §6.

### 5.0 Date de référence (règle transversale — prioritaire)

Un audit de novembre doit présenter les soldes **au 30 novembre**, pas ceux du jour où on lance l'audit.

- Chaque check déclare sa **base de données** : `historical` (valeur à la date `to`) ou `current` (état au moment de la consultation).
- Nuance : dans une balance arrêtée à `to`, les comptes de **bilan** donnent un solde cumulé, les comptes de **résultat** l'activité de l'exercice fiscal jusqu'à `to`. Le constat doit le préciser.
- Soldes de comptes, clients et fournisseurs : **toujours via un rapport arrêté à `to`** (`TrialBalance`, `BalanceSheetStandard`, `CustomerBalanceSummary`, `VendorBalanceSummary`, Aging avec `ReportAgingAsOf`) — **jamais** via `Balance` des requêtes de liste, qui donnent le solde actuel.
- Si une donnée n'existe qu'à l'état actuel (ex. paiements en attente de dépôt), le constat porte `data_basis: "current"` et `as_of` = date/heure de consultation, et le rapport l'affiche clairement.
- Le résumé du rapport liste les checks en base `current`.


| `check` | Règle | Source qbXML | Gravité | Notes / faux positifs |
|---|---|---|---|---|
| `suspense_accounts` | Solde ≠ 0 **au `to`** sur comptes d'attente : Undeposited Funds, Opening Balance Equity, Uncategorized Income/Expense, Ask My Accountant, Suspense + équivalents FR (« Fonds non déposés », « Capitaux propres d'ouverture », « Non catégorisé », « Attente ») | `TrialBalance` arrêté à `to` (soldes) + `AccountQueryRq` (type de compte uniquement), repérage par `AccountType` + mots-clés configurables | HAUTE | Undeposited Funds : tolérer les paiements < N jours (cf. `undeposited_aging`) |
| `undeposited_aging` | Paiements reçus non déposés depuis > 7 jours (configurable) | `ReceivePaymentToDepositQueryRq` (déjà utilisé par `get_payments_to_deposit`) | MOYENNE | **Base `current`** : état à la consultation, à afficher comme tel |
| `duplicates` (signal fort) | **Factures fournisseurs de la période** comparées aux **12 mois précédents** (configurable) : même fournisseur + même `RefNumber` **non vide** + deux `TxnID` distincts | `BillQueryRq` sur période + fenêtre de rétroaction (+ `TransactionQueryRq` pour les autres types en phase 2) | HAUTE | Point de départ de la V1 |
| `duplicates` (signal faible) | Même tiers + même montant **dans la même devise** + même type, dates à ±3 jours | `TransactionQueryRq` sur la période (TxnType, TxnDate, EntityRef, Amount, devise) | MOYENNE | Abonnements mensuels (30 j d'écart) exclus par la fenêtre ±3 j |
| `round_amounts` | Montant ≥ seuil (défaut 1 000 USD / 100 000 HTG) et multiple de 100 (USD) / 1 000 (HTG) | idem | MOYENNE | Loyers, salaires fixes → liste d'exclusion de tiers |
| `weekend_holiday` | Transaction datée un samedi, dimanche ou jour férié haïtien | idem + calendrier configurable | BASSE | Hôtellerie travaille 7j/7 → contrôle désactivable par entreprise |
| `backdated_entries` | `TimeCreated` − `TxnDate` > 30 jours (saisie très tardive / antidatée) | `TransactionQueryRq` (`TimeCreated`, confirmé par le guide SDK Intuit) | MOYENNE | |
| `closed_period_changes` | Transaction avec `TxnDate` ≤ date de clôture **et** : (a) `TimeCreated` > date de clôture → **HAUTE** (signal fiable) ; (b) seulement `TimeModified` > date de clôture → **MOYENNE**, à confirmer par `AuditTrail` ⚠ À VALIDER : un paiement appliqué à une facture d'une période close modifie-t-il son `TimeModified` ? Si oui, exclure ces cas | `PreferencesQueryRq` (date de clôture, confirmée) ; `TransactionQueryRq` + `ModifiedDateRangeFilter` (`TimeCreated`/`TimeModified`, confirmés) | HAUTE / MOYENNE | Si aucune date de clôture → constat « Date de clôture non définie » (HAUTE). **Ce check dit *quoi* et *quand*, pas *qui*** : l'identité de l'auteur relève du rapport `AuditTrail`, contrôle distinct à valider séparément (phase 2) |
| `deleted_transactions` | Transactions supprimées pendant la période | `TxnDeletedQueryRq` (déjà utilisé par `get_deleted_records`) — renvoie `TxnDelType`, `TxnID`, `RefNumber`, `TimeDeleted`, **pas le montant** | MOYENNE (fixe) | `amount: null` (« montant inconnu »). Pas de seuil de montant. Les annulations (void) ne sont pas des suppressions |
| `manual_journal_entries` | Écritures de journal touchant Banque, Clients (A/R), Fournisseurs (A/P), Revenus, ou montant > seuil | `JournalEntryQueryRq` avec lignes | MOYENNE | Écritures d'ajustement de fin de mois légitimes → afficher, ne pas sur-alerter |
| `negative_balances` | Au `to` : compte banque/actif avec solde < 0 ; client à solde créditeur ; fournisseur à solde débiteur | `TrialBalance` / `BalanceSheetStandard`, `CustomerBalanceSummary`, `VendorBalanceSummary` arrêtés à `to` | MOYENNE | Ne pas utiliser `Balance` des listes (solde actuel) |
| `stale_receivables` / `stale_payables` | Créances / dettes > 90 jours **au `to`** | `AgingReportQueryRq` (ARAgingDetail / APAgingDetail) avec date d'arrêté = `to` | MOYENNE | |
| `missing_checks` | Numéros de chèques manquants ou en double, par compte bancaire | `GeneralDetailReportQueryRq` type `MissingChecks`, un appel par compte banque (dans QuickBooks, le rapport se lance pour un compte choisi) | MOYENNE | **Phase 3** : filtre et contenu renvoyés par le SDK à valider sur un vrai fichier Windows avant de livrer |
| `vendor_hygiene` | Fournisseurs actifs sans adresse/téléphone ; doublons probables (même téléphone, nom normalisé identique) | `VendorQueryRq` | BASSE | Reprend la logique du prompt `find_duplicate_vendors`, mais calculée |
| `unreconciled_bank` | Transactions bancaires non rapprochées depuis > 60 jours | `ClearedStatus` dans un rapport de détail ⚠ À VALIDER sur fichier réel | MOYENNE | **Phase 3**, et seulement si la validation réussit ; sinon hors périmètre |
| `audit_trail_disabled` | Préférence `AccountingPreferences.IsUsingAuditTrail` = false → l'historique ne garde que la dernière version de chaque transaction | `PreferencesQueryRq` | HAUTE | Si false : avertir que tout contrôle « qui a modifié » est partiel |
| `feature_usage` | Voir §5bis | | INFO | |

### 5bis. Bilan d'utilisation des fonctionnalités (F2)

Croiser trois sources :
1. **Préférences** (`PreferencesQueryRq`) : toutes les valeurs booléennes `Is*` aplaties (`AccountingPreferences.IsUsingClassTracking`, `MultiCurrencyPreferences.IsMultiCurrencyOn`, `JobsAndEstimatesPreferences.IsUsingEstimates`, inventaire, suivi du temps, taxes…).
2. **Usage réel sur la période** : nombre de transactions par `TxnType`, obtenu avec **`metaData="MetaDataOnly"`** (renvoie uniquement le compte, sans télécharger les données — indispensable sur gros fichiers) + transactions non comptables (Estimate, PurchaseOrder, SalesOrder) qui n'apparaissent pas toujours dans les rapports.
3. **Listes** : nombre de classes, articles (par type), employés, sites d'inventaire, devises actives, modèles.

Matrice de décision (extensible, dans un fichier de règles) :

| Fonction | Signal « activée mais inutilisée » | Signal « utile mais non activée / sous-utilisée » |
|---|---|---|
| Suivi par classe | Classes activées, 0 transaction avec ClassRef | Plusieurs établissements/sites détectés dans les noms clients ou comptes, classes désactivées |
| Devis (Estimates) | Activés, 0 devis sur 6 mois | Beaucoup de factures à des clients récurrents de type événementiel, devis désactivés |
| Bons de commande | 0 PO alors que > N factures fournisseurs de stock | |
| Inventaire | Activé, articles d'inventaire avec QOH figée sur la période | Achats fréquents des mêmes articles saisis en dépenses |
| Multi-devises | Activé, une seule devise utilisée | Comptes bancaires USD et HTG mais multi-devises désactivé |
| Numéros de compte | | Plan comptable > 80 comptes sans numérotation |
| Suivi du temps | Activé, 0 TimeTracking | |
| Date de clôture | | Non définie (lien avec `closed_period_changes`) |
| Taxes de vente | Activées, 0 code utilisé | |

Sortie : liste `feature_findings` (§6) avec `status ∈ {used, enabled_unused, disabled_candidate, disabled, insufficient_data}` et une phrase de recommandation.

`insufficient_data` est **obligatoire** quand la source ne permet pas de conclure (ex. transactions non comptables absentes, période trop courte, champ non renvoyé par la version qbXML). Ne jamais conclure « inutilisée » sans preuve positive d'absence.

## 6. Format de sortie (contrat)

```json
{
  "period": { "from": "2026-11-01", "to": "2026-11-30" },
  "company": "Nom de l'entreprise",
  "home_currency": "HTG",
  "checks_run": ["suspense_accounts", "duplicates", "..."],
  "checks_skipped": [{ "check": "unreconciled_bank", "reason": "not supported by SDK" }],
  "summary": { "high": 3, "medium": 6, "low": 4, "info": 9 },
  "findings": [
    {
      "id": "duplicates-001",
      "check": "duplicates",
      "severity": "high",
      "title": "Facture fournisseur probablement saisie deux fois",
      "detail": "Digicel, 5 000.00 USD, réf. F-88, 2026-11-07 (×2)",
      "amount": 5000.00,
      "currency": "USD",
      "as_of": "2026-11-30",
      "data_basis": "historical",
      "evidence": [ { "txnType": "Bill", "txnId": "1A2B-...", "refNumber": "F-88", "date": "2026-11-07" } ],
      "suggested_action": "Comparer les deux pièces jointes ci-dessus ; vérifier avec le fournisseur AVANT toute annulation."
    }
  ],
  "next_cursor": null
}
```

Règles : `amount` peut être `null` (montant inconnu, ex. suppressions) ; un constat de doublon liste **toutes** les pièces concernées dans `evidence` ; `as_of` + `data_basis` obligatoires (§5.0) ; `txnId` permet d'enchaîner avec `open_in_quickbooks` ; pagination par `maxResults`/`cursor` comme les autres outils ; aucun numéro de compte bancaire ni NIF dans `detail` (respect de `RedactingQbClient`) ; option `format: json | markdown`.

## 7. Architecture cible (dans le fork)

### 7.1 Respect du budget d'outils
Le dépôt impose **≤ 65 outils** (tout activé) et **≤ 42** (installation par défaut). Actuellement : **64** et **41**. → **Un seul nouvel outil** est possible sans relever le budget :

```
get_audit_review(
  from: yyyy-MM-dd, to: yyyy-MM-dd | dateMacro,
  checks: string[]? (défaut : tous sauf feature_usage),
  minSeverity: high|medium|low|info = low,
  maxResults: int = 100, cursor: string?,
  format: json|markdown = json
)  ReadOnly = true
```
`feature_usage` est un `check` comme les autres (forme de sortie différente regroupée sous `feature_findings`). **Voir décision D1.**

### 7.2 Fichiers à ajouter / modifier

```
src/QuickBooks.Mcp.Core/Audit/
    AuditOptions.cs          // seuils, mots-clés, calendrier, devises (chargés depuis config)
    AuditFinding.cs          // record du constat (§6)
    IAuditCheck.cs           // interface : Id, DefaultSeverity, RunAsync(IQbClient, AuditContext, ct)
    AuditContext.cs          // période, préférences, plan comptable mis en cache pour tous les checks
    AuditRunner.cs           // orchestre, déduplique, trie, pagine
    Checks/SuspenseAccountsCheck.cs, DuplicatesCheck.cs, RoundAmountsCheck.cs, ...
    FeatureUsage/FeatureUsageAnalyzer.cs + feature-rules.json
    HaitiHolidays.cs         // jours fériés fixes + mobiles (Carnaval, Vendredi saint…), surchargeables
src/QuickBooks.Mcp.Server/Tools/AuditTools.cs        // get_audit_review
src/QuickBooks.Mcp.Server/Prompts/WorkflowPrompts.cs // + audit_review, feature_adoption_review
src/QuickBooks.Mcp.Server/Cli/AuditReportCommand.cs  // F5 --audit-report --out <dir>
src/QuickBooks.Mcp.Server/ServerConfig.cs            // + QB_AUDIT_CONFIG (chemin JSON)
src/QuickBooks.Mcp.Server/Cli/ToolExamples.cs        // + exemples
tests/QuickBooks.Mcp.Core.Tests/Audit/*Tests.cs      // un fichier par check
tests/.../Fixtures/*Rs.xml                           // jeux de données couvrant positifs ET faux positifs
docs/AUDIT.md, docs/TOOLS.md (régénéré)
```

### 7.3 Principes
- **Mode audit verrouillé** (`QB_AUDIT_LOCK=true` / `--audit-lock`) — le nom `QB_MODE` est déjà pris en amont (mode d'ouverture du fichier) :
  - **force** les écritures à OFF et le masquage à ON ; si la config demande l'inverse (`QB_ALLOW_WRITES=true`, `QB_REDACT=false`, `QB_HTTP_ALLOW_WRITES`…), le serveur **refuse de démarrer** avec un message clair (pas de silence) ;
  - ajoute un décorateur `ReadOnlyQbClient` **au point d'envoi qbXML** (sous `RedactingQbClient`) : liste blanche des requêtes autorisées (`*QueryRq` + requêtes de rapport) ; toute autre requête lève une exception, quel que soit l'outil appelant ;
  - le masquage s'applique à **toutes** les sorties : JSON, Markdown, et fichiers CSV/MD de `--audit-report`.
- Rappel dans `docs/AUDIT.md` : tout ce qu'un outil renvoie est visible du fournisseur du modèle, même si le serveur tourne en local (cf. `SECURITY-MODEL.md` §3).
- **Lecture seule des checks** : test automatique qui échoue si un check émet un `*AddRq/*ModRq/*DelRq`.
- **Un seul passage de données** : `AuditContext` charge une fois préférences, comptes, transactions de la période ; les checks travaillent en mémoire. Limiter les appels COM (fichiers volumineux, cf. `docs/PERFORMANCE.md`).
- **Déterministe** : même fichier + même période = mêmes constats, même ordre (tri gravité → montant → date).
- **Configurable** sans recompiler : `audit-config.json` (seuils par devise, mots-clés FR/EN, tiers exclus, contrôles désactivés, jours fériés).
- **Respect des conventions amont** : `ToolErrors`, descriptions < 300 caractères, `ReadOnly = true`, tests avec `FixtureQbClient`, validation schéma qbXML.

### 7.4 Exemple de configuration `audit-config.json`
```json
{
  "roundAmount": { "USD": { "min": 1000, "multiple": 100 }, "HTG": { "min": 100000, "multiple": 1000 } },
  "suspenseKeywords": ["undeposited", "opening balance equity", "uncategorized", "ask my accountant",
                       "fonds non déposés", "capitaux propres d'ouverture", "non catégoris", "attente"],
  "duplicateWindowDays": 3,
  "backdatedDays": 30,
  "staleDays": 90,
  "undepositedDays": 7,
  "disabledChecks": ["weekend_holiday"],
  "excludedNames": ["Loyer Propriétaire X"],
  "holidays": { "country": "HT", "extra": ["2026-12-05"] }
}
```

## 8. Exigences non fonctionnelles
- Windows 10/11, QuickBooks Desktop Pro/Premier/Enterprise 2019+ ; mêmes canaux de distribution que l'amont (exe, npm, NuGet, .mcpb).
- Audit d'un mois sur un fichier de ~50 000 transactions : **< 60 s** (cible à valider sur fichier réel).
- Aucune télémétrie, aucune donnée stockée hors du rapport explicitement demandé (F5).
- Sorties en **français** dans les prompts ; identifiants techniques en anglais.
- Couverture de tests ≥ 80 % sur `Core/Audit`.

## 9. Critères d'acceptation
1. `get_audit_review` apparaît dans `docs/TOOLS.md`, budgets d'outils respectés (tests `ToolGuidelineTests` verts).
2. Chaque check a au moins un test **positif** et un test **faux positif évité** sur fixtures.
3. Sur le fichier exemple d'Intuit + un fichier démo HTG/USD, l'audit d'un mois renvoie un JSON conforme au §6.
4. Test de sécurité : aucun check ne produit de requête d'écriture ; en `--audit-lock`, toute requête hors liste blanche est rejetée au point d'envoi ; le serveur refuse de démarrer si écritures ON ou masquage OFF ; PII masquées dans JSON, Markdown et CSV.
4ter. En `--audit-lock`, le serveur refuse de démarrer si `QB_HTTP_ALLOW_WRITES` est actif (test dédié).
4bis. Un audit d'une période passée renvoie les soldes **à la date `to`** (test : fixture avec mouvements après `to` → ils n'apparaissent pas dans les soldes) ; chaque constat porte `as_of` et `data_basis`.
5. `quickbooks-mcp --audit-report --from 2026-11-01 --to 2026-11-30 --out C:\Audit_QB` produit `audit.md` + `findings.csv`.
6. Le prompt `feature_adoption_review` produit, sur le fichier démo, un tableau des fonctionnalités avec statut et recommandation.

## 10. Décisions ouvertes (à trancher)

| ID | Question | Options | Recommandation provisoire |
|---|---|---|---|
| D1 | Un outil ou deux (`get_audit_review` + `get_feature_usage`) ? | (a) un outil avec `checks` ; (b) deux outils + relever le budget à 66/43 avec justification | **Tranché : (a)** — budget vérifié au commit `e548d0b` (64/65, 41/42) |
| D2 | Fork privé ou contribution amont (PR vers devwithmj) ? | (a) fork `<compte-github>/quickbooksaudit` ; (b) PR amont ; (c) fork + PR ensuite | (c) — on avance vite sur le fork, on propose la PR une fois stable |
| D3 | Calcul des doublons : `TransactionQueryRq` générique ou requêtes par type ? | générique (1 appel) vs par type (plus de champs, plus d'appels) | à évaluer selon champs réellement renvoyés |
| D4 | Seuils en devise de base ou par devise de transaction ? | | par devise de transaction, avec conversion indicative |
| D5 | Calendrier des jours fériés haïtiens : codé en dur ou fichier ? | | fichier, valeurs par défaut fournies |
| D6 | F5 (`--audit-report`) dans ce projet ou script séparé ? | | dans le projet (même binaire, même auth) |

## 11. Dépôt cible

- **Nom proposé** : `<compte-github>/quickbooksaudit` (fork de `devwithmj/quickbooks-mcp`).
- **Licence** : MIT (conserver `LICENSE` et `NOTICE.md` de l'amont, ajouter l'attribution).
- **README** : ce que le fork ajoute (audit + bilan fonctionnalités), lien vers l'amont, installation identique.
- **Branches** : `main` suit l'amont ; `feature/audit` porte nos ajouts → facilite le rebase et la PR amont.
- **Roadmap** :
  - Phase 1 (P0) : `--audit-lock` + `ReadOnlyQbClient`, `AuditContext` (date de référence), 7 checks (`suspense_accounts`, `duplicates` signal fort factures fournisseurs, `round_amounts`, `deleted_transactions`, `closed_period_changes`, `negative_balances`, `audit_trail_disabled`), outil, tests, docs.
  - Phase 2 (P0/P1) : `feature_usage` (avec `insufficient_data`), doublons signal faible, `backdated_entries`, `manual_journal_entries`, aging, `AuditTrail` (qui a modifié), prompts FR.
  - Phase 3 (P2) : validation sur Windows réel (`missing_checks`, `unreconciled_bank`, compatibilité Pro/Premier/Enterprise, fichier HTG/USD, cible 60 s), puis `--audit-report` + tâche planifiée testée avec le compte réel.

## 12. Glossaire
- **qbXML** : format XML d'échange avec QuickBooks Desktop via `QBXMLRP2.RequestProcessor`.
- **Undeposited Funds** : compte tampon des paiements reçus pas encore déposés en banque.
- **Opening Balance Equity** : compte de capitaux propres alimenté à l'ouverture ; doit être soldé.
- **Date de clôture (Closing Date)** : date avant laquelle les écritures sont verrouillées.
- **MCP** : Model Context Protocol — protocole qui permet à une IA d'appeler des outils locaux.

## 13. Journal des révisions

**v0.3 (13/12/2026) — analyse critique de la revue ChatGPT**
- A. `closed_period_changes` scindé : création après clôture = HAUTE, simple modification = MOYENNE (risque de faux positifs liés aux paiements, à valider).
- B. Doublons de factures fournisseurs comparés aux 12 mois précédents, pas seulement à la période.
- C. Nouveau check `audit_trail_disabled` (préférence `IsUsingAuditTrail`).
- D. Comptages de `feature_usage` via `metaData="MetaDataOnly"`.
- E. Test d'acceptation : `--audit-lock` bloque aussi `QB_HTTP_ALLOW_WRITES`.
- Nuance documentée : balance arrêtée = cumul (bilan) vs activité de l'exercice (résultat).
- Vérifié : `ClosingDate` (AccountingPreferences), `TimeCreated`/`TimeModified` (TransactionQuery) existent ; `TxnDeletedQueryRq` sans montant (fixture amont).

**v0.2 (11/12/2026) — revue ChatGPT intégrée**
1. Ajout de la règle transversale **date de référence** (§5.0) : soldes via rapports arrêtés à `to`, champs `as_of` / `data_basis` obligatoires.
2. `closed_period_changes` : `ClosingDate`, `TimeCreated`, `TimeModified` confirmés (guide SDK Intuit) ; distinction explicite avec « qui a modifié » (`AuditTrail`, phase 2).
3. `deleted_transactions` : `TxnDeletedQueryRq` ne renvoie pas de montant (vérifié sur la fixture amont) → `amount: null`, gravité fixe, pas de seuil.
4. Mode **`--audit-lock`** : écritures forcées OFF, masquage forcé ON, refus de démarrer en cas de conflit, liste blanche au point d'envoi (`ReadOnlyQbClient`), masquage sur toutes les sorties.
5. `feature_usage` : statut `insufficient_data` obligatoire.
6. Doublons : V1 = signal fort sur factures fournisseurs (`RefNumber` non vide, `TxnID` distincts) ; signal faible (montant ±3 j) comparé dans la même devise ; preuves = toutes les pièces, vérification avant annulation.
7. `missing_checks` et `unreconciled_bank` déplacés en phase 3, sous réserve de validation sur fichier Windows réel.
8. `--audit-report` / tâche planifiée : phase 3, test obligatoire avec le compte Windows et le fichier réels (session interactive requise).

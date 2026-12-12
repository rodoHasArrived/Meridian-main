using System.Text.Json;
using Meridian.Contracts.Accounting.Lots;
using Meridian.Contracts.AssetOperations;
using Meridian.Contracts.FixedIncome;
using Meridian.Contracts.Ledger;
using Meridian.Contracts.SecurityMaster;
using Meridian.Ledger;
using Meridian.Storage.Ledger;
using NSubstitute;

namespace Meridian.Tests.SecurityMaster;

internal sealed partial class AssetBondValuationFixture
{
    public static readonly Guid LotId = Guid.Parse("60000000-0000-0000-0000-000000000020");
    public static readonly Guid BirthBatchId = Guid.Parse("60000000-0000-0000-0000-000000000022");
    public static readonly Guid BirthEventId = Guid.Parse("60000000-0000-0000-0000-000000000023");
    public const string Tenant = "synthetic-valuation-tenant";
    public const string Company = "synthetic-valuation-company";
    private readonly string _incomeRoot = Path.Combine(Path.GetTempPath(), "meridian-bond-income-test-" + Guid.NewGuid().ToString("N"));
    private FileBondIncomePreparationEvidenceStore? _incomeEvidence;
    private bool _accountingPrepared;
    public FileBondIncomePreparationEvidenceStore IncomeEvidence => _incomeEvidence ??= new(_incomeRoot);
    public string IncomeEvidenceDirectory => _incomeRoot;
    public AccountCashForecastScopeDto AccountingScope => new(Tenant, Company, AccountId, BookId.ToString("D"), Security.Currency);
    public List<LedgerTaxLotRecord> Lots { get; } = [];
    public List<BondCouponRecognitionReceiptDto> CouponReceipts { get; } = [];
    public AtomicTaxLotJournalResult Birth { get; private set; } = null!;
    public RetainedEvidenceIdentityDto AcquisitionEvidence { get; private set; } = null!;
    public OpenLotAmortizationInstructionDto? PreparedIncome { get; private set; }

    public async Task PrepareAccountingEvidenceAsync(CancellationToken ct = default)
    {
        if (_accountingPrepared)
            return;
        _accountingPrepared = true;
        var acquired = new DateOnly(2026, 1, 1);
        var at = new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);
        AcquisitionEvidence = new("synthetic-acquisition", "evidence://synthetic/bond-acquisition", new string('c', 64),
            "SyntheticCustodian", "synthetic-acquisition", "Accepted", "synthetic-controller", at,
            acquired, 1, at, "synthetic-accountant", "OpenLotAcquisition", LotId.ToString("D"));
        var security = new SecurityProjectionRecord(SecurityId, Security.AssetClass, Security.Status, Security.DisplayName,
            Security.Currency, "InternalCode", Symbol, Security.CommonTerms, Security.AssetSpecificTerms,
            JsonSerializer.SerializeToElement(new { }), Security.Version, Security.EffectiveFrom, Security.EffectiveTo, [], []);
        var securityEvidence = AcquisitionEvidence with
        {
            EvidenceId = "synthetic-security-terms",
            SubjectType = "SecurityMasterProjection",
            SubjectId = SecurityId.ToString("D"),
            ContentHashSha256 = OpenLotAmortization.SecurityHash(security),
            EvidenceVersion = Security.Version
        };
        RetainedEvidenceIdentityDto[] acquisitionSources = [AcquisitionEvidence, securityEvidence];
        var acquisition = new OpenLotAcquisitionDto(LotQuantityBasis.Face, Security.Currency, Security.Currency, 1m,
            970_000m, 970_000m, acquired, new(100m, 1m, BondAmortizationMethod.NoAmortization, null), acquisitionSources)
        {
            BondIncome = new(at, 970_000m, 0m, 1m, [], acquisitionSources)
            { AccrualPolicyVersion = BondIncomeCalculator.SeparatedAccrualPolicyVersion }
        };
        var principal = Journals.FirstOrDefault(journal => journal.Entry.Lines.Any(line => line.Account.Name == PrincipalLedgerName))
            ?? CreateJournal(1, PrincipalLedgerName, 970_000m, currency: Security.Currency, effectiveDate: acquired);
        var principalIndex = Journals.IndexOf(principal);
        principal = principal with
        {
            SourceEventId = BirthEventId,
            Entry = new(principal.Entry.JournalEntryId, principal.Entry.Timestamp, principal.Entry.Description,
                principal.Entry.Lines, principal.Entry.Metadata with { EvidenceReferences = acquisitionSources.Select(ToJournalEvidence).ToArray() })
        };
        if (principalIndex >= 0)
            Journals[principalIndex] = principal;
        var lot = new LedgerTaxLotRecord(LotId, BookId, principal.Entry.Lines[0].Account, "synthetic-bullet-lot", acquired,
            10_000m, 10_000m, 97m, Security.Currency, at, at, principal.Entry.JournalEntryId, AcquisitionEvidence.EvidenceId,
            Version: 1, OriginatingMutationBatchId: BirthBatchId, LastMutationBatchId: BirthBatchId,
            SecurityId: SecurityId, BookPositionId: PositionId, OriginalFace: 1_000_000m, BookedFactor: 1m,
            ParBasis: 100m, Acquisition: acquisition);
        Lots.Add(lot);
        var mutation = new LedgerTaxLotMutationRecord(Guid.Parse("60000000-0000-0000-0000-000000000024"),
            BirthBatchId, AtomicTaxLotMutationKind.Acquisition, LotId, lot.LotId, 0, 0m, 10_000m, 10_000m,
            97m, 970_000m, 0, 1, AcquisitionEvidence.EvidenceId, principal.Entry.JournalEntryId, BirthEventId,
            acquisitionSources, at, null, lot, SecurityId: SecurityId, BookPositionId: PositionId);
        var birthCommand = new AtomicTaxLotJournalCommand(BirthBatchId, BookId,
            new(principal.Entry, principal.AggregateId, principal.PeriodId, AccountingBasis: principal.AccountingBasis,
                AccountingPolicyId: principal.AccountingPolicyId, AccountingPolicyVersion: principal.AccountingPolicyVersion,
                SourceEventId: BirthEventId, LedgerBookId: BookId), BirthEventId, "synthetic-bullet-acquisition", "", 1,
            AtomicTaxLotMutationKind.Acquisition, acquisitionSources, AcquisitionLot: lot,
            ReferenceVersions: new(Security.Version, Snapshot.BookPositions.Single().Version)).WithComputedFingerprint();
        Birth = new(BirthBatchId, AtomicTaxLotMutationKind.Acquisition, birthCommand.CanonicalFingerprint, false, principal,
            [lot], [mutation], acquisitionSources);
        Ledger.ListOpenTaxLotsByAssetScopeAsync(BookId, SecurityId, PositionId, Arg.Any<DateOnly>(), Arg.Any<CancellationToken>())
            .Returns(_ => (IReadOnlyList<LedgerTaxLotRecord>)Lots.ToArray());
        Ledger.GetAtomicTaxLotPostingAsync(BirthBatchId, Arg.Any<CancellationToken>()).Returns(_ => Birth);
        var couponStore = (IBondCouponRecognitionStore)Ledger;
        couponStore.GetCouponRecognitionReceiptAsync(Arg.Any<AccountCashForecastScopeDto>(), LotId,
            Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call => CouponReceipts.SingleOrDefault(receipt =>
                receipt.Instruction.Scope == call.Arg<AccountCashForecastScopeDto>() && receipt.ReceiptId == call.Arg<string>()));

        // At a coupon boundary, offsetting legacy entries demonstrate an observed zero but do not
        // invent a zero recognition receipt. The comparable result remains explicitly unavailable.
        if (Date == acquired)
            return;
        // Build the historical prepared source through the real native workflow, income and
        // coupon services against the acquisition-only authority that existed before posting.
        var prepared = await PrepareNativeCouponAsync(lot, security, ct);
        PreparedIncome = prepared.Instruction.IncomeInstruction;
        for (var index = 0; index < Journals.Count; index++)
        {
            var journal = Journals[index];
            if (!journal.Entry.Lines.Any(line => line.Account.Name == AccruedLedgerName))
                continue;
            var instruction = prepared.Instruction;
            var fingerprint = BondCouponRecognitionCalculator.Fingerprint(instruction);
            var artifact = new BondIncomePreparationArtifactDto(Tenant, Company, Guid.Parse(AccountId), BookId,
                PeriodId, instruction.EventId, 1, fingerprint, instruction.IncomeInstruction)
            { CouponRecognition = instruction };
            var evidence = await IncomeEvidence.RetainAsync(artifact, "synthetic-accountant", AsOf, false, ct);
            var metadata = journal.Entry.Metadata with
            {
                ActivityType = "BondCouponRecognition",
                EvidenceReferences = [ToJournalEvidence(evidence)]
            };
            Journals[index] = journal with
            {
                SourceEventId = instruction.EventId,
                Entry = new(journal.Entry.JournalEntryId, journal.Entry.Timestamp, journal.Entry.Description, journal.Entry.Lines, metadata)
            };
            CouponReceipts.Add(new(fingerprint, journal.Entry.JournalEntryId, journal.Entry.Timestamp, instruction));
        }
    }

    private static JournalEvidenceReference ToJournalEvidence(RetainedEvidenceIdentityDto evidence)
        => new(evidence.EvidenceId, evidence.EvidenceUri, "Source", evidence.SourceSystem, evidence.RetainedAtUtc,
            evidence.RetainedBy, evidence.SubjectId, evidence.ContentHashSha256, SourceReference: evidence.SourceReference,
            ReviewStatus: evidence.ReviewStatus, ReviewedBy: evidence.ReviewedBy, ReviewedAtUtc: evidence.ReviewedAtUtc,
            EffectiveDate: evidence.EffectiveDate, EvidenceVersion: evidence.EvidenceVersion, SubjectType: evidence.SubjectType);

    public void Dispose()
    {
        if (Directory.Exists(_incomeRoot))
            Directory.Delete(_incomeRoot, recursive: true);
    }
}

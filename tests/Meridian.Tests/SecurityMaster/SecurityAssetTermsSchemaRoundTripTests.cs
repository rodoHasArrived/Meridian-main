using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meridian.Application.SecurityMaster;
using Meridian.Contracts.SecurityMaster;
using Meridian.FSharp.Domain;
using Meridian.FSharp.SecurityMasterInterop;

namespace Meridian.Tests.SecurityMaster;

/// <summary>
/// Schema-driven codec guard: for every asset class declared in <see cref="SecurityAssetTermsSchema"/>,
/// a fully-populated payload must survive the full codec loop — C# deserializer → F# domain record →
/// F# serializer → C# deserializer → F# serializer — byte-stable, and the serialized field set must
/// equal the declared schema field set exactly.
///
/// <para>This is what turns the schema table from a drift <b>detector</b> into a drift <b>eliminator</b>:
/// the serialize side (F# <c>Interop.SecurityMaster</c>) and deserialize side
/// (<c>SecurityMasterMapping.ToSecurityKind</c>) are hand-written, and before this guard they could
/// silently diverge per field (the bond nested-coupon null-column incident, the dropped equity
/// <c>votingRightsCat</c>, the <c>EquityClassification.Other</c> read outage). Adding a schema field now
/// fails this test until the payload — and therefore both codec sides — carry it.</para>
/// </summary>
[Trait("Category", "Unit")]
public sealed partial class SecurityAssetTermsSchemaRoundTripTests
{
    private static readonly Guid UnderlyingId = Guid.Parse("6f9619ff-8b86-d011-b42d-00cf4fc964ff");

    /// <summary>
    /// One fully-populated asset-specific-terms payload per declared asset class. Every declared
    /// schema key must appear (a key whose domain value is structurally absent in this variant — e.g.
    /// a fixed-coupon field on a floating bond — appears with an explicit null). The coverage test
    /// below fails when a class or key is missing, so schema growth forces this table to grow with it.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, object> FullPayloads = new Dictionary<string, object>(StringComparer.Ordinal)
    {
        ["Equity"] = new
        {
            shareClass = "B",
            votingRightsCat = "DualClass",
            classification = "ConvertiblePreferred",
            otherClassification = (string?)null,
            preferredTerms = new
            {
                dividendRate = 6.25m,
                dividendType = "Cumulative",
                redemptionPrice = 102.5m,
                redemptionDate = "2031-06-30",
                callableDate = "2028-06-30",
                participationTerms = new
                {
                    participatesInCommonDividends = true,
                    additionalDividendThreshold = 1.5m
                },
                liquidationPreference = new { kind = "Senior", multiple = 2.0m }
            },
            convertibleTerms = new
            {
                underlyingSecurityId = UnderlyingId,
                conversionRatio = 4.2m,
                conversionPrice = 25.75m,
                conversionStartDate = "2027-01-01",
                conversionEndDate = "2031-01-01"
            }
        },
        ["Option"] = new
        {
            underlyingId = UnderlyingId,
            putCall = "Call",
            strike = 105.5m,
            expiry = "2027-12-17",
            multiplier = 100m,
            optChainId = "SPY-20271217",
            exerciseStyle = "American",
            settlementType = "Physical",
            isAdjusted = true,
            lastTradingDt = "2027-12-16"
        },
        ["Future"] = new
        {
            rootSymbol = "CL",
            contractMonth = "2027-03",
            expiry = "2027-03-22",
            multiplier = 1000m,
            lastTradingDt = "2027-03-21",
            firstNoticeDt = "2027-02-25",
            deliveryMonthDt = "2027-03-01",
            settlementType = "Physical",
            deliveryLocationCode = "CUSHING",
            isRollTarget = true,
            rollWindowDays = 5
        },
        ["Bond"] = new
        {
            maturity = "2035-06-15",
            issueDate = "2025-06-15",
            couponType = "Floating",
            couponRate = (decimal?)null,
            floatingIndex = "SOFR",
            spreadBps = 185m,
            capRate = 9.5m,
            floorRate = 0.5m,
            stepSchedule = Array.Empty<object>(),
            inflationIndex = (string?)null,
            inflationBaseIndexValue = (decimal?)null,
            inflationIndexRatio = (decimal?)null,
            dayCount = "ACT/360",
            isCallable = true,
            callDate = "2030-06-15",
            issuerName = "Meridian Capital Corp",
            seniority = "SeniorSecured",
            subclass = "Corporate",
            par = 1000m,
            paymentFrequency = "Quarterly",
            legalFinalMaturity = "2036-06-15",
            preRefundDate = "2033-06-15",
            mandatoryPutDate = "2031-06-15",
            principalSchedule = new object[]
            {
                new { paymentDate = "2030-06-15", amount = 400m },
                new { paymentDate = "2031-06-15", amount = 400m }
            }
        },
        ["FxSpot"] = new { baseCurrency = "EUR", quoteCurrency = "USD" },
        ["Deposit"] = new
        {
            depositType = "TimeDeposit",
            institutionName = "First Meridian Bank",
            maturity = "2026-12-31",
            interestRate = 4.15m,
            dayCount = "ACT/365",
            isCallable = true
        },
        ["MoneyMarketFund"] = new
        {
            fundFamily = "Meridian Government MMF",
            sweepEligible = true,
            weightedAverageMaturityDays = 34,
            liquidityFeeEligible = true
        },
        ["CertificateOfDeposit"] = new
        {
            issuerName = "First Meridian Bank",
            maturity = "2027-09-30",
            couponRate = 4.4m,
            callableDate = "2026-09-30",
            dayCount = "ACT/365"
        },
        ["CommercialPaper"] = new
        {
            issuerName = "Meridian Funding LLC",
            maturity = "2026-11-15",
            discountRate = 5.05m,
            dayCount = "ACT/360",
            isAssetBacked = true
        },
        ["TreasuryBill"] = new
        {
            maturity = "2026-10-15",
            auctionDate = "2026-04-15",
            cusip = "912796YK4",
            discountRate = 5.12m
        },
        ["Repo"] = new
        {
            counterparty = "Meridian Prime Broker",
            startDate = "2026-08-12",
            endDate = "2026-08-19",
            repoRate = 5.3m,
            collateralType = "UST",
            haircut = 2m
        },
        ["CashSweep"] = new
        {
            programName = "Overnight Government Sweep",
            sweepVehicleType = "MoneyMarketFund",
            sweepFrequency = "Daily",
            targetAccountType = "Custody",
            yieldRate = 4.9m
        },
        ["OtherSecurity"] = new
        {
            category = "InsuranceLinkedNote",
            subType = "CatastropheBond",
            maturity = "2029-06-01",
            issuerName = "Meridian Re SPV",
            settlementType = "Cash"
        },
        ["CustomAsset"] = new
        {
            schemaVersion = SecurityMasterSchemaVersions.CustomAssetProfileTerms,
            category = "StructuredCredit",
            subType = "MBS",
            customProfileId = "structured-credit-io-po",
            profileVersion = 3,
            profileFields = new
            {
                tranche = "A1",
                collateralType = "AgencyMbs",
                originalFace = 25_000_000m,
                couponOrIndex = "SOFR+120"
            },
            profileApproval = new
            {
                approvedBy = "governance@meridian",
                approvedAtUtc = "2026-06-01T00:00:00Z",
                approvalReference = "profile:structured-credit-io-po:v3"
            },
            evidenceLinks = Array.Empty<object>()
        },
        ["Swap"] = new
        {
            effectiveDate = "2026-01-15",
            maturityDate = "2031-01-15",
            legs = new object[]
            {
                new { legType = "Fixed", currency = "USD", index = (string?)null, fixedRate = 3.75m },
                new { legType = "Floating", currency = "USD", index = "SOFR", fixedRate = (decimal?)null }
            }
        },
        ["DirectLoan"] = new
        {
            borrower = "Meridian Industrials LLC",
            maturity = "2030-03-31",
            referenceIndex = "SOFR",
            spreadBps = 425m,
            currentCouponRate = 9.55m,
            resetFrequency = "Quarterly",
            pricingSource = "IHSMarkit",
            covenants = new object[]
            {
                new { covenantType = "MaxLeverage", threshold = "4.5x", notes = "Tested quarterly" }
            },
            principalSchedule = new object[]
            {
                new { paymentDate = "2027-03-31", amount = 1_250_000m },
                new { paymentDate = "2028-03-31", amount = 1_250_000m }
            }
        },
        ["StructuredCredit"] = new
        {
            tranche = "B",
            poolId = "MRDN-2026-1",
            collateralType = "CLO",
            originalFace = 10_000_000m,
            currentFactor = 0.8235m,
            couponOrIndex = "SOFR+250",
            factorSchedule = "See trustee report 2026-07",
            factorScheduleEntries = new object[]
            {
                new { asOfDate = "2026-06-01", factor = 0.8412m },
                new { asOfDate = "2026-07-01", factor = 0.8235m }
            },
            maturity = "2031-06-15",
            structuredCreditKind = "Clo",
            seniority = "Mezzanine",
            attachmentPoint = 0.12m,
            detachmentPoint = 0.20m,
            weightedAverageCoupon = 7.85m,
            weightedAverageMaturityMonths = 58,
            weightedAverageLoanAgeMonths = 14,
            reinvestmentPeriodEnd = "2028-06-15",
            nonCallPeriodEnd = "2027-06-15"
        },
        ["PrivateFundInterest"] = new
        {
            gpSponsor = "Meridian Growth Partners",
            strategy = "Buyout",
            vintage = 2024,
            commitment = 5_000_000m,
            fundedAmount = 3_250_000m,
            unfundedAmount = 1_750_000m,
            navDate = "2026-06-30",
            lockup = "8y+2x1y"
        },
        ["PrivateCompanyEquity"] = new
        {
            issuer = "Meridian Robotics Inc",
            shareClass = "Series C Preferred",
            round = "Series C",
            ownershipPercent = 2.75m,
            costBasis = 4_000_000m,
            latestValuation = 6_500_000m,
            transferRestrictions = "ROFR + board consent"
        },
        ["RealEstateHolding"] = new
        {
            propertyType = "Industrial",
            addressOrMarket = "Dallas-Fort Worth",
            ownershipPercent = 45m,
            appraisalValue = 32_000_000m,
            valuationDate = "2026-03-31",
            debtStack = "Senior 60% LTV",
            sponsor = "Meridian Real Assets"
        },
        ["CommitmentGuarantee"] = new
        {
            counterparty = "Meridian Credit Bank",
            beneficiary = "PortCo Holdings",
            committedAmount = 12_000_000m,
            unfundedAmount = 7_000_000m,
            effectiveDate = "2026-01-01",
            expiryDate = "2029-01-01",
            feeRate = 0.75m,
            collateral = "Pledged receivables",
            covenants = new object[]
            {
                new { covenantType = "MinLiquidity", threshold = "$5m", notes = (string?)null }
            }
        },
        ["Commodity"] = new
        {
            commodityType = "Gold",
            denomination = "TroyOunce",
            contractSize = 100m
        },
        ["CryptoCurrency"] = new
        {
            baseCurrency = "BTC",
            quoteCurrency = "USD",
            network = "Bitcoin"
        },
        ["Cfd"] = new
        {
            underlyingAssetClass = "Equity",
            underlyingDescription = "SPX index CFD",
            leverage = 5m
        },
        ["Warrant"] = new
        {
            underlyingId = UnderlyingId,
            warrantType = "Call",
            strike = 12.5m,
            expiry = "2029-05-31",
            multiplier = 1m
        },
        ["FxForward"] = new
        {
            baseCurrency = "EUR",
            quoteCurrency = "USD",
            notional = 10_000_000m,
            forwardRate = 1.0925m,
            tradeDate = "2026-03-02",
            valueDate = "2026-09-02",
            settlementType = "Physical"
        },
        ["NonDeliverableForward"] = new
        {
            baseCurrency = "USD",
            quoteCurrency = "BRL",
            settlementCurrency = "USD",
            notional = 5_000_000m,
            forwardRate = 5.4150m,
            fixingDate = "2026-06-29",
            valueDate = "2026-07-01",
            fixingSource = "PTAX"
        },
        ["CreditDefaultSwap"] = new
        {
            referenceEntity = "Meridian Industries Inc",
            referenceObligation = "US59000AAB12",
            protectionSide = "Buy",
            notional = 10_000_000m,
            fixedCouponBps = 100m,
            effectiveDate = "2026-03-20",
            maturityDate = "2031-06-20",
            paymentFrequency = "Quarterly",
            dayCount = "ACT/360",
            seniority = "SeniorUnsecured",
            restructuringClause = "XR",
            upfrontPoints = 2.35m,
            recoveryRateAssumption = 0.4m,
            indexName = "CDX.NA.IG.46"
        },
        ["Swaption"] = new
        {
            payerReceiver = "Payer",
            exerciseStyle = "European",
            strikeRate = 0.0375m,
            expiry = "2027-03-15",
            underlyingEffectiveDate = "2027-03-17",
            underlyingMaturityDate = "2037-03-17",
            notional = 25_000_000m,
            floatingIndex = "SOFR",
            fixedLegPaymentFrequency = "SemiAnnual",
            fixedLegDayCount = "30/360",
            settlementType = "Physical"
        },
        ["CapFloor"] = new
        {
            capFloorType = "Collar",
            referenceIndex = "SOFR",
            capStrike = 0.05m,
            floorStrike = 0.02m,
            notional = 50_000_000m,
            effectiveDate = "2026-04-01",
            maturityDate = "2031-04-01",
            resetFrequency = "Quarterly",
            dayCount = "ACT/360",
            premiumAmount = 125_000m
        },
        ["StructuredNote"] = new
        {
            issuerName = "Meridian Bank plc",
            underlyingDescription = "S&P 500 Index",
            maturity = "2031-12-15",
            issueDate = "2026-12-15",
            denomination = 1000m,
            principalProtectionPct = 1m,
            participationRate = 0.85m,
            returnCap = 0.4m,
            couponRate = 0.01m,
            paymentFrequency = "Annual",
            barrierLevel = 0.6m
        },
        ["InvestmentFund"] = new
        {
            fundType = "ETF",
            fundFamily = "Meridian Funds",
            navCurrency = "USD",
            distributionPolicy = "Distributing",
            isStableNav = false,
            pricingSource = "Bloomberg"
        }
    };

    public static TheoryData<string> DeclaredAssetClasses()
    {
        var data = new TheoryData<string>();
        foreach (var assetClass in SecurityAssetTermsSchema.AssetClasses)
        {
            data.Add(assetClass);
        }

        return data;
    }

    [Fact]
    public void FullPayloads_CoverExactlyTheDeclaredAssetClasses()
    {
        FullPayloads.Keys.Should().BeEquivalentTo(
            SecurityAssetTermsSchema.AssetClasses,
            "every asset class the schema declares needs a fully-populated round-trip payload, " +
            "and payloads for undeclared classes indicate schema drift");
    }

    [Theory]
    [MemberData(nameof(DeclaredAssetClasses))]
    public void FullPayload_DeclaresEverySchemaField(string assetClass)
    {
        var payloadKeys = PayloadKeys(assetClass);
        // The fully-populated payloads are WRITES, so they carry what the node writes; a term it
        // only reads (ADR-024) has its own readable twin below.
        foreach (var field in SecurityAssetTermsSchema.WritableFields(assetClass).Where(field => field.SinceTermsVersion <= SecurityAssetClassCatalog.GetStampFloor(assetClass)))
        {
            payloadKeys.Should().Contain(
                field.Key,
                $"the '{assetClass}' round-trip payload must exercise declared field '{field.Key}' " +
                "(use an explicit null when the variant cannot carry it)");
        }
    }

    [Theory]
    [MemberData(nameof(DeclaredAssetClasses))]
    public void FullPayload_DeclaresItsFormatAndAssetClassTermsVersion(string assetClass)
    {
        var serialized = SerializeThroughDomain(assetClass, FullPayloads[assetClass]);

        if (string.Equals(assetClass, "CustomAsset", StringComparison.Ordinal))
        {
            // The profile document is emitted verbatim and resolves to the custom-profile family by shape.
            SecurityTermsEnvelope.ResolveFormat(serialized).Should().Be(SecurityTermsFormats.CustomProfile);
            return;
        }

        serialized.GetProperty(SecurityTermsEnvelope.FormatKey).GetString().Should().Be(SecurityTermsFormats.Flat);
        serialized.GetProperty(SecurityTermsEnvelope.AssetClassTermsVersionKey).GetInt32()
            .Should().Be(SecurityAssetClassCatalog.GetStampFloor(assetClass));
        SecurityTermsEnvelope.ResolveFormat(serialized).Should().Be(SecurityTermsFormats.Flat);
    }

    [Theory]
    [MemberData(nameof(DeclaredAssetClasses))]
    public void FullPayload_SerializesToExactlyTheDeclaredFieldSet(string assetClass)
    {
        var serialized = SerializeThroughDomain(assetClass, FullPayloads[assetClass]);
        var serializedKeys = ElementKeys(serialized);
        serializedKeys.RemoveWhere(SecurityTermsEnvelope.IsReservedKey);

        var documentStamp = SecurityTermsEnvelope.ResolveAssetClassTermsVersion(serialized);
        var declaredKeys = SecurityAssetTermsSchema.WritableFields(assetClass)
            .Where(field => field.SinceTermsVersion <= documentStamp)
            .Select(static field => field.Key)
            .ToHashSet(StringComparer.Ordinal);

        if (string.Equals(assetClass, "CustomAsset", StringComparison.Ordinal))
        {
            // The custom-asset document is opaque and profile-governed: dynamic keys are expected,
            // but the envelope the platform depends on must always be present.
            foreach (var field in SecurityAssetTermsSchema.Fields(assetClass).Where(static f => f.Required))
            {
                serializedKeys.Should().Contain(
                    field.Key, $"custom-asset envelope field '{field.Key}' must survive serialization");
            }

            return;
        }

        serializedKeys.Should().BeEquivalentTo(
            declaredKeys,
            $"the serialized '{assetClass}' payload and SecurityAssetTermsSchema must declare the same field set — " +
            "a field on one side only is codec drift (a value either unreadable or silently dropped)");
    }

    [Theory]
    [MemberData(nameof(DeclaredAssetClasses))]
    public void FullPayload_RoundTripsByteStableThroughBothCodecs(string assetClass)
    {
        AssertRoundTripIsByteStable(assetClass, FullPayloads[assetClass]);
    }

    [Fact]
    public void Bond_FixedAndZeroCouponVariants_RoundTripByteStable()
    {
        AssertRoundTripIsByteStable("Bond", new
        {
            maturity = "2030-01-01",
            issueDate = "2024-01-01",
            couponType = "Fixed",
            couponRate = 4.25m,
            dayCount = "30/360",
            isCallable = false,
            issuerName = "ACME Corp",
            seniority = "Senior",
            subclass = "Corporate",
            par = 1000m,
            paymentFrequency = "SemiAnnual"
        });

        AssertRoundTripIsByteStable("Bond", new
        {
            maturity = "2030-01-01",
            couponType = "ZeroCoupon",
            isCallable = false,
            subclass = "Sovereign"
        });
    }

    [Fact]
    public void Bond_StepCouponVariant_RoundTripsByteStable()
    {
        // Step-rate bonds were previously classifiable (BondSubclass.StepRate) but not computable —
        // BondCouponStructure had no schedule case. The dated step schedule must survive the codec
        // loop so accrual/projection math can resolve the rate per period.
        AssertRoundTripIsByteStable("Bond", new
        {
            maturity = "2032-06-30",
            issueDate = "2026-06-30",
            couponType = "Step",
            stepSchedule = new object[]
            {
                new { effectiveDate = "2026-06-30", rate = 3.0m },
                new { effectiveDate = "2028-06-30", rate = 4.0m },
                new { effectiveDate = "2030-06-30", rate = 5.0m }
            },
            dayCount = "30/360",
            isCallable = true,
            callDate = "2028-06-30",
            subclass = "StepRate",
            par = 1000m,
            paymentFrequency = "SemiAnnual"
        });
    }

    [Fact]
    public void Bond_InflationLinkedVariant_RoundTripsByteStable()
    {
        // Inflation-linked bonds previously had nowhere to put an index ratio; the real rate rides
        // the couponRate slot (discriminated by couponType) and the indexation fields must survive.
        AssertRoundTripIsByteStable("Bond", new
        {
            maturity = "2036-01-15",
            issueDate = "2026-01-15",
            couponType = "InflationLinked",
            couponRate = 1.25m,
            inflationIndex = "CPI-U",
            inflationBaseIndexValue = 305.109m,
            inflationIndexRatio = 1.0432m,
            dayCount = "ACT/ACT",
            isCallable = false,
            subclass = "InflationLinked",
            par = 1000m,
            paymentFrequency = "SemiAnnual"
        });
    }

    [Fact]
    public void Equity_LegacyRawOtherClassification_ReadCanonicalizesAndThenRoundTripsByteStable()
    {
        // Rows written before the serializer emitted the "Other" discriminant carry the raw label
        // in the classification slot. The READ path must tolerate them (Other(raw)) — the WRITE
        // path now rejects unknown discriminants outright — and the canonical form they
        // re-serialize to must itself be stable.
        var legacyProjection = new SecurityProjectionRecord(
            Guid.NewGuid(),
            "Equity",
            SecurityStatusDto.Active,
            "Legacy tracking stock",
            "USD",
            "InternalCode",
            "LEGACY-EQ-1",
            JsonSerializer.SerializeToElement(new { displayName = "Legacy tracking stock", currency = "USD" }),
            JsonSerializer.SerializeToElement(new { shareClass = "T", classification = "TrackingStock" }),
            JsonSerializer.SerializeToElement(new
            {
                sourceSystem = "schema-round-trip-tests",
                asOf = "2026-01-01T00:00:00+00:00",
                updatedBy = "schema-round-trip-tests"
            }),
            1,
            new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            null,
            [new SecurityIdentifierDto(SecurityIdentifierKind.InternalCode, "LEGACY-EQ-1", true, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero))],
            []);

        var record = SecurityMasterMapping.ToRecord(legacyProjection);
        var canonical = JsonDocument
            .Parse(new SecurityMasterSnapshotWrapper(record).AssetSpecificTermsJson)
            .RootElement.Clone();

        canonical.GetProperty("classification").GetString().Should().Be("Other");
        canonical.GetProperty("otherClassification").GetString().Should().Be("TrackingStock");

        AssertRoundTripIsByteStable("Equity", JsonSerializer.Deserialize<object>(canonical.GetRawText())!);
    }

    [Theory]
    [MemberData(nameof(DeclaredAssetClasses))]
    public void FullPayload_UsesDeclaredValuesForEveryDiscriminant(string assetClass)
    {
        // The vocabularies are only a contract if the canonical payloads honour them. A payload that
        // drifted off the declared values would still round-trip byte-stably (the codec is what it
        // is) while proving nothing about the vocabulary the write path now enforces.
        var payload = JsonSerializer.SerializeToElement(FullPayloads[assetClass]);

        foreach (var field in SecurityAssetTermsSchema.DiscriminantFields(assetClass))
        {
            if (!payload.TryGetProperty(field.Key, out var value) || value.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            field.Allows(value.GetString()).Should().BeTrue(
                $"the '{assetClass}' payload's '{field.Key}' value '{value.GetString()}' must be one of the " +
                $"declared vocabulary members ({string.Join(", ", field.AllowedValues)})");
        }
    }

    [Theory]
    [InlineData("paymentFrequency", "every other tuesday", "coupon frequency")]
    [InlineData("paymentFrequency", "Weekly", "coupon frequency")]
    [InlineData("frequency", "every other tuesday", "coupon frequency")]
    [InlineData("dayCount", "lunar", "day-count convention")]
    [InlineData("dayCountConvention", "lunar", "day-count convention")]
    public void Swap_UnrecognizedLegConvention_IsRejectedOnWrite(string key, string value, string expectedConvention)
    {
        // Conventions declared on the swap-leg elements are enforced on write like top-level ones:
        // otherwise a leg could persist a cadence or basis every typed reader then reads as unknown.
        var leg = new Dictionary<string, object?>
        {
            ["legType"] = "Fixed",
            ["currency"] = "USD",
            ["fixedRate"] = 0.04m,
            ["exchangesPrincipal"] = false,
            [key] = value
        };

        FluentActions.Invoking(() => CreateSnapshot("Swap", new
        {
            effectiveDate = "2026-01-15",
            maturityDate = "2031-01-15",
            legs = new object[] { leg }
        }))
            .Should().Throw<InvalidOperationException>()
            .WithMessage($"*'{value}' is not a recognized {expectedConvention}*legs[].{key}*");
    }

    [Fact]
    public void Swap_RecognizedLegConventions_AreAcceptedOnWrite()
        => FluentActions.Invoking(() => CreateSnapshot("Swap", new
        {
            effectiveDate = "2026-01-15",
            maturityDate = "2031-01-15",
            legs = new object[]
            {
                new { legType = "Fixed", currency = "USD", fixedRate = 0.04m, paymentFrequency = "Semi-Annual", dayCount = "30/360", exchangesPrincipal = false },
                new { legType = "Floating", currency = "USD", index = "SOFR", frequency = "3M", dayCountConvention = "ACT/360", exchangesPrincipal = false }
            }
        }))
            .Should().NotThrow();

    [Fact]
    public void Bond_UndeclaredCouponType_IsRejectedOnWrite()
    {
        // The coupon default used to be open: any unrecognized couponType fell through to Fixed, so a
        // typo persisted as a fixed-rate bond and silently dropped the structure the operator named
        // (here the floating index and spread). couponType has no escape — the label is not preserved
        // anywhere — so the write must fail rather than re-type the instrument.
        FluentActions.Invoking(() => CreateSnapshot("Bond", new
        {
            maturity = "2035-06-15",
            couponType = "Floter",
            floatingIndex = "SOFR",
            spreadBps = 185m,
            isCallable = false,
            subclass = "Corporate"
        }))
            .Should().Throw<InvalidOperationException>()
            .WithMessage("*SM_TERM_VALUE_NOT_ALLOWED*couponType*Floter*")
            .WithMessage("*Fixed, Floating, ZeroCoupon, Step, InflationLinked*");
    }

    [Theory]
    [InlineData("dividendType", "Participating", "SM_TERM_VALUE_NOT_ALLOWED")]
    [InlineData("liquidationPreference.kind", "Junior", "SM_TERM_VALUE_NOT_ALLOWED")]
    // A mistyped optional member was read as absent and silently dropped; it is now refused.
    [InlineData("dividendRate", "6.25", "SM_TERM_TYPE_INVALID")]
    public void Equity_PreferredTermOutsideItsDeclaredShape_IsRejectedOnWrite(string path, string value, string code)
    {
        // preferredTerms has a declared inner shape, so the schema validator walks it: a value the
        // shape does not allow is refused with the schema's code.
        var payload = JsonNode.Parse(JsonSerializer.Serialize(new
        {
            classification = "Preferred",
            preferredTerms = new
            {
                dividendType = "Cumulative",
                liquidationPreference = new { kind = "Pari" }
            }
        }))!.AsObject();
        var segments = path.Split('.');
        var container = payload["preferredTerms"]!.AsObject();
        foreach (var segment in segments[..^1])
            container = container[segment]!.AsObject();
        container[segments[^1]] = value;

        FluentActions.Invoking(() => CreateSnapshot("Equity", payload))
            .Should().Throw<InvalidOperationException>()
            .WithMessage($"*{code}*{segments[^1]}*");
    }

    [Theory]
    [InlineData("Floter", "SOFR", "*couponType*Floter*")]
    [InlineData("Floating", null, "*floatingIndex*")]
    public void Bond_CouponRefusal_IsReportedBeforeAMissingMaturity_OnWrite(string couponType, string? floatingIndex, string expected)
    {
        // The generated Bond decode builds its fields in record order, dates first; the coupon
        // contract was always read first on a write, so the refusal a caller sees names the coupon.
        var payload = new Dictionary<string, object?> { ["couponType"] = couponType, ["isCallable"] = false, ["subclass"] = "Corporate" };
        if (floatingIndex is not null)
            payload["floatingIndex"] = floatingIndex;

        FluentActions.Invoking(() => CreateSnapshot("Bond", payload))
            .Should().Throw<InvalidOperationException>()
            .WithMessage(expected);
    }

    [Theory]
    [InlineData("weightedAverageMaturityMonths", 1.5, "a whole number")]
    [InlineData("weightedAverageCoupon", "seven", "a decimal number")]
    [InlineData("reinvestmentPeriodEnd", "someday", "an ISO-8601 date")]
    [InlineData("structuredCreditKind", 42, "a string")]
    [InlineData("seniority", 42, "a string")]
    public void StructuredCredit_MalformedOptionalTrancheTerm_IsRejectedOnWrite(string property, object value, string expected)
    {
        // The typed tranche terms are optional, but a supplied value that does not parse as its
        // declared type must not be read as absent: the canonical serializer would persist null and
        // silently discard what the caller sent.
        var payload = new Dictionary<string, object?>
        {
            ["tranche"] = "A-1",
            ["collateralType"] = "CLO",
            ["originalFace"] = 1_000_000m,
            ["couponOrIndex"] = "SOFR+250",
            ["maturity"] = "2031-06-15",
            [property] = value
        };

        FluentActions.Invoking(() => CreateSnapshot("StructuredCredit", payload))
            .Should().Throw<InvalidOperationException>()
            .WithMessage($"*SM_TERM_TYPE_INVALID*{property}*");
    }

    [Fact]
    public void StructuredCredit_MalformedOptionalTrancheTerm_StillReadsAsUnset()
    {
        // Read tolerance: a stored row carrying a malformed optional term stays loadable, with the
        // term unset. Only the WRITE is refused.
        var legacyTerms = JsonSerializer.SerializeToElement(new
        {
            tranche = "A-1",
            collateralType = "CLO",
            originalFace = 1_000_000m,
            couponOrIndex = "SOFR+250",
            weightedAverageMaturityMonths = 1.5m
        });

        var record = SecurityMasterMapping.ToRecord(LegacyProjection("StructuredCredit", legacyTerms));

        var terms = ((SecurityKind.StructuredCredit)record.Kind).Item;
        terms.WeightedAverageMaturityMonths.Should().BeNull();
    }

    [Fact]
    public void StructuredCredit_KindLabel_MatchesCaseInsensitively_AndCanonicalises()
    {
        // The taxonomy validator accepts governed labels case-insensitively, so the mapper must too:
        // a provider's "interestonly" has to drive the typed IO semantics, not land in
        // OtherStructuredCreditKind and switch the IO flag off.
        var snapshot = CreateSnapshot("StructuredCredit", new
        {
            tranche = "IO-1",
            collateralType = "AgencyPool",
            originalFace = 1_000_000m,
            couponOrIndex = "5.5",
            structuredCreditKind = "interestonly"
        });

        var terms = ((SecurityKind.StructuredCredit)snapshot.Record.Kind).Item;
        terms.Kind.Should().NotBeNull();
        terms.Kind!.Value.Should().Be(StructuredCreditKind.InterestOnly);
        using var document = JsonDocument.Parse(snapshot.AssetSpecificTermsJson);
        document.RootElement.GetProperty("structuredCreditKind").GetString().Should().Be("InterestOnly");
    }

    [Fact]
    public void Bond_UndeclaredCouponType_StillReadsAsAFixedCoupon()
    {
        // The other half of the read-tolerant/write-strict split: a row already carrying an
        // unrecognized coupon type must stay loadable. Only the WRITE is refused.
        var legacyTerms = JsonSerializer.SerializeToElement(new
        {
            maturity = "2035-06-15",
            couponType = "Floter",
            couponRate = 4.25m,
            dayCount = "30/360",
            isCallable = false,
            subclass = "Corporate"
        });

        var record = SecurityMasterMapping.ToRecord(LegacyProjection("Bond", legacyTerms));

        var canonical = JsonDocument
            .Parse(new SecurityMasterSnapshotWrapper(record).AssetSpecificTermsJson)
            .RootElement.Clone();
        canonical.GetProperty("couponType").GetString().Should().Be("Fixed");
        canonical.GetProperty("couponRate").GetDecimal().Should().Be(4.25m);
    }

    [Fact]
    public void Bond_NonStringCouponType_IsRejectedOnWrite()
    {
        // A present token of the wrong KIND reaches the decode sites as if it were absent —
        // GetOptionalString erases a number to null — so without an explicit kind check the write
        // persists the missing-value default (Fixed) and discards the floating index and spread the
        // payload named. Exactly the silent rewrite an undeclared spelling causes, by another route.
        FluentActions.Invoking(() => CreateSnapshot("Bond", new
        {
            maturity = "2035-06-15",
            couponType = 123,
            floatingIndex = "SOFR",
            spreadBps = 185m,
            isCallable = false,
            subclass = "Corporate"
        }))
            .Should().Throw<InvalidOperationException>()
            .WithMessage("*SM_TERM_TYPE_INVALID*couponType*");
    }

    [Fact]
    public void Option_NonStringExerciseStyle_IsRejectedOnWrite()
    {
        // Same hole on the dropped-value field with no bespoke decode arm: the style would be
        // erased to null and re-emitted as null, losing it without a word.
        FluentActions.Invoking(() => CreateSnapshot("Option", new
        {
            underlyingId = UnderlyingId,
            putCall = "Call",
            strike = 105.5m,
            expiry = "2027-12-17",
            multiplier = 100m,
            exerciseStyle = true,
            isAdjusted = false
        }))
            .Should().Throw<InvalidOperationException>()
            .WithMessage("*SM_TERM_TYPE_INVALID*exerciseStyle*");
    }

    [Fact]
    public void Bond_ExplicitlyNullCouponType_KeepsTheDocumentedFixedDefault()
    {
        // An explicit JSON null is absence, not a wrong-kind token: it carries no discriminant to
        // lose, so it keeps the documented default rather than being refused.
        var canonical = SerializeThroughDomain("Bond", new
        {
            maturity = "2035-06-15",
            couponType = (string?)null,
            couponRate = 4.25m,
            isCallable = false,
            subclass = "Corporate"
        });

        canonical.GetProperty("couponType").GetString().Should().Be("Fixed");
        canonical.GetProperty("couponRate").GetDecimal().Should().Be(4.25m);
    }

    [Fact]
    public void Option_UndeclaredExerciseStyle_IsRejectedOnWrite()
    {
        // exerciseStyle has no bespoke decode arm — an unrecognized style just reads as None and the
        // value disappears. It is the schema-driven backstop in the write-mode mapping, not a
        // hand-written check, that refuses this write.
        FluentActions.Invoking(() => CreateSnapshot("Option", new
        {
            underlyingId = UnderlyingId,
            putCall = "Call",
            strike = 105.5m,
            expiry = "2027-12-17",
            multiplier = 100m,
            exerciseStyle = "Asian",
            isAdjusted = false
        }))
            .Should().Throw<InvalidOperationException>()
            .WithMessage("*SM_TERM_VALUE_NOT_ALLOWED*exerciseStyle*Asian*");
    }

    [Fact]
    public void FieldEditValidator_RejectsAnUndeclaredDiscriminantValueAndAcceptsADeclaredOne()
    {
        // The operator edit surface stages values that the canonical write path will later have to
        // accept. Letting an out-of-vocabulary discriminant through would put a draft, a revision,
        // and a provenance row behind a value the codec refuses.
        SecurityAssetTermsFieldEditValidator
            .TryValidate("Bond", "assetSpecificTerms.couponType", "Floter", out _, out var error)
            .Should().BeFalse();
        error.Should().Contain("Fixed, Floating, ZeroCoupon, Step, InflationLinked");

        SecurityAssetTermsFieldEditValidator
            .TryValidate("Bond", "assetSpecificTerms.couponType", "Step", out var canonicalPath, out error)
            .Should().BeTrue(error);
        canonicalPath.Should().Be("assetSpecificTerms.couponType");
    }

    [Fact]
    public void FieldEditValidator_RejectsADiscriminantSpeltInTheWrongCase()
    {
        // The codecs switch on exact spellings, so a case variant is exactly as undecodable as a
        // typo — "floating" would fall through to the Fixed arm just like "Floter".
        SecurityAssetTermsFieldEditValidator
            .TryValidate("Bond", "assetSpecificTerms.couponType", "floating", out _, out var error)
            .Should().BeFalse();
        error.Should().Contain("'floating' is not a declared 'couponType' value");
    }

    [Fact]
    public void FieldEditValidator_PointsAnUndeclaredEquityClassificationAtTheEscape()
    {
        // classification is the one vocabulary with an escape, so its rejection has to name it —
        // "Other" plus otherClassification is the supported way to carry a label outside the list.
        SecurityAssetTermsFieldEditValidator
            .TryValidate("Equity", "assetSpecificTerms.classification", "TrackingStock", out _, out var error)
            .Should().BeFalse();
        error.Should().Contain("Use 'Other' with 'otherClassification'");
    }

    [Fact]
    public void CustomAsset_ProfileEnvelope_SurvivesTheDomainAsAFirstClassKind()
    {
        var snapshot = CreateSnapshot("CustomAsset", FullPayloads["CustomAsset"]);

        // Regression anchor: CustomAsset previously collapsed into OtherSecurity, so the snapshot's
        // asset class came back "OtherSecurity" and the profile envelope was dropped on amend.
        snapshot.AssetClass.Should().Be("CustomAsset");

        using var document = JsonDocument.Parse(snapshot.AssetSpecificTermsJson);
        document.RootElement.GetProperty("customProfileId").GetString().Should().Be("structured-credit-io-po");
        document.RootElement.GetProperty("profileVersion").GetInt32().Should().Be(3);
        document.RootElement.GetProperty("profileFields").GetProperty("tranche").GetString().Should().Be("A1");
        document.RootElement.GetProperty("profileApproval").GetProperty("approvedBy").GetString()
            .Should().Be("governance@meridian");
        document.RootElement.GetProperty("category").GetString().Should().Be("StructuredCredit");
    }

    /// <summary>
    /// A stored row as a node that did not write it sees it: the projection goes straight into the
    /// READ mapping, with no create command and therefore no write-mode validation in the way.
    /// </summary>
    internal static SecurityProjectionRecord LegacyProjection(string assetClass, JsonElement assetSpecificTerms)
    {
        var asOf = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        return new SecurityProjectionRecord(
            Guid.NewGuid(),
            assetClass,
            SecurityStatusDto.Active,
            $"Legacy {assetClass}",
            "USD",
            "InternalCode",
            $"LEGACY-{assetClass}-1",
            JsonSerializer.SerializeToElement(new { displayName = $"Legacy {assetClass}", currency = "USD" }),
            assetSpecificTerms,
            JsonSerializer.SerializeToElement(new
            {
                sourceSystem = "schema-round-trip-tests",
                asOf = "2026-01-01T00:00:00+00:00",
                updatedBy = "schema-round-trip-tests"
            }),
            1,
            asOf,
            null,
            [new SecurityIdentifierDto(SecurityIdentifierKind.InternalCode, $"LEGACY-{assetClass}-1", true, asOf)],
            []);
    }

    private static HashSet<string> PayloadKeys(string assetClass)
        => ElementKeys(JsonSerializer.SerializeToElement(FullPayloads[assetClass]));

    private static HashSet<string> ElementKeys(JsonElement element)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            keys.Add(property.Name);
        }

        return keys;
    }

    /// <summary>
    /// Runs a payload once through the real codec seam (C# deserializer → F# domain → F# serializer)
    /// and returns the canonical serialized asset-specific-terms document.
    /// </summary>
    internal static JsonElement SerializeThroughDomain(string assetClass, object payload)
    {
        var snapshot = CreateSnapshot(assetClass, payload);
        return JsonDocument.Parse(snapshot.AssetSpecificTermsJson).RootElement.Clone();
    }

    internal static SecurityProjectionRecord AssertRoundTripIsByteStable(string assetClass, object payload)
    {
        var snapshot = CreateSnapshot(assetClass, payload);
        var firstPass = snapshot.AssetSpecificTermsJson;

        var projection = SecurityMasterMapping.ToProjection(snapshot);
        var record = SecurityMasterMapping.ToRecord(projection);
        var secondPass = new SecurityMasterSnapshotWrapper(record).AssetSpecificTermsJson;

        secondPass.Should().Be(
            firstPass,
            $"the '{assetClass}' codec loop (serialize → deserialize → serialize) must be lossless");
        return projection;
    }

    private static SecurityMasterSnapshotWrapper CreateSnapshot(string assetClass, object payload)
    {
        var command = SecurityMasterMapping.ToCreateCommand(CreateRequest(assetClass, JsonSerializer.SerializeToElement(payload)));
        var result = SecurityMasterCommandFacade.Create(command);

        result.IsSuccess.Should().BeTrue(
            string.Join("; ", result.ErrorDetails.Select(error => $"[{error.Code}] {error.Message}")));
        result.Snapshot.Should().NotBeNull();
        return result.Snapshot;
    }

    private static CreateSecurityRequest CreateRequest(string assetClass, JsonElement assetSpecificTerms)
    {
        var effectiveFrom = new DateTimeOffset(2026, 8, 1, 0, 0, 0, TimeSpan.Zero);
        return new CreateSecurityRequest(
            SecurityId: Guid.NewGuid(),
            AssetClass: assetClass,
            CommonTerms: JsonSerializer.SerializeToElement(new
            {
                displayName = $"{assetClass} schema round-trip",
                currency = "USD"
            }),
            AssetSpecificTerms: assetSpecificTerms,
            Identifiers:
            [
                new SecurityIdentifierDto(SecurityIdentifierKind.InternalCode, $"SCHEMA-{assetClass}", true, effectiveFrom)
            ],
            EffectiveFrom: effectiveFrom,
            SourceSystem: "schema-round-trip-tests",
            UpdatedBy: "schema-round-trip-tests",
            SourceRecordId: $"{assetClass}-schema-round-trip",
            Reason: "SecurityAssetTermsSchema round-trip guard");
    }
}

param(
    [string]$DateStamp = (Get-Date).ToString("yyyy-MM-dd"),
    [string]$OutputRoot = "artifacts/provider-validation/_automation",
    [string]$SummaryJsonPath = "",
    [string]$OperatorSignoffPath = "",
    # The paper run this packet supports for live promotion, and that run's input hash. Give both or neither.
    [string]$PromotionRunId = "",
    [string]$PromotionInputHashSha256 = "",
    [switch]$AllowFailedSummary,
    [string]$CheckpointPath = "",
    [string[]]$ForceCheckpointStep = @(),
    [switch]$AllowCheckpointInputMismatch
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest
. (Join-Path $PSScriptRoot 'SharedPreflight.ps1')

$PromotionRunId = $PromotionRunId.Trim()
$PromotionInputHashSha256 = $PromotionInputHashSha256.Trim().ToLowerInvariant()
if ([string]::IsNullOrEmpty($PromotionRunId) -ne [string]::IsNullOrEmpty($PromotionInputHashSha256)) {
    throw "Specify both -PromotionRunId and -PromotionInputHashSha256, or neither."
}
if (-not [string]::IsNullOrEmpty($PromotionInputHashSha256) -and $PromotionInputHashSha256 -notmatch '^[0-9a-f]{64}$') {
    throw "-PromotionInputHashSha256 must be a 64-character hexadecimal SHA-256."
}

$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
. (Join-Path $PSScriptRoot "SharedCheckpoint.ps1")
$summaryDir = Join-Path (Join-Path $repoRoot $OutputRoot) $DateStamp

if ([string]::IsNullOrWhiteSpace($SummaryJsonPath)) {
    $SummaryJsonPath = Join-Path $summaryDir "wave1-validation-summary.json"
}
else {
    $SummaryJsonPath = [System.IO.Path]::GetFullPath($SummaryJsonPath)
    $summaryDir = Split-Path -Parent $SummaryJsonPath
}

$preflight = Invoke-MeridianPreflight `
    -Scenario 'dk1-pilot-parity-packet' `
    -RequiredPaths @($SummaryJsonPath) `
    -WritableDirectories @($summaryDir) `
    -AllowWarnings

if (-not [string]::IsNullOrWhiteSpace($OperatorSignoffPath) -and -not (Test-Path -LiteralPath $OperatorSignoffPath)) {
    $preflight.blockingChecks += [pscustomobject]@{
        check = "path.operatorSignoff"
        message = "Operator sign-off file was not found: $OperatorSignoffPath"
        recommendation = "Provide a valid operator sign-off path or omit -OperatorSignoffPath."
    }
    $preflight.status = 'blocked'
    $preflight.nextAction = 'Resolve blocking checks and rerun preflight.'
}

if ($preflight.status -eq 'blocked') {
    $preflightPath = Join-Path $summaryDir 'preflight.json'
    $preflight | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $preflightPath -Encoding utf8
    throw "Preflight failed. See '$preflightPath' for diagnostics."
}
if ([string]::IsNullOrWhiteSpace($CheckpointPath)) {
    $CheckpointPath = Join-Path $summaryDir "dk1-pilot-parity-packet.checkpoint.json"
}

$summary = Get-Content -Raw -LiteralPath $SummaryJsonPath | ConvertFrom-Json
$checkpoint = Initialize-MeridianCheckpoint `
    -Workflow "generate-dk1-pilot-parity-packet" `
    -CheckpointPath $CheckpointPath `
    -InputObject ([ordered]@{
        dateStamp = $DateStamp
        outputRoot = $OutputRoot
        summaryJsonPath = $SummaryJsonPath
        operatorSignoffPath = $OperatorSignoffPath
        allowFailedSummary = [bool]$AllowFailedSummary
        promotionRunId = $PromotionRunId
        promotionInputHashSha256 = $PromotionInputHashSha256
    }) `
    -ForceStep $ForceCheckpointStep `
    -AllowInputMismatch:$AllowCheckpointInputMismatch

$requiredSamples = @(
    [ordered]@{
        id = "DK1-ALPACA-QUOTE-GOLDEN"
        provider = "Alpaca"
        requiredStep = "Alpaca core provider confidence"
        requiredEvidenceAnchors = @(
            "tests/Meridian.Tests/TestData/Golden/alpaca-quote-pipeline.json",
            "AlpacaQuotePipelineGoldenTests"
        )
    },
    [ordered]@{
        id = "DK1-ALPACA-PARSER-EDGE-CASES"
        provider = "Alpaca"
        requiredStep = "Alpaca core provider confidence"
        requiredEvidenceAnchors = @(
            "AlpacaMessageParsingTests",
            "AlpacaQuoteRoutingTests",
            "AlpacaCredentialAndReconnectTests"
        )
    },
    [ordered]@{
        id = "DK1-ROBINHOOD-SUPPORTED-SURFACE"
        provider = "Robinhood"
        requiredStep = "Robinhood supported surface"
        requiredEvidenceAnchors = @(
            "RobinhoodMarketDataClientTests",
            "RobinhoodBrokerageGatewayTests",
            "artifacts/provider-validation/robinhood/2026-04-09/manifest.json"
        )
    },
    [ordered]@{
        id = "DK1-YAHOO-HISTORICAL-FALLBACK"
        provider = "Yahoo"
        requiredStep = "Yahoo historical-only core provider"
        requiredEvidenceAnchors = @(
            "YahooFinanceHistoricalDataProviderTests",
            "YahooFinanceIntradayContractTests"
        )
    }
)

$requiredDocs = @(
    [ordered]@{
        name = "DK1 pilot parity runbook"
        path = "docs/status/evidence/dk1-pilot-parity-runbook.md"
        gate = "parity"
        requiredTokens = @(
            "DK1-ALPACA-QUOTE-GOLDEN",
            "DK1-ALPACA-PARSER-EDGE-CASES",
            "DK1-ROBINHOOD-SUPPORTED-SURFACE",
            "DK1-YAHOO-HISTORICAL-FALLBACK",
            "ready-for-operator-review"
        )
    },
    [ordered]@{
        name = "DK1 trust rationale mapping"
        path = "docs/status/evidence/dk1-trust-rationale-mapping.md"
        gate = "explainability"
        requiredTokens = @(
            "signalSource",
            "reasonCode",
            "recommendedAction",
            "HEALTHY_BASELINE",
            "PROVIDER_STREAM_DEGRADED",
            "RECONNECT_INSTABILITY",
            "ERROR_RATE_SPIKE",
            "LATENCY_REGRESSION",
            "PARITY_DRIFT_DETECTED",
            "DATA_COMPLETENESS_GAP",
            "CALIBRATION_STALE"
        )
    },
    [ordered]@{
        name = "DK1 baseline trust thresholds"
        path = "docs/status/evidence/dk1-baseline-trust-thresholds.md"
        gate = "calibration"
        requiredTokens = @(
            "Composite trust score",
            "Connection stability score",
            "Error-rate score",
            "Latency score",
            "Reconnect score",
            "False-positive / false-negative review process",
            "FP rate",
            "FN rate",
            "Exit criterion for DK1 calibration gate"
        )
    },
    [ordered]@{
        name = "Provider validation matrix"
        path = "docs/reference/provider-validation-matrix.md"
        gate = "parity"
        requiredTokens = @(
            "Alpaca core provider confidence",
            "Robinhood supported surface",
            "Yahoo historical and fallback confidence",
            "Checkpoint reliability",
            "Parquet L2 flush behavior",
            "pilotReplaySampleSet",
            "searchDependencyReview"
        )
    }
)

$requiredSearchDependencies = @(
    [ordered]@{
        provider = "OpenFIGI"
        dependency = "Identifier mapping API"
        risk = "Quota, uptime, and mapping ambiguity can degrade symbol-search confidence outside broker/runtime lanes."
        governanceAction = "Represent in DK1 packet searchDependencyReview and require operator packet binding before DK1 sign-off."
        evidenceAnchors = @(
            "OpenFigiClientTests",
            "OpenFigiClientAmbiguityTests",
            "docs/reference/provider-validation-matrix.md"
        )
    },
    [ordered]@{
        provider = "EDGAR"
        dependency = "SEC company ticker and reference-data endpoints"
        risk = "Public endpoint availability and policy/backoff requirements can degrade reference-data lookup quality outside broker/runtime lanes."
        governanceAction = "Represent in DK1 packet searchDependencyReview and keep EDGAR out of runtime corporate-action readiness unless adapter evidence exists."
        evidenceAnchors = @(
            "EdgarSymbolSearchProviderTests",
            "EdgarReferenceDataProviderTests",
            "docs/reference/provider-validation-matrix.md"
        )
    }
)

$requiredOperatorOwners = @("Data", "Provider Reliability", "Trading")

$script:SummarySteps = if ($summary.PSObject.Properties.Name -contains "steps") { @($summary.steps) } else { @() }

function ConvertTo-RelativePath {
    param([Parameter(Mandatory)][string]$Path)

    $fullPath = [System.IO.Path]::GetFullPath($Path)
    if ($fullPath.StartsWith($repoRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
        return $fullPath.Substring($repoRoot.Length + 1).Replace('\', '/')
    }

    return $fullPath
}

function Get-StepStatus {
    param([Parameter(Mandatory)][string]$Name)

    $step = @($script:SummarySteps | Where-Object { $_.name -eq $Name } | Select-Object -First 1)
    if ($step.Count -eq 0) {
        return "missing"
    }

    return [string]$step[0].status
}

function Get-ObjectPropertyValue {
    param(
        [object]$Object,
        [Parameter(Mandatory)][string]$Name
    )

    if ($Object -is [System.Collections.IDictionary] -and $Object.Contains($Name)) {
        return $Object[$Name]
    }

    if ($null -eq $Object -or -not ($Object.PSObject.Properties.Name -contains $Name)) {
        return $null
    }

    return $Object.PSObject.Properties[$Name].Value
}

function Test-ApprovedDecision {
    param([string]$Decision)

    if ([string]::IsNullOrWhiteSpace($Decision)) {
        return $false
    }

    return @("approved", "signed", "complete", "completed") -contains $Decision.Trim().ToLowerInvariant()
}

function ConvertTo-PacketBindingUtcTicks {
    param([object]$Value)

    if ($null -eq $Value) {
        return $null
    }

    try {
        if ($Value -is [datetime]) {
            return $Value.ToUniversalTime().Ticks
        }

        if ($Value -is [datetimeoffset]) {
            return $Value.UtcDateTime.Ticks
        }

        $styles = [System.Globalization.DateTimeStyles]::AssumeUniversal -bor [System.Globalization.DateTimeStyles]::AdjustToUniversal
        return ([datetimeoffset]::Parse([string]$Value, [System.Globalization.CultureInfo]::InvariantCulture, $styles)).UtcDateTime.Ticks
    }
    catch {
        return $null
    }
}

function Test-PacketBindingValueEquals {
    param(
        [Parameter(Mandatory)][string]$Name,
        [object]$Expected,
        [object]$Actual
    )

    if ([string]::Equals($Name, "generatedAtUtc", [System.StringComparison]::OrdinalIgnoreCase)) {
        $expectedTicks = ConvertTo-PacketBindingUtcTicks -Value $Expected
        $actualTicks = ConvertTo-PacketBindingUtcTicks -Value $Actual
        return $null -ne $expectedTicks -and $null -ne $actualTicks -and $expectedTicks -eq $actualTicks
    }

    return [string]::Equals([string]$Expected, [string]$Actual, [System.StringComparison]::OrdinalIgnoreCase)
}

function Get-PacketReview {
    param(
        [Parameter(Mandatory)][object]$Packet,
        [Parameter(Mandatory)][string]$Path
    )

    $packet = $Packet
    $sampleReview = Get-ObjectPropertyValue -Object $packet -Name "sampleReview"
    $requiredSampleCountValue = Get-ObjectPropertyValue -Object $sampleReview -Name "requiredCount"
    $requiredSampleCount = if ($null -ne $requiredSampleCountValue) { [int]$requiredSampleCountValue } else { 0 }
    $samples = @(Get-ObjectPropertyValue -Object $sampleReview -Name "samples")
    $readySampleCount = @(
        $samples | Where-Object {
            [string]::Equals(
                [string](Get-ObjectPropertyValue -Object $_ -Name "status"),
                "ready",
                [System.StringComparison]::OrdinalIgnoreCase)
        }
    ).Count

    $evidenceDocuments = @(Get-ObjectPropertyValue -Object $packet -Name "evidenceDocuments")
    $validatedEvidenceDocumentCount = @(
        $evidenceDocuments | Where-Object {
            [string]::Equals(
                [string](Get-ObjectPropertyValue -Object $_ -Name "status"),
                "validated",
                [System.StringComparison]::OrdinalIgnoreCase)
        }
    ).Count

    $trustRationaleContract = Get-ObjectPropertyValue -Object $packet -Name "trustRationaleContract"
    $baselineThresholdContract = Get-ObjectPropertyValue -Object $packet -Name "baselineThresholdContract"
    $trustRationaleContractStatus = [string](Get-ObjectPropertyValue -Object $trustRationaleContract -Name "status")
    $baselineThresholdContractStatus = [string](Get-ObjectPropertyValue -Object $baselineThresholdContract -Name "status")
    $searchDependencyReview = Get-ObjectPropertyValue -Object $packet -Name "searchDependencyReview"
    $requiredSearchDependencyCountValue = Get-ObjectPropertyValue -Object $searchDependencyReview -Name "requiredCount"
    $requiredSearchDependencyCount = if ($null -ne $requiredSearchDependencyCountValue) { [int]$requiredSearchDependencyCountValue } else { 0 }
    $searchDependenciesValue = Get-ObjectPropertyValue -Object $searchDependencyReview -Name "dependencies"
    $searchDependencies = if ($null -eq $searchDependenciesValue) { @() } else { @($searchDependenciesValue) }
    $representedSearchDependencyCount = @(
        $searchDependencies | Where-Object {
            [string]::Equals(
                [string](Get-ObjectPropertyValue -Object $_ -Name "status"),
                "represented",
                [System.StringComparison]::OrdinalIgnoreCase)
        }
    ).Count
    $searchDependencyReviewStatus = [string](Get-ObjectPropertyValue -Object $searchDependencyReview -Name "status")
    $status = [string](Get-ObjectPropertyValue -Object $packet -Name "status")
    $blockers = @(Get-ObjectPropertyValue -Object $packet -Name "blockers")

    $samplesReady = $requiredSampleCount -gt 0 -and $readySampleCount -eq $requiredSampleCount
    $documentsValidated = $evidenceDocuments.Count -gt 0 -and $validatedEvidenceDocumentCount -eq $evidenceDocuments.Count
    $contractsValidated =
        [string]::Equals($trustRationaleContractStatus, "validated", [System.StringComparison]::OrdinalIgnoreCase) -and
        [string]::Equals($baselineThresholdContractStatus, "validated", [System.StringComparison]::OrdinalIgnoreCase)
    $searchDependenciesRepresented =
        $requiredSearchDependencyCount -gt 0 -and
        $representedSearchDependencyCount -eq $requiredSearchDependencyCount -and
        [string]::Equals($searchDependencyReviewStatus, "represented", [System.StringComparison]::OrdinalIgnoreCase)
    $validForOperatorReview =
        [string]::Equals($status, "ready-for-operator-review", [System.StringComparison]::OrdinalIgnoreCase) -and
        $blockers.Count -eq 0 -and
        $samplesReady -and
        $documentsValidated -and
        $contractsValidated -and
        $searchDependenciesRepresented

    return [ordered]@{
        path = ConvertTo-RelativePath -Path $Path
        status = $status
        generatedAtUtc = [string](Get-ObjectPropertyValue -Object $packet -Name "generatedAtUtc")
        sourceSummary = [string](Get-ObjectPropertyValue -Object $packet -Name "sourceSummary")
        sourceResult = [string](Get-ObjectPropertyValue -Object $packet -Name "sourceResult")
        requiredSampleCount = $requiredSampleCount
        readySampleCount = $readySampleCount
        evidenceDocumentCount = $evidenceDocuments.Count
        validatedEvidenceDocumentCount = $validatedEvidenceDocumentCount
        trustRationaleContractStatus = $trustRationaleContractStatus
        baselineThresholdContractStatus = $baselineThresholdContractStatus
        requiredSearchDependencyCount = $requiredSearchDependencyCount
        representedSearchDependencyCount = $representedSearchDependencyCount
        searchDependencyReviewStatus = $searchDependencyReviewStatus
        validForOperatorReview = $validForOperatorReview
    }
}

function Get-OperatorSignoffPacket {
    param(
        [string]$Path,
        [Parameter(Mandatory)][string[]]$RequiredOwners,
        [object]$ExpectedPacketReview = $null
    )

    if ([string]::IsNullOrWhiteSpace($Path)) {
        return [ordered]@{
            requiredOwners = $RequiredOwners
            status = "pending"
            requiredBeforeDk1Exit = $true
            signedOwners = @()
            missingOwners = $RequiredOwners
            completedAtUtc = $null
            sourcePath = $null
            validForDk1Exit = $false
            packetBindingStatus = "pending"
            packetBindingMissingRequirements = @()
            packetReview = $null
            approvals = @()
        }
    }

    $resolvedPath = [System.IO.Path]::GetFullPath($Path)
    if (-not (Test-Path -LiteralPath $resolvedPath)) {
        throw "Operator sign-off file was not found: $resolvedPath"
    }

    $payload = Get-Content -Raw -LiteralPath $resolvedPath | ConvertFrom-Json
    $payloadPacketReview = Get-ObjectPropertyValue -Object $payload -Name "packetReview"
    $approvalItems = @()
    if ($null -ne $payload -and $payload.PSObject.Properties.Name -contains "approvals") {
        $approvalItems = @($payload.approvals)
    }
    elseif ($null -ne $payload -and $payload.PSObject.Properties.Name -contains "signoffs") {
        $approvalItems = @($payload.signoffs)
    }
    elseif ($null -ne $payload -and $payload.PSObject.Properties.Name -contains "owners") {
        $approvalItems = @($payload.owners)
    }

    $approvalRows = New-Object System.Collections.Generic.List[object]
    $validSignedOwners = New-Object System.Collections.Generic.List[string]
    $validSignedAtValues = New-Object System.Collections.Generic.List[datetimeoffset]

    foreach ($approval in $approvalItems) {
        $owner = [string](Get-ObjectPropertyValue -Object $approval -Name "owner")
        $signedBy = [string](Get-ObjectPropertyValue -Object $approval -Name "signedBy")
        $signedAtRaw = Get-ObjectPropertyValue -Object $approval -Name "signedAtUtc"
        if ([string]::IsNullOrWhiteSpace([string]$signedAtRaw)) {
            $signedAtRaw = Get-ObjectPropertyValue -Object $approval -Name "signedAt"
        }

        $decision = [string](Get-ObjectPropertyValue -Object $approval -Name "decision")
        if ([string]::IsNullOrWhiteSpace($decision)) {
            $decision = [string](Get-ObjectPropertyValue -Object $approval -Name "status")
        }

        $rationale = [string](Get-ObjectPropertyValue -Object $approval -Name "rationale")
        if ([string]::IsNullOrWhiteSpace($rationale)) {
            $rationale = [string](Get-ObjectPropertyValue -Object $approval -Name "reason")
        }

        $missingRequirements = New-Object System.Collections.Generic.List[string]
        if ([string]::IsNullOrWhiteSpace($owner)) {
            $missingRequirements.Add("owner")
        }
        if ([string]::IsNullOrWhiteSpace($signedBy)) {
            $missingRequirements.Add("signedBy")
        }
        if (-not (Test-ApprovedDecision -Decision $decision)) {
            $missingRequirements.Add("approvedDecision")
        }
        if ([string]::IsNullOrWhiteSpace($rationale)) {
            $missingRequirements.Add("rationale")
        }

        $signedAtValue = [DateTimeOffset]::MinValue
        $hasSignedAt = if ($signedAtRaw -is [DateTime] -or $signedAtRaw -is [DateTimeOffset]) {
            $signedAtValue = [DateTimeOffset]$signedAtRaw
            $true
        }
        else {
            [DateTimeOffset]::TryParse([string]$signedAtRaw, [ref]$signedAtValue)
        }
        if (-not $hasSignedAt) {
            $missingRequirements.Add("signedAtUtc")
        }

        $status = if ($missingRequirements.Count -eq 0) { "valid" } else { "invalid" }
        if ($status -eq "valid") {
            foreach ($requiredOwner in $RequiredOwners) {
                if ([string]::Equals($requiredOwner, $owner, [System.StringComparison]::OrdinalIgnoreCase) -and
                    -not $validSignedOwners.Contains($requiredOwner)) {
                    $validSignedOwners.Add($requiredOwner)
                    $validSignedAtValues.Add($signedAtValue)
                }
            }
        }

        $approvalRows.Add([ordered]@{
            owner = $owner
            signedBy = $signedBy
            signedAtUtc = if ($hasSignedAt) { $signedAtValue.ToUniversalTime().ToString("O") } else { $null }
            decision = $decision
            rationale = $rationale
            status = $status
            missingRequirements = $missingRequirements.ToArray()
        })
    }

    $missingOwners = @(
        $RequiredOwners |
            Where-Object { $validSignedOwners -notcontains $_ }
    )
    $completedAtUtc = if ($validSignedAtValues.Count -gt 0) {
        @($validSignedAtValues | Sort-Object -Descending | Select-Object -First 1)[0].ToUniversalTime().ToString("O")
    }
    else {
        $null
    }
    $status = if ($missingOwners.Count -eq 0 -and $RequiredOwners.Count -gt 0) {
        "signed"
    }
    elseif ($validSignedOwners.Count -gt 0) {
        "partial"
    }
    else {
        "pending"
    }

    $packetBindingMissingRequirements = New-Object System.Collections.Generic.List[string]
    if ($null -eq $payloadPacketReview) {
        $packetBindingMissingRequirements.Add("packetReview")
    }
    elseif ($null -eq $ExpectedPacketReview) {
        $packetBindingMissingRequirements.Add("reviewedPacket")
    }
    else {
        $packetBindingComparisons = @(
            @{ Name = "path"; Requirement = "packetPath" },
            @{ Name = "generatedAtUtc"; Requirement = "packetGeneratedAtUtc" },
            @{ Name = "status"; Requirement = "packetStatus" },
            @{ Name = "sourceSummary"; Requirement = "packetSourceSummary" },
            @{ Name = "sourceResult"; Requirement = "packetSourceResult" },
            @{ Name = "requiredSampleCount"; Requirement = "packetRequiredSampleCount" },
            @{ Name = "readySampleCount"; Requirement = "packetReadySampleCount" },
            @{ Name = "evidenceDocumentCount"; Requirement = "packetEvidenceDocumentCount" },
            @{ Name = "validatedEvidenceDocumentCount"; Requirement = "packetValidatedEvidenceDocumentCount" },
            @{ Name = "trustRationaleContractStatus"; Requirement = "packetTrustRationaleContractStatus" },
            @{ Name = "baselineThresholdContractStatus"; Requirement = "packetBaselineThresholdContractStatus" },
            @{ Name = "requiredSearchDependencyCount"; Requirement = "packetRequiredSearchDependencyCount" },
            @{ Name = "representedSearchDependencyCount"; Requirement = "packetRepresentedSearchDependencyCount" },
            @{ Name = "searchDependencyReviewStatus"; Requirement = "packetSearchDependencyReviewStatus" },
            @{ Name = "validForOperatorReview"; Requirement = "packetReadyForOperatorReview" }
        )

        foreach ($comparison in $packetBindingComparisons) {
            $name = [string]$comparison.Name
            $expectedValue = Get-ObjectPropertyValue -Object $ExpectedPacketReview -Name $name
            $actualValue = Get-ObjectPropertyValue -Object $payloadPacketReview -Name $name
            if (-not (Test-PacketBindingValueEquals -Name $name -Expected $expectedValue -Actual $actualValue)) {
                $packetBindingMissingRequirements.Add([string]$comparison.Requirement)
            }
        }
    }

    $packetBindingStatus = if ($packetBindingMissingRequirements.Count -eq 0) { "valid" } else { "invalid" }
    $validForDk1Exit = $status -eq "signed" -and $packetBindingStatus -eq "valid"
    if (-not $validForDk1Exit -and $status -eq "signed") {
        $status = "invalid"
    }

    return [ordered]@{
        requiredOwners = $RequiredOwners
        status = $status
        requiredBeforeDk1Exit = $true
        signedOwners = $validSignedOwners.ToArray()
        missingOwners = $missingOwners
        completedAtUtc = $completedAtUtc
        sourcePath = ConvertTo-RelativePath -Path $resolvedPath
        validForDk1Exit = $validForDk1Exit
        packetBindingStatus = $packetBindingStatus
        packetBindingMissingRequirements = $packetBindingMissingRequirements.ToArray()
        packetReview = $payloadPacketReview
        approvals = $approvalRows.ToArray()
    }
}

function Get-SampleMissingRequirements {
    param(
        [object]$Sample,
        [Parameter(Mandatory)]$RequiredSample
    )

    $missingRequirements = New-Object System.Collections.Generic.List[string]
    if ($null -eq $Sample) {
        $missingRequirements.Add("sample")
        return $missingRequirements.ToArray()
    }

    $provider = Get-ObjectPropertyValue -Object $Sample -Name "provider"
    $automationStep = Get-ObjectPropertyValue -Object $Sample -Name "automationStep"
    $lane = Get-ObjectPropertyValue -Object $Sample -Name "lane"
    $sampleWindow = Get-ObjectPropertyValue -Object $Sample -Name "sampleWindow"
    $sampleUniverseValue = Get-ObjectPropertyValue -Object $Sample -Name "sampleUniverse"
    $evidenceAnchorValue = Get-ObjectPropertyValue -Object $Sample -Name "evidenceAnchors"
    $acceptanceCheck = Get-ObjectPropertyValue -Object $Sample -Name "acceptanceCheck"

    if ([string]$provider -ne [string]$RequiredSample.provider) {
        $missingRequirements.Add("provider:$($RequiredSample.provider)")
    }

    if ([string]$automationStep -ne [string]$RequiredSample.requiredStep) {
        $missingRequirements.Add("automationStep:$($RequiredSample.requiredStep)")
    }

    if ([string]::IsNullOrWhiteSpace([string]$lane)) {
        $missingRequirements.Add("lane")
    }

    if ([string]::IsNullOrWhiteSpace([string]$sampleWindow)) {
        $missingRequirements.Add("sampleWindow")
    }

    $sampleUniverse = @($sampleUniverseValue | Where-Object { -not [string]::IsNullOrWhiteSpace([string]$_) })
    if ($sampleUniverse.Count -eq 0) {
        $missingRequirements.Add("sampleUniverse")
    }

    $evidenceAnchors = @($evidenceAnchorValue | ForEach-Object { [string]$_ })
    foreach ($anchor in @($RequiredSample.requiredEvidenceAnchors)) {
        if ($evidenceAnchors -notcontains $anchor) {
            $missingRequirements.Add("evidenceAnchor:$anchor")
        }
    }

    if ([string]::IsNullOrWhiteSpace([string]$acceptanceCheck)) {
        $missingRequirements.Add("acceptanceCheck")
    }

    return $missingRequirements.ToArray()
}

function Get-SampleStatus {
    param(
        [Parameter(Mandatory)][bool]$Observed,
        [Parameter(Mandatory)][string]$StepStatus,
        [string[]]$MissingRequirements = @()
    )

    if (-not $Observed) {
        return "missing"
    }

    if ($StepStatus -ne "passed") {
        return "blocked"
    }

    if ($MissingRequirements.Count -gt 0) {
        return "incomplete"
    }

    return "ready"
}

function Get-MissingDocumentTokens {
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][string[]]$RequiredTokens
    )

    if (-not (Test-Path -LiteralPath $Path)) {
        return @($RequiredTokens)
    }

    $content = Get-Content -Raw -LiteralPath $Path
    $missingTokens = New-Object System.Collections.Generic.List[string]
    foreach ($token in $RequiredTokens) {
        if ($content.IndexOf($token, [System.StringComparison]::OrdinalIgnoreCase) -lt 0) {
            $missingTokens.Add($token)
        }
    }

    return $missingTokens.ToArray()
}

function Get-DocumentStatus {
    param(
        [Parameter(Mandatory)][bool]$Exists,
        [string[]]$MissingRequirements = @()
    )

    if (-not $Exists) {
        return "missing"
    }

    if ($MissingRequirements.Count -gt 0) {
        return "incomplete"
    }

    return "validated"
}

$observedSamples = if ($summary.PSObject.Properties.Name -contains "pilotReplaySampleSet") { @($summary.pilotReplaySampleSet) } else { @() }
$observedSampleIds = @($observedSamples | ForEach-Object { [string]$_.id })
$missingSamples = @($requiredSamples | Where-Object { $observedSampleIds -notcontains $_.id })
$duplicateSamples = @(
    $observedSampleIds |
        Group-Object |
        Where-Object { $_.Count -gt 1 } |
        ForEach-Object { $_.Name }
)

$sampleReviews = foreach ($required in $requiredSamples) {
    $sample = @($observedSamples | Where-Object { $_.id -eq $required.id } | Select-Object -First 1)
    $observed = $sample.Count -gt 0
    $observedSample = if ($observed) { $sample[0] } else { $null }
    $stepStatus = Get-StepStatus -Name $required.requiredStep
    $missingRequirements = @(Get-SampleMissingRequirements -Sample $observedSample -RequiredSample $required)
    [ordered]@{
        id = $required.id
        provider = $required.provider
        requiredStep = $required.requiredStep
        stepStatus = $stepStatus
        observed = $observed
        status = Get-SampleStatus -Observed $observed -StepStatus $stepStatus -MissingRequirements $missingRequirements
        missingRequirements = $missingRequirements
        evidenceAnchors = if ($observed) { @(Get-ObjectPropertyValue -Object $observedSample -Name "evidenceAnchors") } else { @() }
        acceptanceCheck = if ($observed) { [string](Get-ObjectPropertyValue -Object $observedSample -Name "acceptanceCheck") } else { "" }
    }
}

$docReviews = foreach ($doc in $requiredDocs) {
    $absolutePath = Join-Path $repoRoot $doc.path
    $exists = Test-Path -LiteralPath $absolutePath
    $missingRequirements = @(Get-MissingDocumentTokens -Path $absolutePath -RequiredTokens @($doc.requiredTokens))
    [ordered]@{
        name = $doc.name
        gate = $doc.gate
        path = $doc.path
        exists = $exists
        status = Get-DocumentStatus -Exists $exists -MissingRequirements $missingRequirements
        missingRequirements = $missingRequirements
    }
}

$summaryResult = if ($summary.PSObject.Properties.Name -contains "result") { [string]$summary.result } else { "missing" }
$failedSteps = @($script:SummarySteps | Where-Object { $_.status -ne "passed" } | ForEach-Object { [string]$_.name })
$missingDocs = @($docReviews | Where-Object { -not $_.exists } | ForEach-Object { [string]$_.path })
$incompleteDocs = @($docReviews | Where-Object { $_.status -eq "incomplete" })
$incompleteSamples = @($sampleReviews | Where-Object { $_.status -eq "incomplete" })
$searchDependencyReviews = foreach ($dependency in $requiredSearchDependencies) {
    $missingRequirements = New-Object System.Collections.Generic.List[string]
    foreach ($field in @("provider", "dependency", "risk", "governanceAction")) {
        if ([string]::IsNullOrWhiteSpace([string](Get-ObjectPropertyValue -Object $dependency -Name $field))) {
            $missingRequirements.Add($field)
        }
    }

    $evidenceAnchors = @(
        @(Get-ObjectPropertyValue -Object $dependency -Name "evidenceAnchors") |
            Where-Object { -not [string]::IsNullOrWhiteSpace([string]$_) }
    )
    if ($evidenceAnchors.Count -eq 0) {
        $missingRequirements.Add("evidenceAnchors")
    }

    [ordered]@{
        provider = [string](Get-ObjectPropertyValue -Object $dependency -Name "provider")
        dependency = [string](Get-ObjectPropertyValue -Object $dependency -Name "dependency")
        risk = [string](Get-ObjectPropertyValue -Object $dependency -Name "risk")
        governanceAction = [string](Get-ObjectPropertyValue -Object $dependency -Name "governanceAction")
        evidenceAnchors = @($evidenceAnchors)
        status = if ($missingRequirements.Count -eq 0) { "represented" } else { "incomplete" }
        missingRequirements = $missingRequirements.ToArray()
    }
}
$representedSearchDependencyCount = @(
    $searchDependencyReviews | Where-Object {
        [string]::Equals([string]$_.status, "represented", [System.StringComparison]::OrdinalIgnoreCase)
    }
).Count
$searchDependencyReviewStatus = if ($representedSearchDependencyCount -eq @($requiredSearchDependencies).Count) { "represented" } else { "incomplete" }
$incompleteSearchDependencies = @($searchDependencyReviews | Where-Object { $_.status -ne "represented" })

$trustDocReview = @($docReviews | Where-Object { $_.path -eq "docs/status/evidence/dk1-trust-rationale-mapping.md" } | Select-Object -First 1)
$thresholdDocReview = @($docReviews | Where-Object { $_.path -eq "docs/status/evidence/dk1-baseline-trust-thresholds.md" } | Select-Object -First 1)
$trustContractStatus = if ($trustDocReview.Count -eq 0) { "missing" } else { [string]$trustDocReview[0]["status"] }
$thresholdContractStatus = if ($thresholdDocReview.Count -eq 0) { "missing" } else { [string]$thresholdDocReview[0]["status"] }
$trustContractMissingRequirements = if ($trustDocReview.Count -eq 0) { @() } else { @($trustDocReview[0]["missingRequirements"]) }
$thresholdContractMissingRequirements = if ($thresholdDocReview.Count -eq 0) { @() } else { @($thresholdDocReview[0]["missingRequirements"]) }

$blockers = New-Object System.Collections.Generic.List[string]
if ($summaryResult -ne "passed") {
    $blockers.Add("Wave 1 validation summary result is '$summaryResult'.")
}
if (@($script:SummarySteps).Count -eq 0) {
    $blockers.Add("Wave 1 validation summary has no step results.")
}
foreach ($sample in $missingSamples) {
    $blockers.Add("Missing required DK1 sample '$($sample.id)'.")
}
foreach ($sampleId in $duplicateSamples) {
    $blockers.Add("Duplicate DK1 sample id '$sampleId'.")
}
foreach ($sample in $incompleteSamples) {
    $missingList = @($sample.missingRequirements) -join ", "
    $blockers.Add("Required DK1 sample '$($sample.id)' is incomplete: missing $missingList.")
}
foreach ($stepName in $failedSteps) {
    $blockers.Add("Validation step did not pass: $stepName.")
}
foreach ($docPath in $missingDocs) {
    $blockers.Add("Required DK1 evidence document is missing: $docPath.")
}
foreach ($doc in $incompleteDocs) {
    $missingList = @($doc.missingRequirements) -join ", "
    $blockers.Add("Required DK1 evidence document is incomplete: $($doc.path) missing $missingList.")
}
foreach ($dependency in $incompleteSearchDependencies) {
    $missingList = @($dependency.missingRequirements) -join ", "
    $blockers.Add("Required search dependency representation '$($dependency.provider)' is incomplete: missing $missingList.")
}

$packetStatus = if ($blockers.Count -eq 0) { "ready-for-operator-review" } else { "blocked" }
$jsonPath = Join-Path $summaryDir "dk1-pilot-parity-packet.json"
$mdPath = Join-Path $summaryDir "dk1-pilot-parity-packet.md"
$packetGeneratedAtUtc = (Get-Date).ToUniversalTime().ToString("O")
$expectedSourceSummary = ConvertTo-RelativePath -Path $SummaryJsonPath
if (Test-Path -LiteralPath $jsonPath) {
    try {
        $existingPacketJson = Get-Content -Raw -LiteralPath $jsonPath
        $existingPacketDocument = [System.Text.Json.JsonDocument]::Parse($existingPacketJson)
        try {
            $generatedAtProperty = [System.Text.Json.JsonElement]::new()
            $sourceSummaryProperty = [System.Text.Json.JsonElement]::new()
            $existingGeneratedAtUtc = if ($existingPacketDocument.RootElement.TryGetProperty("generatedAtUtc", [ref]$generatedAtProperty)) {
                $generatedAtProperty.GetString()
            }
            else {
                ""
            }
            $existingSourceSummary = if ($existingPacketDocument.RootElement.TryGetProperty("sourceSummary", [ref]$sourceSummaryProperty)) {
                $sourceSummaryProperty.GetString()
            }
            else {
                ""
            }
        }
        finally {
            $existingPacketDocument.Dispose()
        }
        if (
            -not [string]::IsNullOrWhiteSpace($existingGeneratedAtUtc) -and
            [string]::Equals($existingSourceSummary, $expectedSourceSummary, [System.StringComparison]::OrdinalIgnoreCase)
        ) {
            $packetGeneratedAtUtc = $existingGeneratedAtUtc
        }
    }
    catch {
        $packetGeneratedAtUtc = (Get-Date).ToUniversalTime().ToString("O")
    }
}

$governanceEvidencePath = Join-Path $summaryDir "latest-governance-decision.json"
$calibrationSnapshotPath = Join-Path $summaryDir "latest-calibration-snapshot.json"
$kernelPromotionEvidence = [ordered]@{
    governanceDecisionPath = ConvertTo-RelativePath -Path $governanceEvidencePath
    calibrationSnapshotPath = ConvertTo-RelativePath -Path $calibrationSnapshotPath
    status = "missing"
    approved = $false
    blockingReasons = @("Kernel promotion evidence files were not found.")
}
if ((Test-Path -LiteralPath $governanceEvidencePath) -and (Test-Path -LiteralPath $calibrationSnapshotPath)) {
    $governance = Get-Content -Raw -LiteralPath $governanceEvidencePath | ConvertFrom-Json
    $kernelPromotionEvidence.status = "validated"
    $kernelPromotionEvidence.approved = [bool]$governance.approved
    $kernelPromotionEvidence.blockingReasons = @($governance.blockingReasons)
}

$packet = [ordered]@{
    generatedAtUtc = $packetGeneratedAtUtc
    dateStamp = if ($summary.PSObject.Properties.Name -contains "dateStamp") { [string]$summary.dateStamp } else { $DateStamp }
    sourceSummary = $expectedSourceSummary
    sourceResult = $summaryResult
    status = $packetStatus
    requiredPilotSamples = $requiredSamples
    sampleReview = [ordered]@{
        requiredCount = @($requiredSamples).Count
        observedCount = @($observedSamples).Count
        missingSampleIds = @($missingSamples | ForEach-Object { [string]$_.id })
        duplicateSampleIds = $duplicateSamples
        samples = @($sampleReviews)
    }
    searchDependencyReview = [ordered]@{
        requiredCount = @($requiredSearchDependencies).Count
        representedCount = $representedSearchDependencyCount
        status = $searchDependencyReviewStatus
        dependencies = @($searchDependencyReviews)
    }
    trustRationaleContract = [ordered]@{
        documentPath = "docs/status/evidence/dk1-trust-rationale-mapping.md"
        requiredPayloadFields = @("signalSource", "reasonCode", "recommendedAction")
        requiredReasonCodes = @(
            "HEALTHY_BASELINE",
            "PROVIDER_STREAM_DEGRADED",
            "RECONNECT_INSTABILITY",
            "ERROR_RATE_SPIKE",
            "LATENCY_REGRESSION",
            "PARITY_DRIFT_DETECTED",
            "DATA_COMPLETENESS_GAP",
            "CALIBRATION_STALE"
        )
        status = $trustContractStatus
        missingRequirements = $trustContractMissingRequirements
    }
    baselineThresholdContract = [ordered]@{
        documentPath = "docs/status/evidence/dk1-baseline-trust-thresholds.md"
        requiredMetrics = @(
            "Composite trust score",
            "Connection stability score",
            "Error-rate score",
            "Latency score",
            "Reconnect score"
        )
        fpFnReviewRequired = $true
        status = $thresholdContractStatus
        missingRequirements = $thresholdContractMissingRequirements
    }
    evidenceDocuments = @($docReviews)
    kernelPromotionEvidence = $kernelPromotionEvidence
    operatorSignoff = $null
    blockers = @($blockers)
}
if (-not [string]::IsNullOrEmpty($PromotionRunId)) {
    # Live promotion accepts the packet only for this run with these inputs.
    $packet.promotionSubject = [ordered]@{
        runId = $PromotionRunId
        inputHashSha256 = $PromotionInputHashSha256
    }
}

$expectedPacketReview = Get-PacketReview -Packet $packet -Path $jsonPath
$operatorSignoff = Get-OperatorSignoffPacket `
    -Path $OperatorSignoffPath `
    -RequiredOwners $requiredOperatorOwners `
    -ExpectedPacketReview $expectedPacketReview
$packet.operatorSignoff = $operatorSignoff

if (Test-MeridianCheckpointStepShouldRun -Context $checkpoint -StepId "write-dk1-packet-json") {
    Start-MeridianCheckpointStep -Context $checkpoint -StepId "write-dk1-packet-json" -Description "Write DK1 pilot parity packet JSON."
    $packet | ConvertTo-Json -Depth 7 | Set-Content -Path $jsonPath
    Complete-MeridianCheckpointStep -Context $checkpoint -StepId "write-dk1-packet-json" -ArtifactPointers @($jsonPath)
}

$md = @(
    "# DK1 Pilot Parity Packet",
    "",
    "- Generated: $($packet.generatedAtUtc)",
    "- Source summary: ``$($packet.sourceSummary)``",
    "- Source result: $($packet.sourceResult)",
    "- Packet status: $($packet.status)",
    "- Promotion subject: $(if ([string]::IsNullOrEmpty($PromotionRunId)) { 'none; not usable as live promotion evidence' } else { $PromotionRunId })",
    "",
    "## Pilot Sample Review",
    "",
    "| Sample ID | Provider | Required step | Step status | Review status | Missing requirements | Evidence anchors |",
    "|---|---|---|---|---|---|---|"
)

foreach ($sample in $packet.sampleReview.samples) {
    $anchorValues = @($sample.evidenceAnchors)
    $anchors = if ($anchorValues.Count -eq 0) { "Missing" } else { $anchorValues -join "<br>" }
    $missingRequirements = @($sample.missingRequirements)
    $missingText = if ($missingRequirements.Count -eq 0) { "none" } else { $missingRequirements -join "<br>" }
    $md += "| $($sample.id) | $($sample.provider) | $($sample.requiredStep) | $($sample.stepStatus) | $($sample.status) | $missingText | $anchors |"
}

$md += @(
    "",
    "## Search Dependency Review",
    "",
    "- Status: $($packet.searchDependencyReview.status)",
    "- Represented dependencies: $($packet.searchDependencyReview.representedCount) of $($packet.searchDependencyReview.requiredCount)",
    "",
    "| Provider | Dependency | Status | Risk | Governance action | Missing requirements | Evidence anchors |",
    "|---|---|---|---|---|---|---|"
)

foreach ($dependency in $packet.searchDependencyReview.dependencies) {
    $anchorValues = @($dependency.evidenceAnchors)
    $anchors = if ($anchorValues.Count -eq 0) { "Missing" } else { $anchorValues -join "<br>" }
    $missingRequirements = @($dependency.missingRequirements)
    $missingText = if ($missingRequirements.Count -eq 0) { "none" } else { $missingRequirements -join "<br>" }
    $md += "| $($dependency.provider) | $($dependency.dependency) | $($dependency.status) | $($dependency.risk) | $($dependency.governanceAction) | $missingText | $anchors |"
}

$md += @(
    "",
    "## Evidence Documents",
    "",
    "| Document | Gate | Status | Missing requirements | Path |",
    "|---|---|---|---|---|"
)

foreach ($doc in $packet.evidenceDocuments) {
    $missingRequirements = @($doc.missingRequirements)
    $missingText = if ($missingRequirements.Count -eq 0) { "none" } else { $missingRequirements -join "<br>" }
    $md += "| $($doc.name) | $($doc.gate) | $($doc.status) | $missingText | ``$($doc.path)`` |"
}

$requiredReasonCodesText = (@($packet.trustRationaleContract.requiredReasonCodes) | ForEach-Object { "``$_``" }) -join "; "
$requiredMetricsText = (@($packet.baselineThresholdContract.requiredMetrics) | ForEach-Object { "``$_``" }) -join "; "

$md += @(
    "",
    "## Explainability Contract",
    "",
    "- Status: $($packet.trustRationaleContract.status)",
    "- Required alert payload fields: ``signalSource``, ``reasonCode``, ``recommendedAction``",
    "- Required reason codes: $requiredReasonCodesText",
    "",
    "## Calibration Contract",
    "",
    "- Status: $($packet.baselineThresholdContract.status)",
    "- Required metrics: $requiredMetricsText",
    "- FP/FN review required before DK1 calibration pass: $($packet.baselineThresholdContract.fpFnReviewRequired)",
    "",
    "## Operator Sign-off",
    "",
    "- Required owners: $($packet.operatorSignoff.requiredOwners -join ', ')",
    "- Status: $($packet.operatorSignoff.status)"
)

$operatorSignoffSource = [string]$packet.operatorSignoff.sourcePath
if (-not [string]::IsNullOrWhiteSpace($operatorSignoffSource)) {
    $md += "- Source: ``$operatorSignoffSource``"
}

$operatorSignoffCompletedAt = [string]$packet.operatorSignoff.completedAtUtc
if (-not [string]::IsNullOrWhiteSpace($operatorSignoffCompletedAt)) {
    $md += "- Completed at: $operatorSignoffCompletedAt"
}

$signedOwners = @($packet.operatorSignoff.signedOwners)
$missingOwners = @($packet.operatorSignoff.missingOwners)
$md += "- Signed owners: $(if ($signedOwners.Count -eq 0) { 'none' } else { $signedOwners -join ', ' })"
$md += "- Missing owners: $(if ($missingOwners.Count -eq 0) { 'none' } else { $missingOwners -join ', ' })"
$md += "- Packet binding status: $($packet.operatorSignoff.packetBindingStatus)"
$packetBindingMissingRequirements = @($packet.operatorSignoff.packetBindingMissingRequirements)
$md += "- Packet binding missing requirements: $(if ($packetBindingMissingRequirements.Count -eq 0) { 'none' } else { $packetBindingMissingRequirements -join ', ' })"

$approvals = @($packet.operatorSignoff.approvals)
if ($approvals.Count -gt 0) {
    $md += @(
        "",
        "| Owner | Signed by | Decision | Signed at (UTC) | Status | Missing requirements |",
        "|---|---|---|---|---|---|"
    )

    foreach ($approval in $approvals) {
        $missingRequirements = @($approval.missingRequirements)
        $missingText = if ($missingRequirements.Count -eq 0) { "none" } else { $missingRequirements -join "<br>" }
        $signedAtText = if ([string]::IsNullOrWhiteSpace([string]$approval.signedAtUtc)) { "missing" } else { [string]$approval.signedAtUtc }
        $md += "| $($approval.owner) | $($approval.signedBy) | $($approval.decision) | $signedAtText | $($approval.status) | $missingText |"
    }
}

$md += @(
    "",
    "## Blockers",
    ""
)

if ($packet.blockers.Count -eq 0) {
    $md += "- none"
}
else {
    foreach ($blocker in $packet.blockers) {
        $md += "- $blocker"
    }
}

if (Test-MeridianCheckpointStepShouldRun -Context $checkpoint -StepId "write-dk1-packet-markdown") {
    Start-MeridianCheckpointStep -Context $checkpoint -StepId "write-dk1-packet-markdown" -Description "Write DK1 pilot parity packet markdown."
    $md -join [Environment]::NewLine | Set-Content -Path $mdPath
    Complete-MeridianCheckpointStep -Context $checkpoint -StepId "write-dk1-packet-markdown" -ArtifactPointers @($mdPath)
}

Write-Host "DK1 pilot parity packet written to:"
Write-Host "  $jsonPath"
Write-Host "  $mdPath"

if (-not [string]::IsNullOrWhiteSpace($OperatorSignoffPath) -and -not $packet.operatorSignoff.validForDk1Exit) {
    $missingOwnersText = if ($packet.operatorSignoff.missingOwners.Count -eq 0) {
        "none"
    }
    else {
        $packet.operatorSignoff.missingOwners -join ", "
    }
    $packetBindingMissing = @($packet.operatorSignoff.packetBindingMissingRequirements)
    $packetBindingDetail = if ($packetBindingMissing.Count -eq 0) {
        "none"
    }
    else {
        $packetBindingMissing -join ", "
    }
    throw "DK1 operator sign-off is not valid for DK1 exit. Missing owners: $missingOwnersText; packet binding requirements: $packetBindingDetail"
}

if ($packet.status -eq "blocked" -and -not $AllowFailedSummary) {
    throw "DK1 pilot parity packet is blocked: $($packet.blockers -join '; ')"
}

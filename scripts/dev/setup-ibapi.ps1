#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Guided setup for the official Interactive Brokers TWS API SDK.

.DESCRIPTION
    Finds an official TWS API SDK you downloaded yourself (after accepting the Interactive Brokers
    license), copies it unmodified into the git-ignored external/IBApi folder, builds Meridian's
    Interactive Brokers runtime against it and, when -Port is given, checks that a paper TWS or
    IB Gateway socket accepts connections.

    The SDK is never committed: the script refuses to install it if external/IBApi is not ignored
    by git. It does not download the SDK, sign in, request data or place orders.

.PARAMETER SdkPath
    The downloaded SDK: the installed folder (for example 'C:\TWS API' on Windows), the extracted
    'IBJts' folder (macOS/Linux), or the .zip itself. Omit it to reuse an SDK already installed in
    external/IBApi or found in a standard install location.

.PARAMETER Port
    Paper TWS (normally 7497) or IB Gateway (normally 4002) API port. When given, the script also
    checks TCP reachability through build-ibapi-vendor.ps1. Omit to build only.

.PARAMETER Check
    Report what is installed and what to do next, without copying or building anything.

.EXAMPLE
    pwsh scripts/dev/setup-ibapi.ps1 -SdkPath 'C:\TWS API' -Port 7497

.EXAMPLE
    pwsh scripts/dev/setup-ibapi.ps1 -Check
#>
[CmdletBinding()]
param(
    [string]$SdkPath = '',

    [ValidateRange(0, 65535)]
    [int]$Port = 0,

    [ValidateNotNullOrEmpty()]
    [string]$SmokeHost = '127.0.0.1',

    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',

    [switch]$SkipBuild,
    [switch]$Force,
    [switch]$Check
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($PSVersionTable.PSVersion.Major -ge 7) {
    $PSNativeCommandUseErrorActionPreference = $false
}

$RepoRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$InstallRoot = Join-Path $RepoRoot 'external/IBApi'
$InstallSdkRoot = Join-Path $InstallRoot 'TWS API'
$ReceiptPath = Join-Path $InstallRoot 'meridian-ibapi-install.json'
$ProjectRelativePath = 'source/CSharpClient/client/CSharpAPI.csproj'
$GuidePath = 'docs/operators/provider-onboarding-interactive-brokers.md'
# Keep in step with IBApiVersionValidator.MinSupportedClientVersion (client API 178 = TWS API 10.19).
$MinimumSdkVersion = [version]'10.19'
$DownloadUrl = 'https://interactivebrokers.github.io/'

function Write-Step([int]$Number, [string]$Text) {
    Write-Host ''
    Write-Host "Step $Number of 4: $Text" -ForegroundColor Cyan
}

function Write-Ok([string]$Text) { Write-Host "  [ok] $Text" -ForegroundColor Green }
function Write-Note([string]$Text) { Write-Host "  $Text" }
function Write-Warn([string]$Text) { Write-Host "  [warning] $Text" -ForegroundColor Yellow }

function Stop-Setup([string]$Text) {
    Write-Host ''
    Write-Host "  [failed] $Text" -ForegroundColor Red
    Write-Host "  See $GuidePath for the full procedure."
    # exit still runs the finally block below, which removes any extracted zip.
    exit 1
}

function Get-SdkRootFromProject([string]$ProjectPath) {
    # <root>/source/CSharpClient/client/CSharpAPI.csproj
    $client = Split-Path -Parent $ProjectPath
    return (Split-Path -Parent (Split-Path -Parent (Split-Path -Parent $client)))
}

function Find-SdkRoot([string]$SearchRoot) {
    if (-not (Test-Path -LiteralPath $SearchRoot -PathType Container)) {
        return $null
    }

    $direct = Join-Path $SearchRoot $ProjectRelativePath
    if (Test-Path -LiteralPath $direct -PathType Leaf) {
        return [System.IO.Path]::GetFullPath($SearchRoot)
    }

    $projects = @(Get-ChildItem -LiteralPath $SearchRoot -Recurse -File -Filter 'CSharpAPI.csproj' -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName.Replace('\', '/') -like "*/$ProjectRelativePath" })
    if ($projects.Count -gt 1) {
        $found = ($projects | ForEach-Object { "    $($_.FullName)" }) -join "`n"
        Stop-Setup "More than one TWS API SDK was found under '$SearchRoot':`n$found`nPass the one you want with -SdkPath."
    }
    if ($projects.Count -eq 1) {
        return [System.IO.Path]::GetFullPath((Get-SdkRootFromProject $projects[0].FullName))
    }
    return $null
}

function Get-SdkVersion([string]$SdkRoot) {
    $versionFile = Join-Path $SdkRoot 'API_VersionNum.txt'
    if (-not (Test-Path -LiteralPath $versionFile -PathType Leaf)) {
        return $null
    }
    $match = Select-String -LiteralPath $versionFile -Pattern 'API_Version\s*=\s*([0-9]+(\.[0-9]+)+)' | Select-Object -First 1
    if ($null -eq $match) {
        return $null
    }
    return $match.Matches[0].Groups[1].Value
}

function Get-DefaultSearchRoots {
    $roots = @()
    if ($IsWindows) {
        $roots += 'C:\TWS API'
    }
    if (-not [string]::IsNullOrWhiteSpace($HOME)) {
        $roots += (Join-Path $HOME 'IBJts')
        $roots += (Join-Path $HOME 'Downloads/IBJts')
    }
    return $roots
}

function Write-DownloadHelp {
    Write-Note 'No official TWS API SDK was found. To get it:'
    Write-Note "  1. Open $DownloadUrl, choose the Stable or Latest release and accept the license."
    Write-Note '  2. Windows: run the downloaded .msi (it installs to C:\TWS API by default).'
    Write-Note '     macOS/Linux: extract the .zip (it creates an IBJts folder).'
    Write-Note '  3. Run this script again with -SdkPath pointing at that folder or .zip, for example:'
    Write-Note "       pwsh scripts/dev/setup-ibapi.ps1 -SdkPath 'C:\TWS API'"
}

function Assert-InstallFolderIgnored {
    $git = Get-Command git -ErrorAction SilentlyContinue
    if ($null -eq $git) {
        Write-Warn 'git was not found, so the script could not confirm external/IBApi is git-ignored.'
        return
    }
    & git -C $RepoRoot check-ignore -q 'external/IBApi/TWS API/API_VersionNum.txt' 2>$null
    if ($LASTEXITCODE -ne 0) {
        Stop-Setup 'external/IBApi is not ignored by git, so the vendor SDK could be committed by mistake. Restore the external/IBApi/ entry in .gitignore first.'
    }
}

# --- Step 1: find the SDK -------------------------------------------------------------------
Write-Step 1 'Find the official TWS API SDK'

$expandedZip = $null
$sourceRoot = $null

try {
    if (-not [string]::IsNullOrWhiteSpace($SdkPath)) {
        if (-not (Test-Path -LiteralPath $SdkPath)) {
            Stop-Setup "-SdkPath '$SdkPath' does not exist."
        }
        $resolved = (Resolve-Path -LiteralPath $SdkPath).ProviderPath
        if (Test-Path -LiteralPath $resolved -PathType Leaf) {
            switch ([System.IO.Path]::GetExtension($resolved).ToLowerInvariant()) {
                '.zip' {
                    $expandedZip = Join-Path ([System.IO.Path]::GetTempPath()) ("meridian-ibapi-" + [guid]::NewGuid().ToString('N'))
                    Write-Note "Extracting $resolved ..."
                    Expand-Archive -LiteralPath $resolved -DestinationPath $expandedZip
                    $sourceRoot = Find-SdkRoot $expandedZip
                }
                '.msi' {
                    Stop-Setup "'$resolved' is the Windows installer. Run it first (it installs to C:\TWS API by default), then pass that folder: -SdkPath 'C:\TWS API'."
                }
                default {
                    Stop-Setup "-SdkPath must be the SDK folder or its .zip, not '$resolved'."
                }
            }
        }
        else {
            $sourceRoot = Find-SdkRoot $resolved
        }
        if ($null -eq $sourceRoot) {
            Stop-Setup "No '$ProjectRelativePath' was found under '$SdkPath'. Point -SdkPath at the TWS API folder (it contains a 'source' folder)."
        }
    }
    else {
        $sourceRoot = Find-SdkRoot $InstallSdkRoot
        if ($null -eq $sourceRoot) {
            foreach ($candidate in Get-DefaultSearchRoots) {
                $sourceRoot = Find-SdkRoot $candidate
                if ($null -ne $sourceRoot) { break }
            }
        }
        if ($null -eq $sourceRoot) {
            Write-DownloadHelp
            if ($Check) { exit 1 }
            Stop-Setup 'The official TWS API SDK is required.'
        }
    }

    $sourceVersion = Get-SdkVersion $sourceRoot
    Write-Ok "Found SDK at $sourceRoot"
    if ($null -eq $sourceVersion) {
        Write-Warn "API_VersionNum.txt is missing, so the SDK version is unknown. Meridian needs TWS API $MinimumSdkVersion or later."
    }
    elseif ([version]$sourceVersion -lt $MinimumSdkVersion) {
        Stop-Setup "TWS API $sourceVersion is older than the $MinimumSdkVersion that Meridian requires. Download a newer release from $DownloadUrl."
    }
    else {
        Write-Ok "TWS API version $sourceVersion (Meridian requires $MinimumSdkVersion or later)"
    }

    # --- Step 2: install into external/IBApi --------------------------------------------------
    Write-Step 2 'Install it into external/IBApi (git-ignored, never committed)'

    $pathComparison = if ($IsWindows -or $IsMacOS) { [System.StringComparison]::OrdinalIgnoreCase } else { [System.StringComparison]::Ordinal }
    $sourceFull = [System.IO.Path]::GetFullPath($sourceRoot).TrimEnd('\', '/').Replace('\', '/')
    $installFull = [System.IO.Path]::GetFullPath($InstallSdkRoot).TrimEnd('\', '/').Replace('\', '/')
    # A source at or inside external/IBApi/TWS API (for example an IBJts folder extracted there) is
    # already installed: replacing the install folder would delete the SDK before it is copied.
    $alreadyInPlace = $sourceFull.Equals($installFull, $pathComparison) -or
        $sourceFull.StartsWith("$installFull/", $pathComparison)
    if (-not $alreadyInPlace -and $installFull.StartsWith("$sourceFull/", $pathComparison)) {
        Stop-Setup "The SDK at '$sourceRoot' contains the install folder $InstallSdkRoot. Pass the SDK folder itself with -SdkPath."
    }
    $installedProject = Join-Path $sourceRoot $ProjectRelativePath
    if (-not $alreadyInPlace) {
        $installedProject = Join-Path $InstallSdkRoot $ProjectRelativePath
    }

    if ($Check) {
        if ($alreadyInPlace) {
            Write-Ok "Installed at $sourceRoot"
        }
        else {
            Write-Note "Not installed yet. Run: pwsh scripts/dev/setup-ibapi.ps1 -SdkPath '$sourceRoot'"
        }
    }
    elseif ($alreadyInPlace) {
        Write-Ok "Already installed at $sourceRoot"
    }
    else {
        Assert-InstallFolderIgnored
        if (Test-Path -LiteralPath $InstallSdkRoot) {
            $installedVersion = Get-SdkVersion $InstallSdkRoot
            if (-not $Force) {
                Stop-Setup "An SDK (version $(if ($installedVersion) { $installedVersion } else { 'unknown' })) is already installed at $InstallSdkRoot. Re-run with -Force to replace it."
            }
            Write-Note "Replacing the installed SDK (version $(if ($installedVersion) { $installedVersion } else { 'unknown' }))..."
            Remove-Item -LiteralPath $InstallSdkRoot -Recurse -Force
        }

        New-Item -ItemType Directory -Path $InstallSdkRoot -Force | Out-Null
        $sourcePrefix = [System.IO.Path]::GetFullPath($sourceRoot).TrimEnd('\', '/')
        foreach ($item in Get-ChildItem -LiteralPath $sourceRoot -Recurse -File -Force) {
            $relative = $item.FullName.Substring($sourcePrefix.Length).TrimStart('\', '/')
            # Leave the vendor's own build outputs behind; Meridian builds the project itself.
            if ($relative -match '(^|[\\/])(bin|obj)([\\/])') { continue }
            $target = Join-Path $InstallSdkRoot $relative
            New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force | Out-Null
            Copy-Item -LiteralPath $item.FullName -Destination $target -Force
        }

        [ordered]@{
            sdkVersion  = $sourceVersion
            source      = $(if ($expandedZip) { (Resolve-Path -LiteralPath $SdkPath).ProviderPath } else { $sourceRoot })
            installedAt = (Get-Date).ToUniversalTime().ToString('o')
        } | ConvertTo-Json | Set-Content -LiteralPath $ReceiptPath -Encoding utf8

        Write-Ok "Copied the SDK to $InstallSdkRoot"
    }

    $projectForBuild = if ($Check -and -not $alreadyInPlace) { Join-Path $sourceRoot $ProjectRelativePath } else { $installedProject }
    if (-not (Test-Path -LiteralPath $projectForBuild -PathType Leaf)) {
        Stop-Setup "The SDK project '$projectForBuild' is missing after installation."
    }

    # --- Step 3: build ------------------------------------------------------------------------
    Write-Step 3 'Build Meridian against the official SDK'

    if ($Check -or $SkipBuild) {
        Write-Note 'Skipped.'
    }
    elseif ($Port -gt 0) {
        Write-Note 'Building and checking the paper socket together (build-ibapi-vendor.ps1)...'
        Push-Location $RepoRoot
        try {
            & (Join-Path $PSScriptRoot 'build-ibapi-vendor.ps1') `
                -Configuration $Configuration `
                -IBApiProjectPath $projectForBuild `
                -SmokeHost $SmokeHost `
                -SmokePort $Port
        }
        finally {
            Pop-Location
        }
        Write-Ok 'Build succeeded.'
    }
    else {
        $command = @(
            'build',
            'src/Meridian.Infrastructure/Meridian.Infrastructure.csproj',
            '-c', $Configuration,
            '-p:EnableWindowsTargeting=true',
            '-p:EnableIbApiVendor=true',
            "-p:IBApiProjectPath=$projectForBuild",
            '-maxcpucount:1'
        )
        Push-Location $RepoRoot
        try {
            & dotnet @command
            if ($LASTEXITCODE -ne 0) {
                Stop-Setup "The official IB API runtime build failed with exit code $LASTEXITCODE. Command: dotnet $($command -join ' ')"
            }
        }
        finally {
            Pop-Location
        }
        Write-Ok 'Build succeeded.'
    }

    # --- Step 4: paper socket -----------------------------------------------------------------
    Write-Step 4 'Check the paper TWS / IB Gateway socket'

    if ($Port -gt 0 -and -not ($Check -or $SkipBuild)) {
        Write-Ok "$SmokeHost`:$Port accepted a connection."
    }
    else {
        Write-Note 'Skipped. Start paper TWS (port 7497) or IB Gateway (port 4002) with socket API clients enabled, then run:'
        Write-Note '  pwsh scripts/dev/setup-ibapi.ps1 -Port 7497'
    }

    Write-Host ''
    Write-Host 'Next steps' -ForegroundColor Cyan
    Write-Note '- Launch Meridian from this same build so it uses the official runtime, not the simulator.'
    Write-Note '- Confirm the Interactive Brokers provider status reports Paper (not simulation).'
    Write-Note "- Complete the paper data and order checks in $GuidePath before any live routing."
}
finally {
    if ($null -ne $expandedZip -and (Test-Path -LiteralPath $expandedZip)) {
        Remove-Item -LiteralPath $expandedZip -Recurse -Force -ErrorAction SilentlyContinue
    }
}

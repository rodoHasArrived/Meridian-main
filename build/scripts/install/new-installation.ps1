# Shared by the installers. A new installation accepts paper (simulated) orders; one that replaces
# an earlier configuration does not. Keep the signs in step with
# NewInstallationDefaults.IsNewInstallation (src/Meridian.Core/Config).

function Get-EarlierConfigurationSign {
    <# Returns the path that shows an earlier configuration, or $null for a new installation. #>
    param([Parameter(Mandatory)][string]$ConfigPath)

    $fullPath = [System.IO.Path]::GetFullPath($ConfigPath)
    $folder = [System.IO.Path]::GetDirectoryName($fullPath)
    $name = [System.IO.Path]::GetFileName($fullPath)
    $stem = [System.IO.Path]::GetFileNameWithoutExtension($fullPath)

    if (Test-Path -LiteralPath $folder -PathType Container) {
        foreach ($file in Get-ChildItem -LiteralPath $folder -File) {
            foreach ($suffix in @('.last-known-good', '.invalid-', '.backup', '.runtime-revision.json')) {
                if ($file.Name.StartsWith("$name$suffix", [System.StringComparison]::OrdinalIgnoreCase)) {
                    return $file.FullName
                }
            }
            $isOtherSettings = $file.Name -like "$stem.*.json" -and
                $file.Name -notin @("$stem.sample.json", "$stem.schema.json")
            if ($isOtherSettings -and (Select-String -LiteralPath $file.FullName -Pattern 'PaperOrderFlowEnabled' -SimpleMatch -Quiet)) {
                return $file.FullName
            }
        }
    }

    for ($parent = $folder; $parent; $parent = [System.IO.Path]::GetDirectoryName($parent)) {
        foreach ($relative in @('appsettings.json', 'config/appsettings.json')) {
            $candidate = Join-Path $parent $relative
            if (Test-Path -LiteralPath $candidate -PathType Leaf) {
                return $candidate
            }
        }
    }

    return $null
}

function ConvertTo-InstallationConfig {
    <# The configuration text to create at ConfigPath, with paper orders off when an earlier one existed. #>
    param(
        [Parameter(Mandatory)][string]$Content,
        [Parameter(Mandatory)][string]$ConfigPath
    )

    if ($null -eq (Get-EarlierConfigurationSign -ConfigPath $ConfigPath)) {
        return $Content
    }

    $result = $Content -replace '("PaperOrderFlowEnabled"\s*:\s*)true', '${1}false'
    if ($result -match '"PaperOrderFlowEnabled"\s*:\s*true') {
        throw 'Could not switch paper orders off in the new configuration.'
    }
    return $result
}

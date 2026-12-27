# Shared by the installers. A new installation accepts paper (simulated) orders; one that replaces
# an earlier configuration does not. Keep the signs in step with
# NewInstallationDefaults.IsNewInstallation (src/Meridian.Core/Config).

function Find-EarlierConfigurationFile {
    <# Looks in a folder for the named file, copies and records of it, and environment files beside it. #>
    param([Parameter(Mandatory)][string]$Folder, [Parameter(Mandatory)][string]$Name)

    $stem = [System.IO.Path]::GetFileNameWithoutExtension($Name)
    # A parent folder may belong to someone else, so one that cannot be listed is passed over.
    foreach ($file in Get-ChildItem -LiteralPath $Folder -Filter "$stem.*" -File -Force -ErrorAction SilentlyContinue) {
        if ($file.Name -eq $Name) { return $file.FullName }
        foreach ($suffix in @('.last-known-good', '.invalid-', '.backup', '.host-started', '.runtime-revision.json')) {
            if ($file.Name.StartsWith("$Name$suffix", [System.StringComparison]::OrdinalIgnoreCase)) {
                return $file.FullName
            }
        }
        $isEnvironmentFile = $file.Name -like "$stem.*.json" -and $file.Name -notlike "$Name.*" -and
            $file.Name -notin @("$stem.sample.json", "$stem.schema.json", "$stem.generated.json")
        if ($isEnvironmentFile) {
            # A file that cannot be read may refuse paper orders too.
            try { $states = Select-String -LiteralPath $file.FullName -Pattern 'PaperOrderFlowEnabled' -SimpleMatch -Quiet -ErrorAction Stop }
            catch { $states = $true }
            if ($states) { return $file.FullName }
        }
    }

    return $null
}

function Get-EarlierConfigurationSign {
    <# Returns the path that shows an earlier configuration, or $null for a new installation. #>
    param([Parameter(Mandatory)][string]$ConfigPath)

    $fullPath = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ConfigPath)
    $folder = [System.IO.Path]::GetDirectoryName($fullPath)
    $sign = Find-EarlierConfigurationFile -Folder $folder -Name ([System.IO.Path]::GetFileName($fullPath))
    if ($sign) { return $sign }

    # Meridian searches a folder, its config folder and the same in each parent.
    foreach ($start in @($folder, (Get-Location -PSProvider FileSystem).ProviderPath)) {
        for ($parent = $start; $parent; $parent = [System.IO.Path]::GetDirectoryName($parent)) {
            foreach ($place in @($parent, [System.IO.Path]::Combine($parent, 'config'))) {
                $sign = Find-EarlierConfigurationFile -Folder $place -Name 'appsettings.json'
                if ($sign) { return $sign }
                foreach ($data in @($env:MDC_DATA_ROOT, 'data')) {
                    if ([string]::IsNullOrWhiteSpace($data)) { continue }
                    $record = [System.IO.Path]::Combine($place, $data.Trim(), '.started-with-configuration')
                    if ([System.IO.File]::Exists($record)) { return $record }
                }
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

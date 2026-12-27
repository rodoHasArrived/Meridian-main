# PostgreSQL connection parsing and client-tool calls shared by the recovery scripts.

function Get-ConnectionParts([string]$Value) {
    $builder = [Data.Common.DbConnectionStringBuilder]::new()
    # PowerShell adapts DbConnectionStringBuilder as a dictionary, so a property-style assignment
    # would store one literal "ConnectionString" entry instead of parsing Host/Database/Username.
    # Invoking the CLR setter keeps the parsed key/value semantics.
    $builder.set_ConnectionString($Value)
    function Value-For([string[]]$Names, [string]$Default = "") {
        foreach ($name in $Names) {
            if ($builder.ContainsKey($name)) { return [string]$builder[$name] }
        }
        return $Default
    }
    return [ordered]@{
        Host = Value-For @("Host", "Server") "localhost"
        Port = Value-For @("Port") "5432"
        Database = Value-For @("Database", "Initial Catalog")
        Username = Value-For @("Username", "User ID", "UserId")
        Password = Value-For @("Password", "Pwd")
    }
}

# Errors end up in plaintext receipts. PostgreSQL's DETAIL, CONTEXT and "Command was" lines can quote
# whole rows or statements, so keep only the lines that state the failure itself.
function Select-PostgresErrorSummary([string]$Text) {
    $lines = @($Text -split "`r?`n" | Where-Object { $_ -match '(?i)\b(error|fatal|panic):' -and $_ -notmatch '^\s*(DETAIL|CONTEXT|HINT|STATEMENT|Command was)' })
    if ($lines.Count -eq 0) { return "no error message (details withheld)" }
    return (@($lines | Select-Object -First 5) -join "`n")
}

function Invoke-PostgresTool([string]$Tool, [string[]]$Arguments, [string]$Password) {
    $psi = [Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = $Tool
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.Environment["PGPASSWORD"] = $Password
    foreach ($argument in $Arguments) { [void]$psi.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($psi)
    $stdout = $process.StandardOutput.ReadToEndAsync()
    $stderr = $process.StandardError.ReadToEndAsync()
    $process.WaitForExit()
    $output = $stdout.GetAwaiter().GetResult()
    $errorOutput = $stderr.GetAwaiter().GetResult()
    if ($process.ExitCode -ne 0) {
        throw "$Tool failed with exit code $($process.ExitCode): $(Select-PostgresErrorSummary $errorOutput)"
    }
    return $output
}

function Get-PgArguments([System.Collections.IDictionary]$Parts) {
    if ([string]::IsNullOrWhiteSpace($Parts.Database) -or [string]::IsNullOrWhiteSpace($Parts.Username)) {
        throw "PostgreSQL connection string must include Database and Username/User ID."
    }
    return @("--host", $Parts.Host, "--port", $Parts.Port, "--username", $Parts.Username, "--dbname", $Parts.Database)
}

# Content fingerprints for the recovery database.
#
# A backup records what the database held at the exact snapshot pg_dump exported: a row count and
# content hash per table, each sequence position, and one entry per column list, constraint, index,
# trigger, rule, function, view, enum, domain and row policy. A restore recomputes the same entries and compares them,
# so a restore that silently lost rows, a trigger or a constraint fails instead of passing SELECT 1.
#
# Dot-sourced by invoke-production-recovery.ps1, which first loads postgres-tools.ps1.

$script:FingerprintFormat = "meridian-database-fingerprint-v1"

# Session settings that change how values and definitions are rendered as text. Both sides must match.
$script:FingerprintSessionSql = @'
set client_encoding = 'UTF8';
set statement_timeout = 0;
set lock_timeout = 0;
set idle_in_transaction_session_timeout = 0;
set datestyle = 'ISO, YMD';
set intervalstyle = 'postgres';
set timezone = 'UTC';
set extra_float_digits = 1;
set bytea_output = 'hex';
set xmloption = 'content';
set lc_monetary = 'C';
set row_security = off;
set search_path = '';
begin isolation level repeatable read read only;
'@

# Sequences ignore snapshots, so they are read before pg_dump starts: the dump can then only hold an
# equal or later position, never an earlier one.
$script:FingerprintSequenceSql = @'
select json_build_array('sequence', format('%I.%I', schemaname, sequencename),
    coalesce(last_value::text, ''), sign(increment_by)::text)::text
from pg_catalog.pg_sequences
where schemaname not in ('pg_catalog', 'information_schema') and schemaname !~ '^pg_(toast|temp)'
order by schemaname collate "C", sequencename collate "C";
'@

# PostgreSQL re-renders some expressions after a dump and restore: it moves casts, adds brackets around
# values, and regroups BETWEEN conditions. Definitions are therefore compared without casts, brackets
# and whitespace, so a change that only regroups a condition is not detected. Function source is
# stored verbatim and is compared exactly.
$script:FingerprintCatalogSql = @'
with meridian_relation as (
    select c.oid, c.relkind, n.nspname, c.relname, format('%I.%I', n.nspname, c.relname) as name,
        c.relrowsecurity, c.relforcerowsecurity, c.relispopulated, c.reloptions
    from pg_catalog.pg_class c join pg_catalog.pg_namespace n on n.oid = c.relnamespace
    where n.nspname not in ('pg_catalog', 'information_schema') and n.nspname !~ '^pg_(toast|temp)'
        and c.relkind in ('r', 'p', 'v', 'm')
        and not exists (select 1 from pg_catalog.pg_depend d
            where d.classid = 'pg_catalog.pg_class'::regclass and d.objid = c.oid and d.deptype = 'e')
), meridian_entry(kind, name, definition, source) as (
    select 'columns', r.name, string_agg(format('%I %s %s %s%s %s', a.attname,
            pg_catalog.format_type(a.atttypid, a.atttypmod), a.attnotnull, a.attidentity, a.attgenerated,
            pg_catalog.pg_get_expr(ad.adbin, ad.adrelid)), E'\n' order by a.attnum)
            || format(E'\nrow security %s %s', r.relrowsecurity, r.relforcerowsecurity), ''
        from meridian_relation r
        join pg_catalog.pg_attribute a on a.attrelid = r.oid and a.attnum > 0 and not a.attisdropped
        left join pg_catalog.pg_attrdef ad on ad.adrelid = a.attrelid and ad.adnum = a.attnum
        group by r.name, r.relrowsecurity, r.relforcerowsecurity
    union all
    -- NOT NULL is already in the column entry; PostgreSQL 18 also lists it as a constraint (type n).
    select 'constraint', r.name || ' ' || quote_ident(c.conname),
            format('%s %s', c.convalidated, pg_catalog.pg_get_constraintdef(c.oid)), ''
        from meridian_relation r join pg_catalog.pg_constraint c on c.conrelid = r.oid
        where c.contype not in ('n', 't')
    union all
    select 'index', r.name || ' ' || quote_ident(ic.relname),
            format('%s %s', i.indisvalid, pg_catalog.pg_get_indexdef(i.indexrelid)), ''
        from meridian_relation r join pg_catalog.pg_index i on i.indrelid = r.oid
        join pg_catalog.pg_class ic on ic.oid = i.indexrelid
    union all
    select 'trigger', r.name || ' ' || quote_ident(t.tgname),
            format('%s %s', t.tgenabled, pg_catalog.pg_get_triggerdef(t.oid)), ''
        from meridian_relation r join pg_catalog.pg_trigger t on t.tgrelid = r.oid
        where not t.tgisinternal
    union all
    select 'policy', r.name || ' ' || quote_ident(p.polname),
            format('%s %s %s %s', p.polcmd, p.polpermissive,
                pg_catalog.pg_get_expr(p.polqual, p.polrelid),
                pg_catalog.pg_get_expr(p.polwithcheck, p.polrelid)), ''
        from meridian_relation r join pg_catalog.pg_policy p on p.polrelid = r.oid
    union all
    select 'view', r.name, format('%s %s %s', r.relispopulated, r.reloptions::text, pg_catalog.pg_get_viewdef(r.oid)), ''
        from meridian_relation r where r.relkind in ('v', 'm')
    union all
    select 'rule', r.name || ' ' || quote_ident(w.rulename), format('%s %s', w.ev_enabled, pg_catalog.pg_get_ruledef(w.oid)), ''
        from meridian_relation r join pg_catalog.pg_rewrite w on w.ev_class = r.oid
        where w.rulename <> '_RETURN'
    union all
    select 'enum', format('%I.%I', n.nspname, t.typname), '', string_agg(e.enumlabel, E'\n' order by e.enumsortorder)
        from pg_catalog.pg_type t join pg_catalog.pg_namespace n on n.oid = t.typnamespace
        join pg_catalog.pg_enum e on e.enumtypid = t.oid
        where not exists (select 1 from pg_catalog.pg_depend d
            where d.classid = 'pg_catalog.pg_type'::regclass and d.objid = t.oid and d.deptype = 'e')
        group by n.nspname, t.typname
    union all
    select 'domain', format('%I.%I', n.nspname, t.typname), format('%s %s %s %s',
            pg_catalog.format_type(t.typbasetype, t.typtypmod), t.typnotnull, t.typdefault,
            (select string_agg(quote_ident(c.conname) || ' ' || pg_catalog.pg_get_constraintdef(c.oid), E'\n' order by c.conname)
                from pg_catalog.pg_constraint c where c.contypid = t.oid and c.contype <> 'n')), ''
        from pg_catalog.pg_type t join pg_catalog.pg_namespace n on n.oid = t.typnamespace
        where t.typtype = 'd' and n.nspname not in ('pg_catalog', 'information_schema')
            and not exists (select 1 from pg_catalog.pg_depend d
                where d.classid = 'pg_catalog.pg_type'::regclass and d.objid = t.oid and d.deptype = 'e')
    union all
    select 'function', format('%I.%I(%s)', n.nspname, p.proname, pg_catalog.pg_get_function_identity_arguments(p.oid)),
            format('%s %s %s %s %s %s %s %s %s', p.prokind, l.lanname, p.prosecdef, p.provolatile, p.proconfig::text,
                p.proisstrict, pg_catalog.pg_get_function_arguments(p.oid), pg_catalog.pg_get_function_result(p.oid),
                pg_catalog.pg_get_function_sqlbody(p.oid)), coalesce(p.prosrc, '')
        from pg_catalog.pg_proc p join pg_catalog.pg_namespace n on n.oid = p.pronamespace
        join pg_catalog.pg_language l on l.oid = p.prolang
        where n.nspname not in ('pg_catalog', 'information_schema') and n.nspname !~ '^pg_(toast|temp)'
            and not exists (select 1 from pg_catalog.pg_depend d
                where d.classid = 'pg_catalog.pg_proc'::regclass and d.objid = p.oid and d.deptype = 'e')
)
select json_build_array('server', 'version', current_setting('server_version_num'))::text
union all
(select json_build_array(kind, name, md5(regexp_replace(regexp_replace(coalesce(definition, ''),
    '::("[^"]+"|[a-z_][a-z0-9_.]*)( varying| precision| with(out)? time zone)?(\([0-9, ]+\))?(\[\])*', '', 'g'),
    '[[:space:]()\[\]]', '', 'g') || source))::text
from meridian_entry order by 1);
'@

# (alias.*) always means the whole row, even in a table that has a column with the alias's name.
$script:FingerprintTableSql = @'
select format('select json_build_array(%L, %L, count(*)::text, '
    'coalesce(sum(hashtextextended((meridian_row.*)::text collate "C", 0)), 0)::text)::text from only %I.%I meridian_row',
    'table', format('%I.%I', n.nspname, c.relname), n.nspname, c.relname)
from pg_catalog.pg_class c join pg_catalog.pg_namespace n on n.oid = c.relnamespace
where c.relkind = 'r' and n.nspname not in ('pg_catalog', 'information_schema') and n.nspname !~ '^pg_(toast|temp)'
    and not exists (select 1 from pg_catalog.pg_depend d
        where d.classid = 'pg_catalog.pg_class'::regclass and d.objid = c.oid and d.deptype = 'e')
order by n.nspname collate "C", c.relname collate "C" \gexec
'@

# Opens the snapshot a dump must use. The psql session holds that snapshot until the fingerprint is
# complete, so the dump and the fingerprint describe exactly the same committed data.
function Open-DatabaseFingerprint([System.Collections.IDictionary]$Parts, [string]$PsqlPath) {
    $psi = [Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = $PsqlPath
    $psi.UseShellExecute = $false
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $utf8 = [Text.UTF8Encoding]::new($false)
    $psi.StandardInputEncoding = $utf8
    $psi.StandardOutputEncoding = $utf8
    $psi.StandardErrorEncoding = $utf8
    $psi.Environment["PGPASSWORD"] = $Parts.Password
    foreach ($argument in (Get-PgArguments $Parts) + @("--no-psqlrc", "--no-password", "--quiet",
            "--tuples-only", "--no-align", "--set", "ON_ERROR_STOP=1")) { [void]$psi.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($psi)
    $session = @{ Process = $process; Errors = $process.StandardError.ReadToEndAsync(); SnapshotId = $null
        Entries = [Collections.Generic.List[string]]::new() }
    try {
        Write-DatabaseFingerprintSql $session ($script:FingerprintSessionSql + "`n" + $script:FingerprintSequenceSql +
            "`nselect json_build_array('snapshot', pg_catalog.pg_export_snapshot())::text;")
        while ($null -eq $session.SnapshotId) {
            $line = $process.StandardOutput.ReadLine()
            if ($null -eq $line) { throw (Get-DatabaseFingerprintFailure $session) }
            if ($line.Length -eq 0) { continue }
            $entry = ConvertFrom-DatabaseFingerprintLine $line
            if ($entry[0] -eq "snapshot") { $session.SnapshotId = $entry[1] } else { $session.Entries.Add($line) }
        }
        return $session
    }
    catch {
        Close-DatabaseFingerprint $session
        throw
    }
}

function Complete-DatabaseFingerprint([hashtable]$Session) {
    Write-DatabaseFingerprintSql $Session ($script:FingerprintCatalogSql + "`n" + $script:FingerprintTableSql +
        "`nselect json_build_array('complete', '')::text;")
    $Session.Process.StandardInput.Close()
    $complete = $false
    while ($null -ne ($line = $Session.Process.StandardOutput.ReadLine())) {
        if ($line.Length -eq 0) { continue }
        if ((ConvertFrom-DatabaseFingerprintLine $line)[0] -eq "complete") { $complete = $true } else { $Session.Entries.Add($line) }
    }
    $Session.Process.WaitForExit()
    if (-not $complete -or $Session.Process.ExitCode -ne 0) { throw (Get-DatabaseFingerprintFailure $Session) }
    return ,([string[]]$Session.Entries)
}

function Close-DatabaseFingerprint([hashtable]$Session) {
    if ($null -eq $Session) { return }
    if (-not $Session.Process.HasExited) { $Session.Process.Kill() }
    $Session.Process.Dispose()
}

function Write-DatabaseFingerprintSql([hashtable]$Session, [string]$Sql) {
    try {
        $Session.Process.StandardInput.Write($Sql.Replace("`r`n", "`n") + "`n")
        $Session.Process.StandardInput.Flush()
    }
    catch [IO.IOException] { throw (Get-DatabaseFingerprintFailure $Session) }
}

function Get-DatabaseFingerprintFailure([hashtable]$Session) {
    $detail = Select-PostgresErrorSummary ($Session.Errors.GetAwaiter().GetResult())
    return "The database fingerprint could not be read: $detail"
}

function ConvertFrom-DatabaseFingerprintLine([string]$Line) {
    $document = [System.Text.Json.JsonDocument]::Parse($Line)
    try { return ,([string[]]@($document.RootElement.EnumerateArray() | ForEach-Object { $_.GetString() })) }
    finally { $document.Dispose() }
}

function Get-DatabaseFingerprint([System.Collections.IDictionary]$Parts, [string]$PsqlPath) {
    $session = Open-DatabaseFingerprint $Parts $PsqlPath
    try { return ,(Complete-DatabaseFingerprint $session) }
    finally { Close-DatabaseFingerprint $session }
}

function Write-DatabaseFingerprint([string[]]$Entries, [string]$Path) {
    [IO.File]::WriteAllLines($Path, [string[]](@("[""format"",""$script:FingerprintFormat""]") + $Entries))
}

function Read-DatabaseFingerprint([string]$Path) {
    $lines = [IO.File]::ReadAllLines($Path)
    if ($lines.Length -eq 0 -or (ConvertFrom-DatabaseFingerprintLine $lines[0])[1] -cne $script:FingerprintFormat) {
        throw "The backup's database fingerprint has an unsupported format; restore it with the script version that created it."
    }
    return ,([string[]]($lines | Select-Object -Skip 1))
}

# Returns every difference in words. Missing and changed entries mean the restore lost something.
# Unexpected entries exist only in the target.
function Compare-DatabaseFingerprint([string[]]$Expected, [string[]]$Actual) {
    $target = [Collections.Generic.Dictionary[string, string[]]]::new([StringComparer]::Ordinal)
    foreach ($line in $Actual) {
        $entry = ConvertFrom-DatabaseFingerprintLine $line
        $target["$($entry[0])`n$($entry[1])"] = $entry
    }
    $differences = [Collections.Generic.List[string]]::new()
    $unexpected = [Collections.Generic.List[string]]::new()
    $tables = 0
    $objects = 0
    [decimal]$rows = 0
    $sourceVersion = $null
    $serverKey = "server`nversion"
    $targetVersion = if ($target.ContainsKey($serverKey)) { $target[$serverKey][2] } else { "" }
    [void]$target.Remove($serverKey)
    $parsed = @(foreach ($line in $Expected) { ,(ConvertFrom-DatabaseFingerprintLine $line) })
    foreach ($entry in $parsed) { if ($entry[0] -eq "server") { $sourceVersion = $entry[2] } }
    # Another major version can word the same definition differently, so only presence is compared.
    $sameMajor = $null -ne $sourceVersion -and $targetVersion.Length -gt 4 -and
        $sourceVersion.Substring(0, $sourceVersion.Length - 4) -eq $targetVersion.Substring(0, $targetVersion.Length - 4)
    foreach ($entry in $parsed) {
        $kind = $entry[0]
        if ($kind -eq "server") { continue }
        $key = "$kind`n$($entry[1])"
        if ($kind -eq "table") { $tables++; $rows += [decimal]$entry[2] } else { $objects++ }
        if (-not $target.ContainsKey($key)) { $differences.Add("$kind $($entry[1]) is missing"); continue }
        $found = $target[$key]
        [void]$target.Remove($key)
        switch ($kind) {
            "table" {
                if ($entry[2] -ne $found[2]) { $differences.Add("table $($entry[1]) has $($found[2]) rows, expected $($entry[2])") }
                elseif ($entry[3] -ne $found[3]) { $differences.Add("table $($entry[1]) has different content in its $($entry[2]) rows") }
            }
            "sequence" {
                # The dump may hold a later position than the fingerprint, never an earlier one.
                if ($entry[2] -ne "" -and ($found[2] -eq "" -or
                        ([decimal]$found[2] - [decimal]$entry[2]) * [decimal]$entry[3] -lt 0)) {
                    $differences.Add("sequence $($entry[1]) is at '$($found[2])', behind '$($entry[2])'")
                }
            }
            default { if ($sameMajor -and $entry[2] -ne $found[2]) { $differences.Add("$kind $($entry[1]) has a different definition") } }
        }
    }
    foreach ($entry in $target.Values) { $unexpected.Add("$($entry[0]) $($entry[1])") }
    return @{ Differences = $differences; Unexpected = $unexpected; Tables = $tables; Rows = [long]$rows; Objects = $objects
        DefinitionsCompared = $sameMajor }
}

#requires -Version 7.0
# Each run gets its own logs and CSVs. Run without other builds or benchmarks.
[CmdletBinding()]
param([switch]$Compare)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$run = Join-Path $root ('.scratch/mailtide-delivery/scale-' + [guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $run
Write-Host "Reports in $run"
$core = 'tests/Mailtide.Core.Tests'
$desktop = 'tests/Mailtide.Desktop.Tests'
$baseline = '3ff929ae58cc3c1d3f4645a7c488d1e65c9ea845'
$trees = [ordered]@{}
if ($Compare) {
    $base = Join-Path $run 'baseline'
    $archive = Join-Path $run 'source.zip'
    git -C $root archive --format=zip --output=$archive $baseline
    if ($LASTEXITCODE -ne 0) { throw "The comparison requires local commit $baseline." }
    Expand-Archive -LiteralPath $archive -DestinationPath $base
    # Only port the measurement harness. Keep all product files and dependencies at baseline.
    foreach ($file in @(
        "$core/SyncScaleBenchmark.cs", "$core/LoopbackImapBenchmark.cs",
        "$core/Protocol/LoopbackImapServer.cs", "$core/Protocol/LoopbackImapServer.Sync.cs",
        "$core/Protocol/LoopbackImapServer.Schedule.cs", "$core/Protocol/LoopbackServerAuthentication.cs",
        "$desktop/SearchScaleTests.cs", "$desktop/ShellHost.cs"
    )) {
        Copy-Item -LiteralPath (Join-Path $root $file) -Destination (Join-Path $base $file)
    }
    $project = Join-Path $base "$desktop/Mailtide.Desktop.Tests.csproj"
    $headless = '<ItemGroup><PackageReference Include="Avalonia.Headless" Version="12.1.1" /></ItemGroup>'
    $content = [IO.File]::ReadAllText($project).Replace('</Project>', "$headless</Project>")
    [IO.File]::WriteAllText($project, $content)
    $trees['base'] = $base
}
$trees['rc'] = $root

function Invoke-ScaleTest([string]$Project, [string]$Test, [string]$Name) {
    $log = Join-Path $run "$Name.log"
    dotnet test --project $Project -c Release --filter "FullyQualifiedName~$Test" *> $log
    $code = $LASTEXITCODE
    Get-Content -LiteralPath $log -Tail 10 | Out-Host
    if ($code -ne 0) { throw "$Test exited with $code. See $log" }
}

function Get-ScaleRows([string]$Report, [int]$Expected) {
    $rows = @(Get-Content -LiteralPath $Report | Where-Object { $_ -notmatch '^#' } | ConvertFrom-Csv)
    if ($rows.Count -ne $Expected) { throw "Expected $Expected samples in $Report, got $($rows.Count)." }
    return $rows
}

$names = @('MAILTIDE_SYNC_REPORT','MAILTIDE_SYNC_SIZE','MAILTIDE_SCALE_REPORT',
           'MAILTIDE_IMAP_REPORT','MAILTIDE_IMAP_SIZE','MAILTIDE_SEARCH_REPORT')
$previous = @{}
foreach ($name in $names) { $previous[$name] = [Environment]::GetEnvironmentVariable($name) }
try {
    foreach ($label in $trees.Keys) {
        Push-Location -LiteralPath $trees[$label]
        try {
            $env:MAILTIDE_SEARCH_REPORT = Join-Path $run "E-$label.csv"
            Invoke-ScaleTest $desktop SearchScale "E-$label"
            $search = Get-ScaleRows $env:MAILTIDE_SEARCH_REPORT 72
            $groups = @($search | Group-Object messages,accounts,length,round,layer)
            if ($groups.Count -ne 18 -or ($groups | Where-Object { ($_.Group.sample -join ',') -ne '0,1,2,3' })) {
                throw 'Missing search rounds or samples.'
            }
            $target = @($search | Where-Object {
                $_.messages -eq '10000' -and $_.accounts -eq '1' -and $_.layer -eq 'BrowseShell' -and $_.sample -ne '0'
            })
            if ($target.Count -ne 6 -or ($target | Where-Object hits -ne '5000')) { throw 'Unexpected search hits.' }
            $t = @($target.ms | ForEach-Object { [double]$_ } | Sort-Object)
            $b = @($target.allocatedBytes | ForEach-Object { [long]$_ } | Sort-Object)
            $medianTime = ($t[2] + $t[3]) / 2
            $medianBytes = ($b[2] + $b[3]) / 2
            Write-Host "$label median $medianTime ms, $medianBytes allocated bytes"

            $env:MAILTIDE_SCALE_REPORT = Join-Path $run "large-$label.csv"
            Invoke-ScaleTest $core LargeStoreBenchmark "large-$label"
            $store = Get-ScaleRows $env:MAILTIDE_SCALE_REPORT 68
            $operations = @($store | Group-Object operation)
            if ($operations.Count -ne 17 -or ($operations | Where-Object Count -ne 4)) {
                throw 'Incomplete large store report.'
            }

            foreach ($size in @(10000,50000)) {
                $env:MAILTIDE_SYNC_SIZE = "$size"
                $env:MAILTIDE_SYNC_REPORT = Join-Path $run "G-$label-$size.csv"
                Invoke-ScaleTest $core SyncScaleBenchmark "G-$label-$size"
                $sync = Get-ScaleRows $env:MAILTIDE_SYNC_REPORT 8
                if ($sync[0].bodies -ne "$size" -or $sync[1].bodies -ne '0') { throw 'Incorrect body count.' }
                $digest = Get-Content -LiteralPath "$env:MAILTIDE_SYNC_REPORT.sha256"
                if ($digest -notmatch '^[0-9a-f]{64}$') { throw 'Missing store digest.' }
                if ($Compare -and $label -eq 'rc' -and
                    $digest -ne (Get-Content -LiteralPath (Join-Path $run "G-base-$size.csv.sha256"))) {
                    throw "Recovered contents differ at $size."
                }
                $env:MAILTIDE_IMAP_SIZE = "$size"
                $env:MAILTIDE_IMAP_REPORT = Join-Path $run "wire-$label-$size.csv"
                Invoke-ScaleTest $core LoopbackImapBenchmark "wire-$label-$size"
                $wire = Get-ScaleRows $env:MAILTIDE_IMAP_REPORT 7
                if ($wire[0].body_requests -ne "$size" -or $wire[1].body_requests -ne '0') {
                    throw 'Inconsistent loopback report.'
                }
            }
        }
        finally { Pop-Location }
    }
    if ($medianTime -gt 500 -or $medianBytes -gt 64MB) { throw 'Candidate exceeds the BrowseShell budget.' }
}
finally {
    foreach ($name in $names) { [Environment]::SetEnvironmentVariable($name, $previous[$name]) }
}
Write-Host "Validated all samples in $run"

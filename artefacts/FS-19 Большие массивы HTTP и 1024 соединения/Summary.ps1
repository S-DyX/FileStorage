$ErrorActionPreference = 'Stop'
function Get-MedianValue($rows, $name) {
    $values = @($rows | ForEach-Object { [double]$_.$name } | Sort-Object)
    if ($values.Count -ne 3) { throw 'Expected three runs' }
    $values[1]
}
$results = foreach ($prefix in 'before','after') {
    $rows = Import-Csv -Path (Get-ChildItem $PSScriptRoot -Filter "${prefix}?.csv").FullName
    foreach ($row in $rows) {
        if ($row.binary -ne $row.n -or $row.json -ne '0') { throw 'Unexpected request counts' }
    }
    foreach ($group in ($rows | Group-Object storage,size)) {
        $items = $group.Group
        $first = $items[0]
        [pscustomobject]@{
            version = $prefix
            storage = $first.storage
            bytes = $first.size
            n = $first.n
            ms_per_write = [math]::Round((Get-MedianValue $items ms) / $first.n, 3)
            allocated_per_write = [math]::Round((Get-MedianValue $items alloc) / $first.n)
        }
    }
}
$results | Export-Csv (Join-Path $PSScriptRoot 'summary.csv') -NoTypeInformation -Encoding ascii
$memory = foreach ($prefix in 'before','after') {
    $rows = Import-Csv -Path (Get-ChildItem $PSScriptRoot -Filter "peak-${prefix}?.csv").FullName
    [pscustomobject]@{
        version = $prefix
        held_live_bytes = Get-MedianValue ($rows | Where-Object phase -eq 'held') live
        peak_working_set_bytes = Get-MedianValue ($rows | Where-Object phase -eq 'end') peak_working_set
    }
}
$memory | Export-Csv (Join-Path $PSScriptRoot 'memory.csv') -NoTypeInformation -Encoding ascii
$load = Import-Csv (Join-Path $PSScriptRoot 'mixed.csv')
$end = $load[-1]
if ($end.phase -ne 'end' -or $end.temp -ne '0' -or $end.connections -ne '0' -or $end.errors -ne '0' -or
    $end.json -ne '0' -or $end.range -ne $end.tcp_to_http -or $end.binary -ne $end.http_to_tcp -or $end.post -ne $end.binary) {
    throw 'Incomplete or invalid run'
}
if ($load[0..($load.Count-2)] | Where-Object connections -ne '1024') { throw 'Missing connections' }
function Get-Pairs($row) { [int]$row.http_to_tcp + [int]$row.tcp_to_http }
$done = $load[-2]
$early = $load | Where-Object { [int]$_.seconds -ge 120 } | Select-Object -First 1
$late = $load | Where-Object { [int]$_.seconds -le ([int]$done.seconds - 120) } | Select-Object -Last 1
[pscustomobject]@{
    seconds = $done.seconds
    pairs = Get-Pairs $done
    mean = [math]::Round((Get-Pairs $done) / $done.seconds,1)
    first_2min = [math]::Round((Get-Pairs $early) / $early.seconds,1)
    last_2min = [math]::Round(((Get-Pairs $done) - (Get-Pairs $late)) / ([int]$done.seconds - [int]$late.seconds),1)
} | Export-Csv (Join-Path $PSScriptRoot 'rates.csv') -NoTypeInformation -Encoding ascii

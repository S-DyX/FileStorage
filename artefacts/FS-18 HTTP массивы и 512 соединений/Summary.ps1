$ErrorActionPreference = 'Stop'
function Get-MedianValue($set, $name) {
    $values = @($set | ForEach-Object { [double]$_.$name } | Sort-Object)
    if ($values.Count -ne 3) { throw 'Expected three runs' }
    $values[1]
}
$measurements = foreach ($prefix in 'before','after','final') {
    $rows = Import-Csv -Path (Get-ChildItem $PSScriptRoot -Filter "${prefix}?.csv").FullName
    foreach ($row in $rows) {
        if (($prefix -eq 'before' -and $row.json -ne $row.n) -or ($prefix -ne 'before' -and $row.binary -ne $row.n)) {
            throw 'Unexpected request counts'
        }
    }
    foreach ($group in ($rows | Group-Object storage,size)) {
        $items = $group.Group
        $first = $items[0]
        [pscustomobject]@{
            version = $prefix
            storage = $first.storage
            bytes = $first.size
            n = $first.n
            median_ms = Get-MedianValue $items ms
            allocated_per_write = [math]::Round((Get-MedianValue $items alloc) / $first.n)
        }
    }
}
$measurements | Export-Csv (Join-Path $PSScriptRoot 'summary.csv') -NoTypeInformation -Encoding ascii
function Get-Pairs($row) { [int]$row.http_to_tcp + [int]$row.tcp_to_http }
$rates = foreach ($file in 'baseline','stream','pipeline','buffered','arrays') {
    $rows = Import-Csv (Join-Path $PSScriptRoot "$file.csv")
    $done = $rows[-2]
    $end = $rows[-1]
    if ($end.phase -ne 'end' -or $end.temp -ne '0' -or $end.connections -ne '0' -or $end.errors -ne '0' -or
        $end.json -ne '0' -or $end.range -ne $end.tcp_to_http -or $end.binary -ne $end.http_to_tcp -or $end.post -ne $end.binary) {
        throw "$file failed"
    }
    if ($rows[0..($rows.Count-2)] | Where-Object connections -ne '512') { throw 'Missing connections' }
    $window = $rows | Where-Object { [int]$_.seconds -ge 120 } | Select-Object -First 1
    $late = $rows | Where-Object { [int]$_.seconds -le ([int]$done.seconds - 120) } | Select-Object -Last 1
    $six = $rows | Where-Object { [int]$_.seconds -ge 360 } | Select-Object -First 1
    [pscustomobject]@{
        scenario = $file
        seconds = $done.seconds
        pairs = Get-Pairs $done
        mean = [math]::Round((Get-Pairs $done) / $done.seconds,1)
        first_2min = [math]::Round((Get-Pairs $window) / $window.seconds,1)
        last_2min = [math]::Round(((Get-Pairs $done) - (Get-Pairs $late)) / ([int]$done.seconds - [int]$late.seconds),1)
        first_6min = [math]::Round((Get-Pairs $six) / $six.seconds,1)
        handles_end = $end.handles
        live_end = $end.live_bytes
    }
}
$rates | Export-Csv (Join-Path $PSScriptRoot 'rates.csv') -NoTypeInformation -Encoding ascii

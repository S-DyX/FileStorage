$ErrorActionPreference = 'Stop'
function Get-MedianValue($values) {
    $sorted = @($values | Sort-Object)
    if ($sorted.Count -ne 3) { throw 'Expected three runs' }
    $sorted[1]
}
$memory = foreach ($version in 'before','after') {
    $runs = foreach ($i in 1..3) {
        $rows = Import-Csv (Join-Path $PSScriptRoot "$version$i.csv")
        if ($rows[0].connections -ne '128' -or $rows[2].connections -ne '2048' -or $rows[3].connections -ne '2048' -or $rows[4].connections -ne '0') { throw 'Incomplete probe' }
        [pscustomobject]@{
            server = ([long]$rows[2].server_live - [long]$rows[0].server_live) / 1920
            client = ([long]$rows[2].client_live - [long]$rows[0].client_live) / 1920
            buffer = [long]$rows[2].receive_buffer
            usedDelta = ([long]$rows[3].server_live - [long]$rows[4].server_live) / 2048
            used = [long]$rows[3].server_live
            elapsed = [int]$rows[3].ms
        }
    }
    [pscustomobject]@{
        version = $version
        server_bytes_per_idle = [math]::Round((Get-MedianValue $runs.server),1)
        client_bytes_per_idle = [math]::Round((Get-MedianValue $runs.client),1)
        receive_buffer = Get-MedianValue $runs.buffer
        used_delta_per_peer = [math]::Round((Get-MedianValue $runs.usedDelta),1)
        used_server_live = Get-MedianValue $runs.used
        roundtrip_ms = Get-MedianValue $runs.elapsed
    }
}
$memory | Export-Csv (Join-Path $PSScriptRoot 'memory.csv') -NoTypeInformation -Encoding ascii
function Get-IntervalResult($version,$interval,$a,$b) {
    $http = [int]$b.http_to_tcp - [int]$a.http_to_tcp
    $tcp = [int]$b.tcp_to_http - [int]$a.tcp_to_http
    $large = [int]$b.large_http_count - [int]$a.large_http_count
    $duration = [int]$b.seconds - [int]$a.seconds
    $pairs = $http + $tcp
    [pscustomobject]@{
        version = $version
        interval = $interval
        start = $a.seconds
        end = $b.seconds
        pairs = $pairs
        rate = [math]::Round($pairs / $duration,1)
        http_write_ms = [math]::Round(([long]$b.http_write_ms - [long]$a.http_write_ms) / $http,2)
        http_server_ms = [math]::Round(([long]$b.post_server_ms - [long]$a.post_server_ms) / $http,2)
        http_1mib_ms = [math]::Round(([long]$b.large_http_ms - [long]$a.large_http_ms) / $large,2)
        http_64kib_ms = [math]::Round(([long]$b.http_write_ms - [long]$a.http_write_ms - [long]$b.large_http_ms + [long]$a.large_http_ms) / ($http - $large),2)
        tcp_read_ms = [math]::Round(([long]$b.tcp_read_ms - [long]$a.tcp_read_ms) / $http,2)
        tcp_write_ms = [math]::Round(([long]$b.tcp_write_ms - [long]$a.tcp_write_ms) / $tcp,2)
        http_read_ms = [math]::Round(([long]$b.http_read_ms - [long]$a.http_read_ms) / $tcp,2)
        cpu_ms_per_pair = [math]::Round(([long]$b.cpu_ms - [long]$a.cpu_ms) / $pairs,2)
        allocated_per_pair = [math]::Round(([long]$b.alloc - [long]$a.alloc) / $pairs)
        busy_pct = if ([int]$b.samples -gt [int]$a.samples) {
            [math]::Round(100.0 * ([int]$b.all_array_slots_busy - [int]$a.all_array_slots_busy) / ([int]$b.samples - [int]$a.samples),1)
        }
        gen2 = [int]$b.gen2 - [int]$a.gen2
    }
}
$summary = foreach ($version in 'baseline','mixed','limited') {
    $rows = Import-Csv (Join-Path $PSScriptRoot "$version.csv")
    $end = $rows[-1]
    if ($end.phase -ne 'end' -or $end.temp -ne '0' -or $end.connections -ne '0' -or $end.errors -ne '0' -or
        $end.json -ne '0' -or $end.range -ne $end.tcp_to_http -or $end.binary -ne $end.http_to_tcp -or $end.post -ne $end.binary) {
        throw 'Incomplete or invalid run'
    }
    if ($rows[0..($rows.Count-2)] | Where-Object connections -ne '2048') { throw 'Missing connections' }
    Get-IntervalResult $version 'total' $rows[0] $rows[-2]
    Get-IntervalResult $version 'first' $rows[0] $rows[8]
    $active = @($rows | Where-Object { $_.phase -eq 'run' -and [int]$_.seconds -lt 600 })
    Get-IntervalResult $version 'last' $active[-9] $active[-1]
    for ($i=1; $i -le $rows.Count-3; $i++) {
        Get-IntervalResult $version 'sample' $rows[$i-1] $rows[$i]
    }
}
$summary | Export-Csv (Join-Path $PSScriptRoot 'intervals.csv') -NoTypeInformation -Encoding ascii

$controls = foreach ($label in 'old1','new1','new2','old2','limit4') {
    $rows = Import-Csv (Join-Path $PSScriptRoot "$label.csv")
    $end = $rows[-1]
    if ($end.phase -ne 'end' -or $end.temp -ne '0' -or $end.connections -ne '0' -or $end.errors -ne '0' -or
        $end.json -ne '0' -or $end.range -ne $end.tcp_to_http -or $end.binary -ne $end.http_to_tcp -or $end.post -ne $end.binary) {
        throw 'Incomplete or invalid control run'
    }
    Get-IntervalResult $label 'total' $rows[0] $rows[-2]
}
$controls | Export-Csv (Join-Path $PSScriptRoot 'controls.csv') -NoTypeInformation -Encoding ascii
$windows = Import-Csv (Join-Path $PSScriptRoot 'windows.csv')
$medians = foreach ($group in ($windows | Group-Object size,receive_kib)) {
    [pscustomobject]@{
        bytes = $group.Group[0].size
        receive_kib = $group.Group[0].receive_kib
        pairs = $group.Group[0].operations
        median_ms = Get-MedianValue ($group.Group | ForEach-Object { [int]$_.ms })
    }
}
$medians | Export-Csv (Join-Path $PSScriptRoot 'buffers.csv') -NoTypeInformation -Encoding ascii

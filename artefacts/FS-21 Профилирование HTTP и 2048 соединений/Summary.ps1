param([string[]]$Names = @("baseline", "final"))
$ErrorActionPreference = 'Stop'
function Measure-Window($name, $a, $b) {
    $count = [long]$b.http_to_tcp - $a.http_to_tcp
    $large = [long]$b.large_http_count - $a.large_http_count
    $pairs = $count + [long]$b.tcp_to_http - $a.tcp_to_http
    $elapsed = [int]$b.seconds - $a.seconds
    function Get-AverageMs($key, $n = $count) {
        [math]::Round(([long]$b.$key - $a.$key) / 1000 / $n, 3)
    }
    [pscustomobject]@{
        run = $name
        from_s = $a.seconds
        to_s = $b.seconds
        pairs = $pairs
        pairs_s = [math]::Round($pairs / $elapsed, 2)
        alloc_bytes_pair = [math]::Round(([long]$b.alloc - $a.alloc) / $pairs)
        cpu_ms_pair = [math]::Round(([long]$b.cpu_ms - $a.cpu_ms) / $pairs, 3)
        post_ms = [math]::Round(([long]$b.post_server_ms - $a.post_server_ms) / $count, 3)
        http_read_ms = [math]::Round(([long]$b.http_read_ms - $a.http_read_ms) / ($pairs - $count), 3)
        tcp_read_ms = [math]::Round(([long]$b.tcp_read_ms - $a.tcp_read_ms) / $count, 3)
        tcp_write_ms = [math]::Round(([long]$b.tcp_write_ms - $a.tcp_write_ms) / ($pairs - $count), 3)
        pool_pending_pct = [math]::Round(100 * ([long]$b.pending_pool_samples - $a.pending_pool_samples) / ([long]$b.samples - $a.samples), 2)
        queue_ms = Get-AverageMs queue_us
        read_ms = Get-AverageMs read_us
        sha256_ms = Get-AverageMs sha256_us
        gate_ms = Get-AverageMs publication_wait_us
        small_save_ms = Get-AverageMs small_save_us ($count - $large)
        stage_ms = Get-AverageMs large_stage_us $large
        write_wait_ms = Get-AverageMs write_wait_us $large
        publish_ms = Get-AverageMs large_publish_us $large
        saturated_pct = [math]::Round(100 * ([long]$b.all_array_slots_busy - $a.all_array_slots_busy) / ([long]$b.samples - $a.samples), 2)
    }
}
foreach ($name in $Names) {
    $rows = Import-Csv -LiteralPath (Join-Path $PSScriptRoot "$name.csv")
    $end = $rows[-1]
    $done = $rows[-2]
    if ($end.phase -ne "end" -or $done.phase -ne "done" -or $end.temp -ne 0 -or
        $end.connections -ne 0 -or $end.errors -ne 0 -or $end.json -ne 0 -or
        $end.binary -ne $end.http_to_tcp -or $end.post -ne $end.binary -or
        $end.range -ne $end.tcp_to_http -or
        ($rows | Where-Object { $_.phase -ne "end" -and $_.connections -ne 2048 })) {
        throw "Invalid run $name"
    }
    Measure-Window $name $rows[0] $done
    $previous = $rows[0]
    $next = 120
    foreach ($row in $rows) {
        if ($row.phase -eq 'run' -and [int]$row.seconds -ge $next) {
            Measure-Window $name $previous $row
            $previous = $row
            $next += 120
        }
    }
}

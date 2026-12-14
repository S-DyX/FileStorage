param([ValidatePattern('^[a-zA-Z0-9_-]+$')][string[]]$Labels=@('before','after','final','tuned'))
$ErrorActionPreference='Stop'
function Get-Median($items, $key) {
    $values=@($items | ForEach-Object {[long]$_.$key} | Sort-Object)
    $middle=$values.Count -shr 1
    if($values.Count % 2){return $values[$middle]}
    return ($values[$middle-1]+$values[$middle])/2
}
$stats=foreach($label in $Labels){
    & "$PSScriptRoot/Analyze.ps1" -Label $label | Out-Null
    $rows=Import-Csv "$PSScriptRoot/$label.csv"
    $done=$rows | Where-Object phase -eq 'done'
    $start=$rows | Where-Object phase -eq 'start'
    $rest=$rows[-1]
    if(@($done).Count -ne 1 -or $rest.phase -ne 'rest'){throw 'Expected one complete cycle per file'}
    $pairs=[long]$done.http_to_tcp+[long]$done.tcp_to_http
    $active=@($rows | Where-Object { $_.phase -eq 'run' -and [int]$_.ms -lt 300000 })
    $steady=@($active | Where-Object { [int]$_.ms -gt 60000 })
    if($steady.Count -lt 3){throw 'Too few steady-state samples'}
    $sid=$done.server_pid
    $trace=Import-Csv "$PSScriptRoot/$label-$sid.csv"
    if($trace.Count -ge 50000){throw 'Trace buffer full'}
    if ($label -in 'before','after','final','tuned') {
        if ([long]$done.server_data_on_pool -or [long]$done.server_group_on_pool -or
            ![long]$done.server_data_calls -or ![long]$done.server_group_calls) {throw "Disk isolation failed: $label"}
        $workers=Get-Content "$PSScriptRoot/$label-errors.log" | Where-Object {$_ -like 'disk_workers *'}
        if ($workers[-1] -ne 'disk_workers phase=rest count=0' -or ($workers | Where-Object {$_ -notmatch 'count=[0-4]$'})){
            throw "Unexpected disk workers: $label"
        }
    }
    foreach($side in 'server','client'){
        $summary=[ordered]@{
            label=$label; side=$side; pid=$done.("${side}_pid"); pairs=$pairs
            pairs_s=[math]::Round(1000*$pairs/[int]$done.ms,2)
            cpu_ms=[long]$done.("${side}_cpu_ms")-[long]$start.("${side}_cpu_ms")
            bytes_pair=[math]::Round(([long]$done.("${side}_alloc")-[long]$start.("${side}_alloc"))/$pairs)
        }
        foreach($key in 'private','heap','committed','fragmented','threads','handles','pending','pool'){
            $column=$side+'_'+$key
            $unit=if($key -in 'private','heap','committed','fragmented'){1MB}else{1}
            $max=($active | Measure-Object -Property $column -Maximum).Maximum
            $summary[$key+'_max']=[math]::Round($max/$unit,1)
            $summary[$key+'_median']=[math]::Round((Get-Median $steady $column)/$unit,1)
            $summary[$key+'_rest']=[math]::Round([long]$rest.$column/$unit,1)
        }
        foreach($key in 'worker_starts','worker_stops','contentions','contention_us','max_contention_us','data_calls','data_us','data_on_pool','group_calls','group_us','group_on_pool','gen2','pause_us'){
            $summary[$key]=[long]$done.("${side}_$key")
        }
        $warm=$steady[0]
        $windowPairs=$pairs-[long]$warm.http_to_tcp-[long]$warm.tcp_to_http
        $summary['waits_per_1000']=[math]::Round(1000*$summary.contentions/$pairs,2)
        $summary['steady_waits_per_1000']=[math]::Round(1000*($summary.contentions-[long]$warm.("${side}_contentions"))/$windowPairs,2)
        $summary['steady_wait_us_pair']=[math]::Round(($summary.contention_us-[long]$warm.("${side}_contention_us"))/$windowPairs,3)
        $summary['steady_bytes_pair']=[math]::Round(([long]$done.("${side}_alloc")-[long]$warm.("${side}_alloc"))/$windowPairs)
        [pscustomobject]$summary
    }
}
$stats | Export-Csv "$PSScriptRoot/comparison.csv" -NoTypeInformation
$stats | Format-Table label,side,pairs,pairs_s,bytes_pair,private_max,private_median,private_rest,heap_median

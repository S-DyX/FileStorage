param([ValidatePattern('^[a-zA-Z0-9_-]+$')][string[]]$Labels=@('net10','net6'),[int]$Seconds=450,[int[]]$Clients=@(512,1024,2048,4096))
$ErrorActionPreference='Stop'
function Get-Pairs($row) { [long]$row.http_to_tcp + [long]$row.tcp_to_http }
function Get-Rate($a,$b) { [math]::Round(1000*((Get-Pairs $b)-(Get-Pairs $a))/([int]$b.ms-[int]$a.ms),2) }
function Get-Median($items,$name) {
    $values=@($items | ForEach-Object {[long]$_.$name} | Sort-Object)
    $middle=$values.Count -shr 1
    if($values.Count % 2){return $values[$middle]}
    ($values[$middle-1]+$values[$middle])/2
}
$report=foreach($label in $Labels) {
    & "$PSScriptRoot/Analyze.ps1" -Label $label | Out-Null
    $rows=Import-Csv "$PSScriptRoot/$label.csv"
    $log=Get-Content "$PSScriptRoot/$label-errors.log"
    $done=@($rows | Where-Object phase -eq 'done')
    if(($done.target -join ',') -ne ($Clients -join ',')){throw "Incorrect sequence $label"}
    $workers=@($log | Where-Object {$_ -like 'disk_workers *'})
    if(($workers | Where-Object {$_ -notmatch 'count=[0-4]$'}) -or $workers[-1] -ne 'disk_workers phase=rest count=0'){throw "Disk threads $label"}
    foreach ($row in $done) {
        $current=@($rows | Where-Object cycle -eq $row.cycle)
        $start=$current[0]
        if ($start.phase -ne 'start' -or [int]$row.ms -lt $Seconds*1000 -or [long]$row.server_data_on_pool -or [long]$row.server_group_on_pool) { throw "Invalid cycle $label" }
        $active=@($current | Where-Object { $_.phase -eq 'run' -and [int]$_.ms -lt $Seconds*1000 })
        $steady=@($active | Where-Object { [int]$_.ms -gt 60000 })
        if ($steady.Count -lt 9){throw 'Too few samples'}
        $idle=$current | Where-Object phase -eq 'idle'
        $pairs=(Get-Pairs $row)-(Get-Pairs $start)
        foreach($side in 'server','client') {
            $id=$row.("${side}_pid")
            if(!($log -contains "pid=$id gc_heaps=4")){throw "Heap count not confirmed $label $side"}
            $data=[ordered]@{series=$label;side=$side;target=$row.target;pid=$id;ms=$row.ms;pairs=$pairs
                pairs_s=(Get-Rate $start $row); steady_s=(Get-Rate $steady[0] $steady[-1])
                early_s=(Get-Rate $steady[0] $steady[4]); late_s=(Get-Rate $steady[-5] $steady[-1])
                written_mib=[math]::Round(([long]$row.written-[long]$start.written)/1MB,2)
                checked_mib=[math]::Round(([long]$row.checked_bytes-[long]$start.checked_bytes)/1MB,2)}
            foreach($key in 'private','heap','committed','fragmented','threads','handles','pending','pool','Socket','Event','Thread','Disk') {
                $col=$side+'_'+$key
                $unit=if($key -in 'private','heap','committed','fragmented'){1MB}else{1}
                $data[$key+'_max']=[math]::Round(($active | Measure-Object -Property $col -Maximum).Maximum/$unit,1)
                $data[$key+'_median']=[math]::Round((Get-Median $steady $col)/$unit,1)
                $data[$key+'_idle']=[math]::Round([long]$idle.$col/$unit,1)
                $data[$key+'_end']=[math]::Round([long]$current[-1].$col/$unit,1)
            }
            foreach($key in 'cpu_ms','kernel_ms','alloc','gen0','gen1','gen2','pause_us','matched_us','worker_starts','worker_stops','contentions','contention_us','data_calls','data_us','group_calls','group_us') {
                $col=$side+'_'+$key
                $data[$key]=[long]$row.$col-[long]$start.$col
            }
            $data['bytes_pair']=[math]::Round($data.alloc/$pairs)
            $data['cpu_ms_pair']=[math]::Round($data.cpu_ms/$pairs,3)
            $data['cpu_pct']=[math]::Round(100*$data.cpu_ms/[int]$row.ms/[Environment]::ProcessorCount,2)
            [pscustomobject]$data
        }
    }
}
$report | Export-Csv "$PSScriptRoot/comparison.csv" -NoTypeInformation
$report | Format-Table series,side,target,pairs,pairs_s,early_s,late_s,private_max,private_median,private_idle
& "$PSScriptRoot/Threads.ps1" -Labels $Labels

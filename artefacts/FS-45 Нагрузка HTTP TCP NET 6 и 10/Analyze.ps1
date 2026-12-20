param([ValidatePattern("^[a-zA-Z0-9_-]+$")][string]$Label="net10")
$ErrorActionPreference="Stop"
$rows=@(Import-Csv "$PSScriptRoot/$Label.csv")
if($rows[-1].phase -ne 'rest' -or ($rows.server_pid | Sort-Object -Unique).Count -ne 1 -or
    ($rows.client_pid | Sort-Object -Unique).Count -ne 1){throw "Incomplete run or process restart"}
$types='Socket','Disk','Pipe','Char','Event','Thread','Semaphore','Mutant','IoCompletion','Section','Process','Token','Key','TpWorkerFactory','Timer','WaitCompletionPacket','EtwRegistration','IRTimer','ALPCPort','Other','Gone'
$summary=foreach($r in $rows){
    $connected=$r.phase -in 'start','run','done'
    $expected=if($connected){[int]$r.target}else{0}
    if([int]$r.connections -ne $expected -or [int]$r.errors -or [int]$r.server_errors -or [int]$r.temp -gt 0){
        throw "Unexpected state at cycle $($r.cycle) $($r.phase)"
    }
    foreach($side in 'server','client'){
        $sum=0
        foreach($type in $types){$sum+=[int]$r.("${side}_$type")}
        $sockets=[int]$r.("${side}_Socket")
        if($sockets -lt $expected){throw "Incomplete socket count"}
        [pscustomobject]@{
            cycle=$r.cycle; target=$r.target; phase=$r.phase; ms=$r.ms; process=$side
            handles=$r.("${side}_handles"); classified_total=$sum; sockets=$sockets
            sockets_minus_clients=$sockets-$expected
            disk=$r.("${side}_Disk"); events=$r.("${side}_Event"); thread_handles=$r.("${side}_Thread")
            exited_thread_handles=$r.("${side}_exitedThreadHandles"); threads=$r.("${side}_threads")
            heap_mib=[math]::Round([long]$r.("${side}_heap")/1MB,1)
            private_mib=[math]::Round([long]$r.("${side}_private")/1MB,1)
            observed_new_thread_handles=$r.("${side}_new_threads"); observed_new_event_handles=$r.("${side}_new_events")
            pool=$r.("${side}_pool"); worker_starts=$r.("${side}_worker_starts"); worker_stops=$r.("${side}_worker_stops")
            active_timers=$r.("${side}_timers")
            gen2=$r.("${side}_gen2")
        }
    }
}
$summary | Export-Csv "$PSScriptRoot/$Label-resources.csv" -NoTypeInformation
$prev=$rows[0]
$cycles=foreach($done in $rows | Where-Object phase -eq 'done'){
    $current=@($rows | Where-Object cycle -eq $done.cycle)
    $idle=$current | Where-Object phase -eq 'idle' | Select-Object -First 1
    $post=[int]$idle.post-[int]$prev.post
    $http=[int]$done.http_to_tcp-[int]$prev.http_to_tcp
    $tcp=[int]$done.tcp_to_http-[int]$prev.tcp_to_http
    $extra=[int]$done.post_extra-[int]$prev.post_extra
    $ranges=[int]$done.range_extra-[int]$prev.range_extra
    $verified=[int]$done.verified-[int]$prev.verified
    $snapshots=[int]$idle.snapshots-[int]$prev.snapshots
    if(!$idle -or $http -lt 1 -or $tcp -lt 1 -or $snapshots -lt 2 -or $post -ne ($http+$extra) -or
        [int]$idle.range-[int]$prev.range -ne ($tcp+$ranges) -or $verified -ne 8 -or $idle.binary -ne $idle.post -or [int]$idle.json){
        throw "Incomplete cycle $($done.cycle)"
    }
    [pscustomobject]@{
        cycle=$done.cycle; target=$done.target; http_to_tcp=$http; tcp_to_http=$tcp
        post=$post; range=($tcp+$ranges); verified=$verified; snapshots=$snapshots; done_ms=$done.ms
        idle_handles=$idle.server_handles; idle_sockets=$idle.server_Socket; idle_disk=$idle.server_Disk
        idle_events=$idle.server_Event; idle_thread_handles=$idle.server_Thread
    }
    $prev=$idle
}
$cycles | Export-Csv "$PSScriptRoot/$Label-summary.csv" -NoTypeInformation
$cycles | Format-Table

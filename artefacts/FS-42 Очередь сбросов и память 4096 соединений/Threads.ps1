param([ValidatePattern('^[a-zA-Z0-9_-]+$')][string[]]$Labels=@('before','after','final','tuned'))
$ErrorActionPreference='Stop'
$statistics=foreach($label in $Labels){
    $rows=Import-Csv "$PSScriptRoot/$label.csv"
    foreach($side in 'server','client'){
        $id=$rows[0].("${side}_pid")
        $events=@(Import-Csv "$PSScriptRoot/$label-$id.csv")
        if(!$events.Count -or $events.Count -ge 50000){throw "Missing or truncated trace for $label $side"}
        $workers=@{}
        $intervals=[Collections.Generic.List[object]]::new()
        $created=0
        $starts=0
        $stops=0
        foreach($e in $events){
            if($e.event_id -eq 85){$created++}
            if($e.event_id -eq 50){
                $starts++
                $item=[pscustomobject]@{os_thread=$e.os_thread; start=$e.time; stop=$null; lifetime_ms=$null}
                $workers[$e.os_thread]=$item
                $intervals.Add($item)
            }
            if($e.event_id -eq 51){
                $stops++
                if($workers.ContainsKey($e.os_thread)){
                    $item=$workers[$e.os_thread]
                    $item.stop=$e.time
                    $item.lifetime_ms=[math]::Round(([DateTimeOffset]$item.stop-[DateTimeOffset]$item.start).TotalMilliseconds,2)
                    $workers.Remove($e.os_thread)
                }
                else{
                    $intervals.Add([pscustomobject]@{os_thread=$e.os_thread; start=$null; stop=$e.time; lifetime_ms=$null})
                }
            }
        }
        $intervals | Export-Csv "$PSScriptRoot/$label-$side-workers.csv" -NoTypeInformation
        $matched=@($intervals | Where-Object { $_.start -and $_.stop })
        [pscustomobject]@{series=$label; process=$side; pid=$id; clr_thread_created=$created
            worker_starts=$starts; worker_stops=$stops; matched=$matched.Count
            adjustments=@($events | Where-Object event_id -eq 55).Count
            live_os_threads_end=$rows[-1].("${side}_threads")
            exited_thread_handles_end=$rows[-1].("${side}_exitedThreadHandles")}
    }
}
$statistics | Export-Csv "$PSScriptRoot/threads.csv" -NoTypeInformation
$statistics | Format-Table

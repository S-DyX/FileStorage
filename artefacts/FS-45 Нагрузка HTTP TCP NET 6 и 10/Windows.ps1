param([string[]]$Labels=@('net10','net6'))
$ErrorActionPreference='Stop'
function Get-Delta($key) { [long]$b.$key - [long]$a.$key }
function Get-Mean($key,$n,$scale=1) { if($n -gt 0){[math]::Round((Get-Delta $key)/$n/$scale,3)} }
$stats=foreach($label in $Labels) {
    $rows=Import-Csv "$PSScriptRoot/$label.csv"
    foreach($part in $rows | Where-Object phase -eq 'done'){
        $cycle=@($rows | Where-Object cycle -eq $part.cycle)
        $active=@($cycle | Where-Object { $_.phase -eq 'run' -and [int]$_.ms -lt 450000 -and [int]$_.ms -gt 60000 })
        foreach($window in 'all','early','late'){
            switch($window){
                all   {$a=$cycle[0];$b=$part}
                early {$a=$active[0];$b=$active[4]}
                late  {$a=$active[-5];$b=$active[-1]}
            }
            $h=Get-Delta http_to_tcp
            $t=Get-Delta tcp_to_http
            $n=$h+$t
            $ms=Get-Delta ms
            [pscustomobject]@{
                series=$label;target=$part.target;window=$window;start=$a.ms;end=$b.ms
                pairs=$n;pairs_s=[math]::Round($n*1000/$ms,2)
                http_write_ms=Get-Mean http_write_ms $h
                tcp_read_ms=Get-Mean tcp_read_ms $h
                tcp_write_ms=Get-Mean tcp_write_ms $t
                http_read_ms=Get-Mean http_read_ms $t
                group_ms=Get-Mean server_group_us (Get-Delta server_group_calls) 1000
                data_ms=Get-Mean server_data_us (Get-Delta server_data_calls) 1000
                group_calls=Get-Delta server_group_calls
                data_calls=Get-Delta server_data_calls
                server_cpu_ms_pair=Get-Mean server_cpu_ms $n
                kernel_ms_pair=Get-Mean server_kernel_ms $n
                client_cpu_ms_pair=Get-Mean client_cpu_ms $n
                gc_suspension_ms=[math]::Round((Get-Delta server_matched_us)/1000,1)
                client_suspension_ms=[math]::Round((Get-Delta client_matched_us)/1000,1)
                contention_ms=[math]::Round((Get-Delta server_contention_us)/1000,1)
                http_slots=[math]::Round((Get-Delta http_write_ms)/$ms,2)
                tcp_slots=[math]::Round((Get-Delta tcp_write_ms)/$ms,2)
                read_slots=[math]::Round((Get-Delta http_read_ms)/$ms,2)
            }
        }
    }
}
$stats | Export-Csv "$PSScriptRoot/windows.csv" -NoTypeInformation
$stats | Format-Table series,target,window,pairs_s,http_write_ms,tcp_read_ms,tcp_write_ms,http_read_ms,group_ms,data_ms

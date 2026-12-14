param([string]$Label='isolated')
$ErrorActionPreference='Stop'
$rows=Import-Csv "$PSScriptRoot/$Label.csv"
if ($rows[-1].phase -ne "cool"){throw 'Incomplete run'}
function Get-MedianValue($points, $column){
    $values=@($points | ForEach-Object {[long]$_.$column} | Sort-Object)
    $middle=$values.Count -shr 1
    if($values.Count % 2){return $values[$middle]}
    return ($values[$middle-1]+$values[$middle])/2
}
function Get-WindowStats($first,$last,$name){
    $points=$rows | Where-Object { $_.phase -eq "run" -and [int]$_.ms -ge $first*1000 -and [int]$_.ms -lt ($last+5)*1000 }
    if ($points.Count -lt 2){throw 'Too few samples'}
    $a=$points[0]
    $b=$points[-1]
    $ops=[int]$b.http_to_tcp+[int]$b.tcp_to_http-[int]$a.http_to_tcp-[int]$a.tcp_to_http
    foreach($side in 'server','client'){
        $values=[ordered]@{
            window=$name
            side=$side
            begin_ms=$a.ms
            end_ms=$b.ms
            pairs_s=[math]::Round(1000*$ops/([int]$b.ms-[int]$a.ms),2)
            errors=[int]$b.errors-[int]$a.errors
        }
        foreach($key in 'heap','private','threads','handles'){
            $column=$side+'_'+$key
            $unit=if($key -in 'heap','private'){1MB}else{1}
            $stats=$points | Measure-Object -Property $column -Maximum -Minimum
            $values[$key+'_min']=[math]::Round($stats.Minimum/$unit,1)
            $values[$key+'_median']=[math]::Round((Get-MedianValue $points $column)/$unit,1)
            $values[$key+'_max']=[math]::Round($stats.Maximum/$unit,1)
            $values[$key+'_cool']=[math]::Round([long]$rows[-1].$column/$unit,1)
        }
        [pscustomobject]$values
    }
}
@(
    Get-WindowStats 15 600 'active'
    Get-WindowStats 120 240 'early'
    Get-WindowStats 480 600 'late'
) | Export-Csv "$PSScriptRoot/$Label-summary.csv" -NoTypeInformation

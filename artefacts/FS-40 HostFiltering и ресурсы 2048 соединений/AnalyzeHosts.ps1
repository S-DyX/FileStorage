param([ValidatePattern("^[a-zA-Z0-9_-]+$")][string]$Label="filter")
$ErrorActionPreference="Stop"
$summary=foreach($mode in "before","after"){
    $files=@(Get-ChildItem "$PSScriptRoot/$Label-$mode-*.csv")
    if(!$files.Count){throw "Missing $mode data"}
    $all=foreach($file in $files){
        $rows=@(Import-Csv $file.FullName)
        if($rows.Count -ne 12){throw "Incomplete file $file"}
        foreach($row in $rows){
            if([int]$row.unexpected -or [int]$row.accepted+[int]$row.filtered -ne [int]$row.requests){throw "Invalid counts in $file"}
            if($row.mode -like "reload*" -and [int]$row.reloads -lt 1){throw "Missing reloads"}
            if($row.mode -eq "reloadDenied" -and [int]$row.accepted){throw "Denied host accepted"}
            if($mode -eq "after" -and $row.mode -eq "reload" -and [int]$row.filtered){throw "Valid host rejected"}
        }
        $rows
    }
    foreach($group in ($all | Group-Object allowed,mode)){
        [pscustomobject]@{
            series=$mode; runs=$files.Count; allowed=$group.Group[0].allowed; mode=$group.Group[0].mode
            requests=($group.Group | Measure-Object requests -Sum).Sum
            accepted=($group.Group | Measure-Object accepted -Sum).Sum
            filtered=($group.Group | Measure-Object filtered -Sum).Sum
            reloads=($group.Group | Measure-Object reloads -Sum).Sum
        }
    }
}
$summary | Export-Csv "$PSScriptRoot/$Label-summary.csv" -NoTypeInformation
$summary | Where-Object mode -like 'reload*' | Format-Table

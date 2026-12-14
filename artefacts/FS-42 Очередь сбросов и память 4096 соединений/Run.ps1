param([switch]$Reload,[ValidateRange(0,128)][int]$ClientHeapCount=0,[ValidateRange(0,128)][int]$HeapCount=4,[ValidateRange(8,3600)][int]$Seconds=300,[ValidateRange(1,4096)][int[]]$Clients=@(4096),[ValidatePattern("^[a-zA-Z0-9_-]+$")][string]$Label="repeat")
$ErrorActionPreference="Stop"
$old=$env:FS40_RELOAD
$env:FS40_RELOAD=if($Reload){"1"}else{"0"}
$priorLabel=$env:FS42_LABEL
$env:FS42_LABEL=$Label
Push-Location $PSScriptRoot
try {
    if(Test-Path "$Label.csv"){throw "Choose a fresh -Label"}
    dotnet build Mixed.csproj -o "bin/$Label-build" -c Release -m:1 -p:UseSharedCompilation=false -p:GeneratePackageOnBuild=false -p:NuGetAudit=false -p:FileStorageGcHeapCount=$HeapCount > "$Label-build.log"
    if($LASTEXITCODE){throw "Build failed"}
    $options=@()
    if($ClientHeapCount) {
        $config=Get-Content "bin/$Label-build/Mixed.runtimeconfig.json" -Raw | ConvertFrom-Json -AsHashtable
        $config.runtimeOptions.configProperties['System.GC.HeapCount']=$ClientHeapCount
        $config | ConvertTo-Json -Depth 10 | Set-Content "$Label.runtimeconfig.json" -Encoding utf8NoBOM
        $options=@('exec','--runtimeconfig',"$Label.runtimeconfig.json")
    }
    dotnet @options "bin/$Label-build/Mixed.dll" $Seconds @Clients 2> "$Label-errors.log" | ForEach-Object {
        Add-Content -LiteralPath "$Label.csv" -Value $_
        ($_ -split ',')[0..6] -join ','
    }
    if ($LASTEXITCODE) {throw "Load failed"}
    $last=Import-Csv "$Label.csv" | Select-Object -Last 1
    if ($last.phase -ne "rest" -or [int]$last.connections -ne 0 -or [int]$last.errors -ne 0 -or [int]$last.server_errors -ne 0 -or [int]$last.temp -ne 0 -or [int]$last.snapshots -eq 0) {throw "Validation failed"}
    if ($Reload -and !(Select-String -Path "$Label-errors.log" -Pattern '^reloads=[1-9]')){throw "No reloads recorded"}
} finally {$env:FS42_LABEL=$priorLabel; $env:FS40_RELOAD=$old; Pop-Location}

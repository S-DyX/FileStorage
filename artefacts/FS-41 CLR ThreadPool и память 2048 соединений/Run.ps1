param([switch]$Reload,[ValidateRange(0,128)][int]$HeapCount=4,[ValidateRange(8,3600)][int]$Seconds=300,[ValidateRange(1,2048)][int[]]$Clients=@(2048),[ValidatePattern("^[a-zA-Z0-9_-]+$")][string]$Label="repeat")
$ErrorActionPreference="Stop"
$old=$env:FS40_RELOAD
$env:FS40_RELOAD=if($Reload){"1"}else{"0"}
$priorLabel=$env:FS41_LABEL
$env:FS41_LABEL=$Label
Push-Location $PSScriptRoot
try {
    if(Test-Path "$Label.csv"){throw "Choose a fresh -Label"}
    dotnet build Mixed.csproj -o "bin/$Label-build" -c Release -m:1 -p:UseSharedCompilation=false -p:GeneratePackageOnBuild=false -p:NuGetAudit=false -p:FileStorageGcHeapCount=$HeapCount > "$Label-build.log"
    if($LASTEXITCODE){throw "Build failed"}
    dotnet "bin/$Label-build/Mixed.dll" $Seconds @Clients 2> "$Label-errors.log" | ForEach-Object {
        Add-Content -LiteralPath "$Label.csv" -Value $_
        ($_ -split ',')[0..6] -join ','
    }
    if ($LASTEXITCODE) {throw "Load failed"}
    $last=Import-Csv "$Label.csv" | Select-Object -Last 1
    if ($last.phase -ne "rest" -or [int]$last.connections -ne 0 -or [int]$last.errors -ne 0 -or [int]$last.server_errors -ne 0 -or [int]$last.temp -ne 0 -or [int]$last.snapshots -eq 0) {throw "Validation failed"}
    if ($Reload -and !(Select-String -Path "$Label-errors.log" -Pattern '^reloads=[1-9]')){throw "No reloads recorded"}
} finally {$env:FS41_LABEL=$priorLabel; $env:FS40_RELOAD=$old; Pop-Location}

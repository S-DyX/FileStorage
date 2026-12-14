param([int]$Seconds=600,[int]$Clients=512,[ValidatePattern("^[a-zA-Z0-9_-]+$")][string]$Label="repeat")
$ErrorActionPreference="Stop"
Push-Location $PSScriptRoot
try {
    if(Test-Path "$Label.csv"){throw "Choose a fresh -Label"}
    dotnet build Mixed.csproj -o "bin/$Label-build" -c Release -m:1 -p:UseSharedCompilation=false -p:GeneratePackageOnBuild=false -p:NuGetAudit=false > "mixed-build.log"
    if($LASTEXITCODE){throw "Build failed"}
    dotnet "bin/$Label-build/Mixed.dll" $Seconds $Clients 8 2> "$Label-errors.log" | ForEach-Object {
        Add-Content -LiteralPath "$Label.csv" -Value $_
        ($_ -split ',')[0..4] -join ','
    }
    if ($LASTEXITCODE) {throw "Load failed"}
    $last=Import-Csv "$Label.csv" | Select-Object -Last 1
    if ($last.phase -ne "cool" -or [int]$last.connections -ne 0 -or [int]$last.errors -ne 0 -or [int]$last.server_errors -ne 0 -or [int]$last.temp -ne 0 -or [int]$last.snapshots -eq 0) {throw "Validation failed"}
} finally {Pop-Location}

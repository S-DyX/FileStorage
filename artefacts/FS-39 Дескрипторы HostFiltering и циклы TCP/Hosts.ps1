param([ValidatePattern("^[a-zA-Z0-9_-]+$")][string]$Label="host-repeat")
$ErrorActionPreference="Stop"
Push-Location $PSScriptRoot
try {
    if(Test-Path "$Label.csv"){throw "Choose a fresh -Label"}
    dotnet build Mixed.csproj -o "bin/$Label-build" -c Release -m:1 -p:UseSharedCompilation=false -p:GeneratePackageOnBuild=false -p:NuGetAudit=false > "$Label-build.log"
    if($LASTEXITCODE){throw "Build failed"}
    dotnet "bin/$Label-build/Mixed.dll" --hosts 2> "$Label-errors.log" | Tee-Object -FilePath "$Label.csv"
    if($LASTEXITCODE){throw "Host tests failed"}
} finally {Pop-Location}

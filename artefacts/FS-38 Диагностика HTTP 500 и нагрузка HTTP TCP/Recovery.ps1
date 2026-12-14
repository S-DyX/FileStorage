param([ValidateRange(1,10000)][int]$Repeat=300,[string]$Label='restart')
$ErrorActionPreference='Stop'
$prevTrace=$env:FS38_TRACE
$prevRepeat=$env:FS38_REPEAT
Push-Location "$PSScriptRoot/../.."
try {
    $env:FS38_TRACE=Join-Path $PSScriptRoot "$Label-exceptions.log"
    if(Test-Path $env:FS38_TRACE){throw "Choose a fresh -Label"}
    $env:FS38_REPEAT="$Repeat"
    dotnet build FileStorage.Tests/FileStorage.Tests.csproj -c Release -m:1 -p:UseSharedCompilation=false -p:GeneratePackageOnBuild=false -p:NuGetAudit=false
    if($LASTEXITCODE){throw "Build failed"}
    dotnet vstest FileStorage.Tests/bin/Release/net6.0/FileStorage.Tests.dll --Tests:RepeatedHttpRecovery *> "$PSScriptRoot/$Label.log"
    $code=$LASTEXITCODE
    Get-Content "$PSScriptRoot/$Label.log"
    if($code){throw "Recovery tests failed"}
} finally {
    $env:FS38_TRACE=$prevTrace
    $env:FS38_REPEAT=$prevRepeat
    Pop-Location
}

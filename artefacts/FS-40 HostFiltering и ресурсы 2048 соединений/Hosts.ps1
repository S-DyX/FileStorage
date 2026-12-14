param([ValidateRange(1,20)][int]$Repeat=3,[ValidatePattern("^[a-zA-Z0-9_-]+$")][string]$Label="host-repeat")
$ErrorActionPreference="Stop"
Push-Location $PSScriptRoot
try {
    if(Test-Path "$Label-before-1.csv"){throw "Choose a fresh -Label"}
    dotnet build Mixed.csproj -o "bin/$Label-build" -c Release -m:1 -p:UseSharedCompilation=false -p:GeneratePackageOnBuild=false -p:NuGetAudit=false > "$Label-build.log"
    if($LASTEXITCODE){throw "Build failed"}
    $old=$env:FS40_BASELINE
    try {
        foreach($n in 1..$Repeat){
            foreach($mode in "before","after"){
                $env:FS40_BASELINE=if($mode -eq "before"){"1"}else{"0"}
                $name="$Label-$mode-$n"
                dotnet "bin/$Label-build/Mixed.dll" --hosts 2> "$name-errors.log" | Tee-Object -FilePath "$name.csv"
                if($LASTEXITCODE){throw "Host tests failed"}
            }
        }
    } finally {$env:FS40_BASELINE=$old}
} finally {Pop-Location}

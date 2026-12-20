param([ValidateSet('net6.0','net10.0')][string]$Framework='net10.0',[switch]$Reload,[ValidateRange(0,128)][int]$ClientHeapCount=4,[ValidateRange(0,128)][int]$HeapCount=4,[ValidateRange(8,3600)][int]$Seconds=450,[ValidateRange(1,4096)][int[]]$Clients=@(512,1024,2048,4096),[ValidatePattern("^[a-zA-Z0-9_-]+$")][string]$Label="repeat")
$ErrorActionPreference="Stop"
$old=$env:FS40_RELOAD
$env:FS40_RELOAD=if($Reload){"1"}else{"0"}
$priorLabel=$env:FS45_LABEL
$env:FS45_LABEL=$Label
Push-Location $PSScriptRoot
try {
    if(Test-Path "$Label.csv"){throw "Choose a fresh -Label"}
    $api="../../FileStorage.Api.Host/FileStorage.Api.Host.csproj"
    if($Framework -eq 'net6.0'){
        # Compile a private copy of the same host sources with the old TFM.
        $copy=New-Item -ItemType Directory -Force "bin/$Label-api"
        Get-ChildItem ../../FileStorage.Api.Host -File -Filter *.cs | Copy-Item -Destination $copy
        foreach($dir in 'Controllers','Helpers','Services'){Copy-Item "../../FileStorage.Api.Host/$dir" -Recurse -Destination $copy}
        $xml=(Get-Content $api -Raw).Replace('net10.0','net6.0').Replace('..\FileStorage.','..\..\..\..\FileStorage.')
        $api="bin/$Label-api/FileStorage.Api.Host.csproj"
        $xml | Set-Content $api
    }
    dotnet build Mixed.csproj "-p:BenchTFM=$Framework" "-p:ApiProject=$api" -o "bin/$Label-build" -c Release -m:1 -p:UseSharedCompilation=false -p:GeneratePackageOnBuild=false -p:NuGetAudit=false -p:FileStorageGcHeapCount=$HeapCount > "$Label-build.log"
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
} finally {$env:FS45_LABEL=$priorLabel; $env:FS40_RELOAD=$old; Pop-Location}

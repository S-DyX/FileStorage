param([ValidateSet("old","new")] [string] $Variant="new", [int] $Runs=3, [switch] $Stress)
$ErrorActionPreference="Stop"
Push-Location $PSScriptRoot
try {
    $package=if($Variant -eq "old") {"../FS-31 Повторная запись файлов/FileStorage.Core.10.0.36.nupkg"} else {"FileStorage.Core.10.0.37.nupkg"}
    $dir=New-Item -ItemType Directory -Force -Path "bin/$Variant"
    $zip=[IO.Compression.ZipFile]::OpenRead((Resolve-Path $package))
    try {[IO.Compression.ZipFileExtensions]::ExtractToFile($zip.GetEntry("lib/net6.0/FileStorage.Core.dll"),(Join-Path $dir.FullName "FileStorage.Core.dll"),$true)}
    finally {$zip.Dispose()}
    dotnet build Parallel.csproj -c Release -m:1 -t:Rebuild "-p:Variant=$Variant" -p:UseSharedCompilation=false -p:NuGetAudit=false > "bin/build-$Variant.log"
    if($LASTEXITCODE){throw "Build failed"}
    if ($Stress) {
        dotnet bin/Release/net6.0/Parallel.dll --stress > "$Variant-stress.csv" 2> "bin/$Variant-stress-errors.log"
        if ($LASTEXITCODE){throw "Stress failed"}
        Get-Content "$Variant-stress.csv"
        return
    }
    foreach ($i in 1..$Runs) {
        dotnet bin/Release/net6.0/Parallel.dll > "$Variant$i.csv" 2> "bin/$Variant$i-errors.log"
        if ($LASTEXITCODE){throw "Run failed"}
        Get-Content "$Variant$i.csv"
    }
} finally {Pop-Location}

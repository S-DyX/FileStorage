param([ValidateSet("old","new")][string[]]$Versions=@("old","new"), [int]$Files=16384,[int]$Rows=2000000,[string]$Label="mixed")
$ErrorActionPreference="Stop"
Push-Location $PSScriptRoot
try {
    foreach ($Variant in $Versions) {
        $package=if($Variant -eq "old") {"../FS-34 Восстановление индекса и очистка TTL/FileStorage.Core.10.0.39.nupkg"} else {"FileStorage.Core.10.0.40.nupkg"}
        $dir=New-Item -ItemType Directory -Force -Path "bin/$Variant"
        $zip=[IO.Compression.ZipFile]::OpenRead((Resolve-Path $package))
        try {[IO.Compression.ZipFileExtensions]::ExtractToFile($zip.GetEntry("lib/net6.0/FileStorage.Core.dll"),(Join-Path $dir.FullName "FileStorage.Core.dll"),$true)}
        finally {$zip.Dispose()}
        dotnet build Recovery.csproj -c Release -m:1 -t:Rebuild "-p:Variant=$Variant" -p:UseSharedCompilation=false -p:NuGetAudit=false > "bin/build-$Variant.log"
        if ($LASTEXITCODE){throw "Build failed"}
        Copy-Item 'bin/Release/net6.0/Recovery.*' $dir.FullName
        dotnet "bin/$Variant/Recovery.dll" $Files $Rows > "$Label-$Variant.csv" 2> "bin/$Variant-errors.log"
        if ($LASTEXITCODE){throw "Run failed"}
        Get-Content "$Label-$Variant.csv"
    }
} finally {Pop-Location}

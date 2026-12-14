$ErrorActionPreference="Stop"
Push-Location $PSScriptRoot
try {
    foreach ($Variant in "old","new") {
        $package=if($Variant -eq "old") {"../FS-32 Параллельные операции по путям/FileStorage.Core.10.0.37.nupkg"} else {"FileStorage.Core.10.0.38.nupkg"}
        $dir=New-Item -ItemType Directory -Force -Path "bin/$Variant"
        $zip=[IO.Compression.ZipFile]::OpenRead((Resolve-Path $package))
        try {[IO.Compression.ZipFileExtensions]::ExtractToFile($zip.GetEntry("lib/net6.0/FileStorage.Core.dll"),(Join-Path $dir.FullName "FileStorage.Core.dll"),$true)}
        finally {$zip.Dispose()}
        dotnet build Paths.csproj -c Release -m:1 -t:Rebuild "-p:Variant=$Variant" -p:UseSharedCompilation=false -p:NuGetAudit=false > "bin/build-$Variant.log"
        if ($LASTEXITCODE){throw "Build failed"}
        Copy-Item 'bin/Release/net6.0/Paths.*' $dir.FullName
    }
    $runs=@{}
    foreach ($name in 'old1','new1','new2','old2','old3','new3') {
        $variant=$name.Substring(0,3)
        dotnet "bin/$variant/Paths.dll" > "$name.csv" 2> "bin/$name-errors.log"
        if ($LASTEXITCODE){throw "Run failed"}
        $runs[$name]=Import-Csv "$name.csv"
    }
    function Get-MedianResult($key,$index,$column) {
        (1..3 | ForEach-Object {[double]$runs["$key$_"][$index].$column} | Sort-Object)[1]
    }
    $rows=for ($i=0;$i -lt $runs.old1.Count;$i++) {
        $row=$runs.old1[$i]
        $before=Get-MedianResult old $i bytes_op
        $after=Get-MedianResult new $i bytes_op
        [pscustomobject]@{
            store=$row.store;operation=$row.operation;n=$row.n
            bytes_old=$before;bytes_new=$after;reduction_pct=[Math]::Round(100*(1-$after/$before),1)
            ns_old=Get-MedianResult old $i ns_op
            ns_new=Get-MedianResult new $i ns_op
            gen0_old=Get-MedianResult old $i gen0
            gen0_new=Get-MedianResult new $i gen0
        }
    }
    $rows | Export-Csv 'summary.csv' -NoTypeInformation
    $rows | Format-Table
} finally {Pop-Location}

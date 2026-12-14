$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    $packages = @{
        old = '../FS-30 Изоляция индексов и FolderStorage/FileStorage.Core.10.0.35.nupkg'
        new = 'FileStorage.Core.10.0.36.nupkg'
    }
    foreach ($key in $packages.Keys) {
        $dest = New-Item -ItemType Directory -Force -Path "bin/$key"
        $zip = [IO.Compression.ZipFile]::OpenRead((Resolve-Path $packages[$key]))
        try {
            [IO.Compression.ZipFileExtensions]::ExtractToFile($zip.GetEntry('lib/net6.0/FileStorage.Core.dll'),
                (Join-Path $dest.FullName 'FileStorage.Core.dll'), $true)
        } finally { $zip.Dispose() }
        dotnet build Repeat.csproj -c Release -m:1 -t:Rebuild "-p:Variant=$key" -p:UseSharedCompilation=false -p:NuGetAudit=false
        if ($LASTEXITCODE) {throw 'Build failed'}
        Copy-Item 'bin/Release/net6.0/Repeat.*' $dest.FullName
    }
    $runs = @{}
    foreach ($name in 'old1','new1','new2','old2','old3','new3') {
        $key = $name.Substring(0,3)
        dotnet "bin/$key/Repeat.dll" > "$name.csv"
        if ($LASTEXITCODE) {throw "Failed $name"}
        $runs[$name] = Import-Csv "$name.csv"
    }
    $rows = for ($i=0; $i -lt $runs.old1.Count; $i++) {
        $case = $runs.old1[$i]
        $before = (1..3 | ForEach-Object {[double]$runs["old$_"][$i].ms_per_op} | Sort-Object)[1]
        $after = (1..3 | ForEach-Object {[double]$runs["new$_"][$i].ms_per_op} | Sort-Object)[1]
        $written = (1..3 | ForEach-Object {[long]$runs["new$_"][$i].write_bytes_per_op} | Sort-Object)[1]
        [pscustomobject]@{size=$case.size;method=$case.method;change=$case.change;old_ms=$before;new_ms=$after;
            speedup=[Math]::Round($before/$after,2);new_write_bytes=$written}
    }
    $rows | Export-Csv 'summary.csv' -NoTypeInformation
    $rows | Format-Table
} finally { Pop-Location }

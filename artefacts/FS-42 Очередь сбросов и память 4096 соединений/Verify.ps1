$ErrorActionPreference='Stop'
Push-Location $PSScriptRoot
try {
    & ./Compare.ps1
    & ./Threads.ps1
    foreach($label in 'before','after','final','tuned'){
        $cycle=Import-Csv "$label-summary.csv"
        if ($cycle.target -ne 4096 -or [int]$cycle.done_ms -lt 300000) {throw "Incomplete $label"}
    }
    foreach ($side in 'client','server') {
        $id=(Import-Csv tuned.csv)[0].("${side}_pid")
        if (!(Select-String -Path tuned-errors.log -SimpleMatch "pid=$id gc_heaps=4")) {throw "Unexpected GC configuration on $side"}
    }
    foreach ($file in 'Mixed.dll','FileStorage.Api.Host.dll','FileStorage.Contracts.Rest.Impl.dll') {
        if ((Get-FileHash "bin/tuned-build/$file").Hash -ne (Get-FileHash "bin/final-build/$file").Hash) {throw "Unexpected tuned binary $file"}
    }
    foreach ($package in Get-ChildItem *.nupkg) {
        $zip=[System.IO.Compression.ZipFile]::OpenRead($package.FullName)
        try {
            if (!$zip.GetEntry('README.md')) {throw "Missing README in $package"}
            foreach($version in '6','8','9','10'){
                if (!($zip.Entries.FullName -like "lib/net$version.0/*.dll")) {throw "Missing net$version.0"}
            }
            if($package.Name -like 'FileStorage.Contracts.Rest.Impl*') {
                $stream=$zip.GetEntry('lib/net6.0/FileStorage.Contracts.Rest.Impl.dll').Open()
                try {
                    if ((Get-FileHash -InputStream $stream).Hash -ne (Get-FileHash FileStorage.Contracts.Rest.Impl.dll).Hash) {throw 'NuGet assembly mismatch'}
                } finally { $stream.Dispose() }
            }
            "$package includes README and net6/8/9/10"
        } finally { $zip.Dispose() }
    }
    foreach ($file in 'FileStorage.Api.Host.dll','FileStorage.Api.Host.runtimeconfig.json','FileStorage.Contracts.Impl.dll','FileStorage.Contracts.Rest.Impl.dll') {
        if ((Get-FileHash $file).Hash -ne (Get-FileHash "bin/final-build/$file").Hash) {throw "Mismatch $file"}
    }
    Get-ChildItem *.dll,*.nupkg,*.runtimeconfig.json | Get-FileHash | ForEach-Object {
        "$($_.Hash)  $(Split-Path -Leaf $_.Path)"
    } | Set-Content SHA256.txt
    "Verified"
} finally { Pop-Location }

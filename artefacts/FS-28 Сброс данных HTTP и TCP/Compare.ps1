param([ValidateRange(1,600)][int]$Seconds = 30)
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
$old = $env:FILESTORAGE_HttpUploadFlushParallel
try {
    foreach ($name in 'p1','r1','r2','p2') {
        if (Test-Path "$name.csv") { throw "File already exists $name.csv" }
    }
    $env:FILESTORAGE_HttpUploadFlushParallel = '8'
    foreach ($name in 'p1','r1','r2','p2') {
        $dir = if ($name.StartsWith('p')) { 'bin/Release/net6.0' } else { 'bin/net6.0' }
        dotnet "$dir/Mixed.dll" $Seconds 32 8 | Tee-Object -FilePath "$name.csv" |
            ForEach-Object { "$name " + (($_ -split ',')[0..4] -join ',') }
        if ($LASTEXITCODE) { throw "Failed $name" }
    }
}
finally {
    $env:FILESTORAGE_HttpUploadFlushParallel = $old
    Pop-Location
}

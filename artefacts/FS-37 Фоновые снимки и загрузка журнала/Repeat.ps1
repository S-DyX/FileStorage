$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    foreach ($case in 'new2','old2','old3','new3') {
        $variant = $case.Substring(0,3)
        dotnet "bin/$variant/Recovery.dll" 4096 2000000 $variant > "$case.csv" 2> "bin/$case-errors.log"
        if ($LASTEXITCODE) {throw "Benchmark failed $case"}
        Get-Content "$case.csv" -Tail 1
    }
} finally { Pop-Location }

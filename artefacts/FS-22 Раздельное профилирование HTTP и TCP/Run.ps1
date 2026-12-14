param(
    [ValidateSet('split','alternate','workstation')] [string]$Mode = 'split',
    [ValidateRange(1,86400)] [int]$Seconds = 600,
    [ValidateRange(1,2048)] [int]$Clients = 2048,
    [string]$Output = "repeat-$Mode.csv"
)
$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    if (Test-Path -LiteralPath $Output) { throw "Output already exists $Output" }
    $dir = 'bin/Release/net6.0'
    $options = @()
    if ($Mode -eq 'workstation') {
        # Only the parent process receives this config. The server uses Mixed.runtimeconfig.json.
        $config = Get-Content "$dir/Mixed.runtimeconfig.json" -Raw | ConvertFrom-Json
        $config.runtimeOptions.configProperties.'System.GC.Server' = $false
        $config | ConvertTo-Json -Depth 10 | Set-Content -Encoding ascii "$dir/client.runtimeconfig.json"
        $options = @('exec','--runtimeconfig',"$dir/client.runtimeconfig.json")
    }
    $options += @("$dir/Mixed.dll",$Seconds,$Clients,12)
    if ($Mode -eq 'alternate') { $options += '--alternate' }
    dotnet @options | Tee-Object -FilePath $Output | ForEach-Object { ($_ -split ',')[0..4] -join ',' }
    if ($LASTEXITCODE) { throw 'Workload failed' }
    $last = Import-Csv -LiteralPath $Output | Select-Object -Last 1
    if ($last.phase -ne 'end' -or [int]$last.server_server_gc -ne 1 -or
        [int]$last.client_server_gc -ne [int]($Mode -ne 'workstation')) { throw 'Invalid run or GC mode' }
}
finally { Pop-Location }

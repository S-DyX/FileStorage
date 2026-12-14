param(
    [ValidateSet('split','alternate','workstation')] [string]$Mode = 'split',
    [ValidateRange(1,86400)] [int]$Seconds = 180,
    [switch]$DefaultBlocks,
    [switch]$ProjectVolume,
    [ValidateRange(1,2048)] [int]$Clients = 32,
    [string]$Output = "repeat-$Mode.csv"
)
$ErrorActionPreference = 'Stop'
$oldBlocks = $env:FS27_DEFAULT_BLOCKS
$oldTmp = $env:TMP
$oldTemp = $env:TEMP
Push-Location $PSScriptRoot
try {
    if (Test-Path -LiteralPath $Output) { throw "Output already exists $Output" }
    $env:FS27_DEFAULT_BLOCKS = if ($DefaultBlocks) { '1' } else { '0' }
    if ($ProjectVolume) {
        $env:TMP = (Resolve-Path obj).Path
        $env:TEMP = $env:TMP
    }
    $dir = 'bin/Release/net6.0'
    $options = @()
    if ($Mode -eq 'workstation') {
        # Only the parent process receives this config. The server uses Mixed.runtimeconfig.json.
        $config = Get-Content "$dir/Mixed.runtimeconfig.json" -Raw | ConvertFrom-Json
        $config.runtimeOptions.configProperties.'System.GC.Server' = $false
        $config | ConvertTo-Json -Depth 10 | Set-Content -Encoding ascii "$dir/client.runtimeconfig.json"
        $options = @('exec','--runtimeconfig',"$dir/client.runtimeconfig.json")
    }
    $options += @("$dir/Mixed.dll",$Seconds,$Clients,8)
    if ($Mode -eq 'alternate') { $options += '--alternate' }
    dotnet @options | Tee-Object -FilePath $Output | ForEach-Object { ($_ -split ',')[0..4] -join ',' }
    if ($LASTEXITCODE) { throw 'Workload failed' }
    $last = Import-Csv -LiteralPath $Output | Select-Object -Last 1
    if ($last.phase -ne 'end' -or [int]$last.server_server_gc -ne 1 -or
        [int]$last.client_server_gc -ne [int]($Mode -ne 'workstation')) { throw 'Invalid run or GC mode' }
}
finally {
    $env:FS27_DEFAULT_BLOCKS = $oldBlocks
    $env:TMP = $oldTmp
    $env:TEMP = $oldTemp
    Pop-Location
}

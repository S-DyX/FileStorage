$ErrorActionPreference = 'Stop'
$out = $PSScriptRoot
'variant,scenario,count,ms,allocated_mib,peak_managed_delta_mib,read_ops,write_ops,write_bytes,other_ops' | Set-Content "$out/repeat.csv"
foreach ($variant in 'new','old','old','new','new','old') {
    dotnet "$out/bin/$variant/Recovery.dll" 128 2000000 | Where-Object { $_ -like 'journal_*' } | ForEach-Object {"$variant,$_" } | Tee-Object "$out/repeat.csv" -Append
    if ($LASTEXITCODE) {exit 1}
}

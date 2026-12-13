$ErrorActionPreference = 'Stop'
function Get-RunMedian($rows, $property) {
    $values = @($rows | ForEach-Object { [double]$_.$property } | Sort-Object)
    if ($values.Count -ne 3) { throw "Expected three values for $property" }
    $values[1]
}

$before = Import-Csv -Path (Get-ChildItem $PSScriptRoot -Filter 'before?.csv').FullName
$after = Import-Csv -Path (Get-ChildItem $PSScriptRoot -Filter 'after?.csv').FullName
foreach ($row in $before) {
    if ($row.json -ne $row.iterations -or $row.range -ne '0') { throw 'Unexpected baseline response' }
}
foreach ($row in $after) {
    if ($row.range -ne $row.iterations -or $row.json -ne '0' -or $row.bytes -ne $row.body_bytes) { throw 'Unexpected range response' }
}
$summary = foreach ($storage in 'file','folder') {
    foreach ($bytes in 4096,65536,1048576) {
        $old = $before | Where-Object { $_.storage -eq $storage -and $_.bytes -eq $bytes }
        $new = $after | Where-Object { $_.storage -eq $storage -and $_.bytes -eq $bytes }
        $oldMs = Get-RunMedian $old ms
        $newMs = Get-RunMedian $new ms
        $oldAlloc = Get-RunMedian $old allocated_bytes
        $newAlloc = Get-RunMedian $new allocated_bytes
        [pscustomobject]@{
            storage = $storage
            bytes = $bytes
            iterations = $old[0].iterations
            before_ms = $oldMs
            after_ms = $newMs
            speedup = [math]::Round($oldMs / $newMs, 2)
            before_alloc_per_read = [math]::Round($oldAlloc / $old[0].iterations)
            after_alloc_per_read = [math]::Round($newAlloc / $new[0].iterations)
            alloc_saved_pct = [math]::Round(100 * (1 - $newAlloc / $oldAlloc), 1)
            before_body = $old[0].body_bytes
            after_body = $new[0].body_bytes
        }
    }
}
$summary | Export-Csv (Join-Path $PSScriptRoot 'summary.csv') -NoTypeInformation -Encoding ascii

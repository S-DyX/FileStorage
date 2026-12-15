[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PreviousDir,
    [Parameter(Mandatory)][string]$CurrentDir,
    [ValidateSet('deb','rpm','p10','p11','docker')][string[]]$Targets = @('deb','rpm','p10','p11','docker'),
    [ValidatePattern('^\d+\.\d+\.\d+$')][string]$Version = '10.0.2'
)
$ErrorActionPreference = 'Stop'
function Invoke-CheckDocker {
    docker @args
    if ($LASTEXITCODE) { throw "Docker failed: $args" }
}
function Get-Digest([byte[]]$Data) {
    [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($Data))
}
function Send-Block([string]$Key,[byte[]]$Data,[bool]$Final,[byte[]]$Prefix) {
    $previous = ''
    if ($Prefix.Length) { $previous = Get-Digest ([Text.Encoding]::ASCII.GetBytes((Get-Digest $Prefix))) }
    $uri = "$api/upload-block?name=upgrade&id=$($Key*40)&session=$($Key*64)&sha256=$(Get-Digest $Data)&final=$Final&offset=$($Prefix.Length)&previous=$previous"
    $reply = Invoke-WebRequest $uri -Method Post -ContentType 'application/octet-stream' -Body $Data -TimeoutSec 20
    if ($reply.StatusCode -ne 200) { throw "HTTP block failed $Key" }
}
function Assert-File([string]$Key,[byte[]]$Data) {
    $reply = Invoke-RestMethod "$api/getbytes?name=upgrade&id=$($Key*40)&offset=0&count=$($Data.Length)" -TimeoutSec 15
    $digest = Get-Digest ([Convert]::FromBase64String($reply.bytes))
    if ($digest -ne (Get-Digest $Data)) { throw "Corruption $Key" }
    Write-Host "Verified file $Key SHA256 $digest"
}
function Test-StorageState([string]$Port,[switch]$Resume) {
    $api = "http://127.0.0.1:$Port/api/v1/filestorage"
    $deadline = (Get-Date).AddSeconds(45)
    while ($true) {
        try {
            $count = (Invoke-RestMethod "$api/count?name=upgrade" -TimeoutSec 5).count
            break
        } catch {
            if ((Get-Date) -ge $deadline) { throw }
            Start-Sleep -Milliseconds 500
        }
    }
    if ($Resume) {
        if ($count -ne 1) { throw "Unexpected restored count $count" }
        Assert-File a $data
        Send-Block b $tail $true $prefix
        Assert-File b ($prefix + $tail)
        if ((Invoke-RestMethod "$api/count?name=upgrade").count -ne 2) { throw 'Incorrect count after resume' }
    } else {
        if ($count -ne 0) { throw 'Expected an empty test store' }
        Send-Block a $data $true
        Send-Block b $prefix $false
        Assert-File a $data
        if ((Invoke-RestMethod "$api/count?name=upgrade").count -ne 1) { throw 'Incorrect count before upgrade' }
    }
}
function Test-PackageUpgrade($target) {
    $dir = if ($target -in 'p10','p11') { "altlinux/$target" } else { $target }
    $kind = if ($target -eq 'deb') { 'deb' } else { 'rpm' }
    $old = @(Get-ChildItem -LiteralPath "$PreviousDir/$dir" -Filter "bsa-filestorage*.$kind" -File)
    $new = @(Get-ChildItem -LiteralPath "$CurrentDir/$dir" -Filter "bsa-filestorage*.$kind" -File)
    if ($old.Count -ne 1 -or $new.Count -ne 1) { throw "Expected one old and one new package for $target" }
    $oldVersion = [version](Split-Path -Leaf $PreviousDir)
    if ($oldVersion -ge [version]$Version) { throw 'Expected ascending package versions' }
    Write-Host "$target $oldVersion -> $Version baseline SHA256 $((Get-FileHash $old[0].FullName).Hash)"
    $base = "bsa-filestorage-base:$target"
    Invoke-CheckDocker build --platform linux/amd64 --target "${target}base" -t $base -f "$PSScriptRoot/Check.Dockerfile" $PSScriptRoot
    $probe = "$PSScriptRoot/UpgradeProbe/bin/Release/net10.0/linux-x64/publish"
    $id = Invoke-CheckDocker run -d -p 127.0.0.1::11580 -e "kind=$kind" -v "${probe}:/probe:ro" -v "$($old[0].FullName):/old.${kind}:ro" -v "$($new[0].FullName):/new.${kind}:ro" -v "${PSScriptRoot}/check-upgrade.sh:/check.sh:ro" $base sleep infinity
    try {
        $port = (Invoke-CheckDocker port $id 11580/tcp).Split(':')[-1]
        Invoke-CheckDocker exec $id bash /check.sh seed "$oldVersion"
        foreach ($resume in $false,$true) {
            if ($resume) { Invoke-CheckDocker exec $id bash /check.sh upgrade $Version }
            Invoke-CheckDocker exec -d -u bsafilestorage $id bash /check.sh start
            Test-StorageState $port -Resume:$resume
            Invoke-CheckDocker exec $id bash /check.sh stop
            Invoke-CheckDocker exec -u bsafilestorage $id /probe/UpgradeProbe
        }
        Invoke-CheckDocker exec $id bash /check.sh remove
        Write-Host "PASS upgrade $target configs journal snapshot resume removal"
    } catch {
        docker exec $id tail -40 /tmp/api.log
        throw
    } finally { docker rm -fv $id | Out-Null }
}
function Test-StorageCompose {
    $project = "fs44" + [guid]::NewGuid().ToString('N')
    $compose = @('compose','-p',$project,'-f',"$CurrentDir/docker/docker-compose.yml")
    $oldVersion = [version](Split-Path -Leaf $PreviousDir)
    if ($oldVersion -ge [version]$Version) { throw 'Expected ascending image versions' }
    $tag = "bsa-filestorage:$oldVersion"
    if (!(Invoke-CheckDocker image ls -q $tag)) {
        Invoke-CheckDocker load -i "$PreviousDir/docker/bsa-filestorage-$oldVersion.tar"
    }
    $oldImage = Invoke-CheckDocker image inspect --format '{{.Id}}' $tag
    Write-Host "Compose $tag ($oldImage) -> $Version"
    $override = Join-Path ([IO.Path]::GetTempPath()) "$project.yml"
    $saved = $env:HTTP_PORT,$env:TCP_PORT,$env:MIN_FREE_BYTES
    try {
        $env:HTTP_PORT='0'
        $env:TCP_PORT='0'
        $env:MIN_FREE_BYTES='1'
        # The previous image does not have a readiness endpoint.
        "services:`n  filestorage:`n    image: $tag`n    healthcheck:`n      disable: true" |
            Set-Content -LiteralPath $override -Encoding utf8NoBOM
        foreach ($resume in $false,$true) {
            if (!$resume) {
                Invoke-CheckDocker @compose -f $override up -d --pull never
            } else {
                Invoke-CheckDocker @compose up -d --pull never --force-recreate --wait --wait-timeout 90
            }
            $port = (Invoke-CheckDocker @compose port filestorage 11580).Split(':')[-1]
            Test-StorageState $port -Resume:$resume
        }
        Write-Host 'PASS Compose healthcheck, volume persistence and resume on recreate'
    } finally {
        $env:HTTP_PORT,$env:TCP_PORT,$env:MIN_FREE_BYTES = $saved
        if (Test-Path -LiteralPath $override) { Remove-Item -LiteralPath $override }
        Invoke-CheckDocker @compose down --volumes
    }
}
$data = [byte[]]::new(65537)
$prefix = [byte[]]::new(65536)
$tail = [byte[]]::new(37)
$random = [Random]::new(44)
$random.NextBytes($data)
$random.NextBytes($prefix)
$random.NextBytes($tail)
if ($Targets -ne 'docker') {
    dotnet publish "$PSScriptRoot/UpgradeProbe/UpgradeProbe.csproj" -c Release
    if ($LASTEXITCODE) { throw 'UpgradeProbe build failed' }
}
foreach ($target in $Targets) {
    if ($target -eq 'docker') { Test-StorageCompose }
    else { Test-PackageUpgrade $target }
}

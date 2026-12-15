[CmdletBinding()]
param(
    [ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+$')][string]$Version = '10.0.2',
    [ValidateSet('docker','deb','rpm','p10','p11')][string[]]$Targets = @('docker','deb','rpm','p10','p11'),
    [switch]$TestUpgrade,
    [string]$PreviousDir,
    [string]$OutDir
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
. "$PSScriptRoot/test-api.ps1"
if (!$OutDir) { $OutDir = Join-Path $root "artefacts/FS-44 Обновление пакетов и HealthCheck/$Version" }
if (!$PreviousDir) { $PreviousDir = Join-Path $root 'artefacts/FS-43 Сборка Linux и Docker/10.0.1' }
if ($TestUpgrade) {
    $PreviousDir = (Resolve-Path -LiteralPath $PreviousDir).Path
    if ([version](Split-Path -Leaf $PreviousDir) -ge [version]$Version) {
        throw 'Upgrade requires a newer version'
    }
    if ((Test-Path -LiteralPath $OutDir) -and (Resolve-Path -LiteralPath $OutDir).Path -eq $PreviousDir) {
        throw 'Upgrade output cannot overwrite the previous release'
    }
}
if (!$Targets.Count -or @($Targets | Sort-Object -Unique).Count -ne $Targets.Count) {
    throw 'Select each target only once'
}
$outPath = (New-Item -ItemType Directory -Force -Path $OutDir).FullName
$work = Join-Path $PSScriptRoot ('out/' + [guid]::NewGuid().ToString('N'))
$publish = Join-Path $work 'publish'
$files = @()
function Invoke-StorageDocker {
    & docker @args
    if ($LASTEXITCODE) { throw "Docker failed ($LASTEXITCODE): $args" }
}
Push-Location $root
try {
    if ((docker info --format '{{.OSType}}') -ne 'linux') { throw 'Linux Docker engine required' }
    New-Item -ItemType Directory -Force -Path $publish | Out-Null
    dotnet publish FileStorage.Api.Host/FileStorage.Api.Host.csproj -c Release -r linux-x64 --self-contained true -m:1 -p:GeneratePackageOnBuild=false "-p:Version=$Version" -p:DebugType=None -o $publish
    if ($LASTEXITCODE) { throw 'Publish failed' }
    foreach ($target in $Targets) {
        Write-Host "Building $target $Version"
        $stage = (New-Item -ItemType Directory -Force -Path "$work/$target").FullName
        $dest = $target
        if ($target -eq 'docker') {
            $image = "bsa-filestorage:$Version"
            Invoke-StorageDocker build --platform linux/amd64 --build-context "shared=$publish" --build-arg SOURCE=shared -f FileStorage.Api.Host/Dockerfile -t $image .
            Test-StorageImage $image
            Invoke-StorageDocker save -o "$stage/bsa-filestorage-$Version.tar" $image
        } else {
            $tools = "bsa-filestorage-tools:$target"
            Invoke-StorageDocker build --platform linux/amd64 --target $target -t $tools -f Install/Tools.Dockerfile Install
            $options = @('run','--rm','--platform','linux/amd64','-v',"${PSScriptRoot}:/src/Install:ro",
                '-v',"${publish}:/publish:ro",'-v',"${stage}:/out",'-e','OUT_DIR=/out','-e','PUBLISH_DIR=/publish',
                '-e',"VERSION=$Version",'-e','SELF_CONTAINED=true')
            if ($target -in 'p10','p11') {
                $dest = "altlinux/$target"
                $options += @('--user','builder','-e',"ALT_BRANCH=$target")
            }
            $kind = if ($target -eq 'deb') {'deb'} else {'rpm'}
            Invoke-StorageDocker @options $tools bash "/src/Install/build-$kind.sh"
            $check = "bsa-filestorage-check:$target-$Version"
            Invoke-StorageDocker build --platform linux/amd64 --target $target -t $check -f Install/Check.Dockerfile $stage
            Test-StorageImage $check -Package
        }
        $result = @(Get-ChildItem -LiteralPath $stage -File)
        if ($result.Count -ne 1) { throw "Expected a single $target artifact" }
        $dir = New-Item -ItemType Directory -Force -Path "$outPath/$dest"
        Copy-Item -LiteralPath $result[0].FullName -Destination $dir.FullName -Force
        $files += "$dest/$($result[0].Name)"
    }
    if ('docker' -in $Targets) {
        $compose = "$outPath/docker/docker-compose.yml"
        (Get-Content "$PSScriptRoot/docker-compose.yml" -Raw).Replace('bsa-filestorage:10.0.2',"bsa-filestorage:$Version") |
            Set-Content -LiteralPath $compose -Encoding utf8NoBOM
        Invoke-StorageDocker compose -f $compose config --quiet
        $files += 'docker/docker-compose.yml'
    }
    if ($TestUpgrade) {
        & "$PSScriptRoot/test-upgrade.ps1" -PreviousDir $PreviousDir -CurrentDir $outPath -Targets $Targets -Version $Version
    }
    $manifest = if ($Targets.Count -eq 5) {'SHA256.txt'} else {"SHA256-$($Targets -join '-').txt"}
    $files | ForEach-Object { "$((Get-FileHash -LiteralPath "$outPath/$_").Hash)  $_" } |
        Set-Content -Encoding ascii -LiteralPath "$outPath/$manifest"
    Write-Host "Verified $outPath"
} finally {
    Pop-Location
    if ((Test-Path -LiteralPath $work) -and (Split-Path -Leaf $work) -match '^[a-f0-9]{32}$' -and
        (Resolve-Path -LiteralPath $work).Path -eq [IO.Path]::GetFullPath($work)) {
        Remove-Item -LiteralPath $work -Recurse -Force
    }
}

$ErrorActionPreference='Stop'
$prev = (Get-Item '../FS-19*/bin/Release/net6.0').FullName
if((Get-Item "$prev/FileStorage.Contracts.Impl.dll").VersionInfo.FileVersion -ne '1.1.49.0' -or (Get-Item "$prev/FileStorage.Contracts.Rest.Impl.dll").VersionInfo.FileVersion -ne '9.0.46.0'){throw 'Missing FS-19 build'}
$baseline = New-Item -ItemType Directory -Path 'bin/reference' -Force
Copy-Item "$prev/*" -Destination $baseline -Recurse -Force
dotnet build Mixed.csproj -c Release -p:UseBaseline=true -p:NuGetAudit=false -o bin/compare -v:q
if($LASTEXITCODE){throw 'Build failed'}
Copy-Item bin/compare/Mixed.dll -Destination $baseline -Force
foreach ($label in 'old1','new1','new2','old2','limit4'){
    $app = if ($label -like 'old*') { 'bin/reference/Mixed.dll' } else { 'bin/Release/net6.0/Mixed.dll' }
    $posts = if ($label -eq 'limit4') {4} else {12}
    dotnet $app --mixed 60 2048 $posts > "$label.csv"
    if($LASTEXITCODE){throw $label}
    Write-Output $label
    Get-Content "$label.csv" -Tail 2
}
foreach ($label in 'old1','new1','new2','old2'){
    $app = if ($label -like 'old*') { 'bin/reference/Mixed.dll' } else { 'bin/Release/net6.0/Mixed.dll' }
    dotnet $app --memory > "probe-$label.csv"
    if($LASTEXITCODE){throw $label}
    Write-Output $label
    Get-Content "probe-$label.csv" -Tail 3
}

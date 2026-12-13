$ErrorActionPreference = 'Stop'
$output = Join-Path $PSScriptRoot 'artifacts/packages'
foreach ($project in 'FileStorage.Core', 'FileStorage.Contracts.Rest.Impl') {
    $path = Join-Path $PSScriptRoot "$project/$project.csproj"
    dotnet pack $path -c Release -o $output -p:GeneratePackageOnBuild=false -m:1
    if ($LASTEXITCODE -ne 0) { throw "Failed to pack $project" }
}

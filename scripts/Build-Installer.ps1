[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
[xml]$buildProperties = Get-Content -LiteralPath (Join-Path $root 'Directory.Build.props') -Raw
$version = [string]$buildProperties.Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Directory.Build.props must contain a stable x.y.z Version.' }
$portableScript = Join-Path $PSScriptRoot 'Build-Portable.ps1'
$local = Join-Path $root 'local-only'
$release = Join-Path $local 'release'
$staging = Join-Path $local 'staging\installer'
$payloadRoot = Join-Path $staging 'payload'
$payloadZip = Join-Path $staging 'payload.zip'
$payloadIndex = Join-Path $staging 'payload.json'
$installerOutput = Join-Path $staging 'publish'
$setup = Join-Path $release ('FramePort-' + $version + '-win-x64-setup.exe')
$oldLocation = Get-Location
$previousEnvironment = @{}
foreach ($name in @('NUGET_PACKAGES', 'NUGET_HTTP_CACHE_PATH', 'DOTNET_CLI_HOME', 'DOTNET_SKIP_FIRST_TIME_EXPERIENCE', 'DOTNET_CLI_TELEMETRY_OPTOUT', 'DOTNET_NOLOGO')) {
    $previousEnvironment[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
}

function Invoke-Dotnet([string[]]$Arguments) {
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) { throw ('dotnet failed with exit code ' + $LASTEXITCODE) }
}

try {
    Set-Location -LiteralPath $root
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw '.NET SDK 9 is required on the build computer.' }
    if (-not (Test-Path -LiteralPath $portableScript -PathType Leaf)) { throw 'Build-Portable.ps1 was not found.' }
    & $portableScript -NoArchive
    if ($LASTEXITCODE -ne 0) { throw ('Portable build failed with exit code ' + $LASTEXITCODE) }

    $portable = Join-Path $release ('FramePort-' + $version + '-win-x64-portable')
    if (-not (Test-Path -LiteralPath (Join-Path $portable 'FramePort.exe') -PathType Leaf)) { throw 'Portable output is incomplete.' }
    if (-not (Test-Path -LiteralPath (Join-Path $portable 'FramePort.Cli.exe') -PathType Leaf)) { throw 'Portable CLI output is incomplete.' }
    $readme = Join-Path $root 'README.md'
    if (-not (Test-Path -LiteralPath $readme -PathType Leaf)) { throw 'README.md is required before creating a release.' }

    foreach ($path in @($payloadRoot, $installerOutput)) {
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force }
        [void][IO.Directory]::CreateDirectory($path)
    }
    if (Test-Path -LiteralPath $payloadZip) { Remove-Item -LiteralPath $payloadZip -Force }
    if (Test-Path -LiteralPath $payloadIndex) { Remove-Item -LiteralPath $payloadIndex -Force }
    foreach ($entry in Get-ChildItem -LiteralPath $portable -Force) {
        Copy-Item -LiteralPath $entry.FullName -Destination $payloadRoot -Recurse -Force
    }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $temporaryZip = Join-Path $staging ('payload-' + [Guid]::NewGuid().ToString('N') + '.zip')
    [IO.Compression.ZipFile]::CreateFromDirectory($payloadRoot, $temporaryZip, [IO.Compression.CompressionLevel]::Optimal, $false)
    Move-Item -LiteralPath $temporaryZip -Destination $payloadZip -Force
    $files = Get-ChildItem -LiteralPath $payloadRoot -Recurse -File | ForEach-Object {
        [PSCustomObject]@{ Path = $_.FullName.Substring($payloadRoot.Length).TrimStart('\', '/').Replace('\', '/'); Length = $_.Length; Sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash }
    }
    $indexJson = [PSCustomObject]@{ FormatVersion = 1; Product = 'FramePort'; Version = $version; Files = @($files) } | ConvertTo-Json -Depth 5
    [IO.File]::WriteAllText($payloadIndex, $indexJson, (New-Object System.Text.UTF8Encoding($false)))

    $cache = Join-Path $local 'nuget\packages'
    $emptySource = Join-Path $local 'nuget\offline-source'
    [void][IO.Directory]::CreateDirectory($cache)
    [void][IO.Directory]::CreateDirectory($emptySource)
    $env:NUGET_PACKAGES = $cache
    $env:NUGET_HTTP_CACHE_PATH = Join-Path $local 'nuget\http-cache'
    $env:DOTNET_CLI_HOME = Join-Path $local 'dotnet-home'
    $env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_NOLOGO = '1'
    $project = Join-Path $root 'src\TransVfpack.Installer\TransVfpack.Installer.csproj'
    Invoke-Dotnet -Arguments @('restore', $project, '-r', 'win-x64', '--source', $emptySource, '--ignore-failed-sources', '-p:RuntimeFrameworkVersion=9.0.11', '-p:TargetLatestRuntimePatch=false', '-p:SelfContained=true', '-p:NuGetAudit=false')
    Invoke-Dotnet -Arguments @('publish', $project, '--no-restore', '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', '-o', $installerOutput, '-p:RuntimeFrameworkVersion=9.0.11', '-p:TargetLatestRuntimePatch=false', '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true', '-p:PublishTrimmed=false', ('-p:Version=' + $version), '-p:NuGetAudit=false')
    $published = Join-Path $installerOutput 'FramePort.Setup.exe'
    if (-not (Test-Path -LiteralPath $published -PathType Leaf)) { throw 'Installer publish did not produce FramePort.Setup.exe.' }
    if (Test-Path -LiteralPath $setup) { Remove-Item -LiteralPath $setup -Force }
    Move-Item -LiteralPath $published -Destination $setup
    Write-Host ('Installer: ' + $setup)
} finally {
    Set-Location -LiteralPath $oldLocation.Path
    foreach ($name in $previousEnvironment.Keys) {
        [Environment]::SetEnvironmentVariable($name, $previousEnvironment[$name], 'Process')
    }
}

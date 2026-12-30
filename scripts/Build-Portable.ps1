[CmdletBinding()]
param([switch]$NoArchive)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
[xml]$buildProperties = Get-Content -LiteralPath (Join-Path $root 'Directory.Build.props') -Raw
$version = [string]$buildProperties.Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Directory.Build.props must contain a stable x.y.z Version.' }
$local = Join-Path $root 'local-only'
$release = Join-Path $local 'release'
$portable = Join-Path $release ('FramePort-' + $version + '-win-x64-portable')
$work = Join-Path $local ('staging\portable-' + [Guid]::NewGuid().ToString('N'))
$previousPackages = $env:NUGET_PACKAGES
$previousCliHome = $env:DOTNET_CLI_HOME
$previousHttpCache = $env:NUGET_HTTP_CACHE_PATH
$previousFirstRun = $env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE
$previousTelemetry = $env:DOTNET_CLI_TELEMETRY_OPTOUT
$previousLogo = $env:DOTNET_NOLOGO
$oldLocation = Get-Location

function Invoke-Dotnet([string[]]$Arguments) {
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) { throw ('dotnet failed with exit code ' + $LASTEXITCODE) }
}

try {
    Set-Location -LiteralPath $root
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw '.NET SDK 9 is required on the build computer.' }
    $sdk = (& dotnet --version)
    if ($LASTEXITCODE -ne 0 -or $sdk -notmatch '^9\.0\.') { throw 'Run this script with .NET SDK 9 (tested with 9.0.308).' }

    $cache = Join-Path $local 'nuget\packages'
    $emptySource = Join-Path $local 'nuget\offline-source'
    foreach ($dir in @($release, $work, $cache, $emptySource)) { [void][IO.Directory]::CreateDirectory($dir) }
    $env:NUGET_PACKAGES = $cache
    $env:NUGET_HTTP_CACHE_PATH = Join-Path $local 'nuget\http-cache'
    $env:DOTNET_CLI_HOME = Join-Path $local 'dotnet-home'
    $env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_NOLOGO = '1'

    # Reuse existing local runtime packages; never download during packaging.
    $candidateCaches = @($previousPackages, (Join-Path $env:USERPROFILE '.nuget\packages')) | Where-Object { $_ }
    foreach ($package in @('microsoft.netcore.app.runtime.win-x64', 'microsoft.windowsdesktop.app.runtime.win-x64', 'microsoft.aspnetcore.app.runtime.win-x64', 'microsoft.net.illink.tasks')) {
        $relative = Join-Path $package '9.0.11'
        $target = Join-Path $cache $relative
        if (-not (Test-Path -LiteralPath (Join-Path $target '.nupkg.metadata'))) {
            $found = $false
            foreach ($candidate in $candidateCaches) {
                $source = Join-Path $candidate $relative
                if ((Test-Path -LiteralPath (Join-Path $source '.nupkg.metadata')) -and ([IO.Path]::GetFullPath($source) -ne [IO.Path]::GetFullPath($target))) {
                    [void][IO.Directory]::CreateDirectory((Split-Path -Parent $target))
                    Copy-Item -LiteralPath $source -Destination $target -Recurse -Force
                    $found = $true
                    break
                }
            }
            if (-not $found) { throw ('Missing offline .NET runtime cache: ' + $relative + '. Prepare it on the build computer, then retry. No download was attempted.') }
        }
    }

    $common = @('-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', '-p:RuntimeFrameworkVersion=9.0.11', '-p:TargetLatestRuntimePatch=false', '-p:NuGetAudit=false', '-p:PublishTrimmed=false', '-p:PublishSingleFile=false', ('-p:Version=' + $version), '-p:RestoreIgnoreFailedSources=true')
    $appOutput = Join-Path $work 'app'
    $cliOutput = Join-Path $work 'cli'
    $projects = @(
        @{ Project = (Join-Path $root 'src\TransVfpack.App\TransVfpack.App.csproj'); Output = $appOutput },
        @{ Project = (Join-Path $root 'src\TransVfpack.Cli\TransVfpack.Cli.csproj'); Output = $cliOutput }
    )
    foreach ($item in $projects) {
        Invoke-Dotnet -Arguments (@('restore', $item.Project, '-r', 'win-x64', '--source', $emptySource, '--ignore-failed-sources', '-p:RuntimeFrameworkVersion=9.0.11', '-p:TargetLatestRuntimePatch=false', '-p:SelfContained=true', '-p:NuGetAudit=false'))
        Invoke-Dotnet -Arguments (@('publish', $item.Project, '--no-restore', '-o', $item.Output) + $common)
    }

    $merged = Join-Path $work 'merged'
    [void][IO.Directory]::CreateDirectory($merged)
    foreach ($sourceDir in @($appOutput, $cliOutput)) {
        foreach ($file in Get-ChildItem -LiteralPath $sourceDir -Recurse -File -Force) {
            $relative = $file.FullName.Substring($sourceDir.Length).TrimStart('\', '/')
            $target = Join-Path $merged $relative
            [void][IO.Directory]::CreateDirectory((Split-Path -Parent $target))
            if (Test-Path -LiteralPath $target) {
                if ((Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash) { throw ('App/CLI publish collision with different content: ' + $relative) }
            } else { Copy-Item -LiteralPath $file.FullName -Destination $target }
        }
    }
    $readme = Join-Path $root 'README.md'
    if (-not (Test-Path -LiteralPath $readme -PathType Leaf)) { throw 'README.md is required before creating a release.' }
    Copy-Item -LiteralPath $readme -Destination (Join-Path $merged 'README.md')
    foreach ($required in @('FramePort.exe', 'FramePort.Cli.exe', 'FramePort.runtimeconfig.json', 'FramePort.Cli.runtimeconfig.json', 'hostfxr.dll', 'hostpolicy.dll', 'coreclr.dll', 'PresentationFramework.dll')) {
        if (-not (Test-Path -LiteralPath (Join-Path $merged $required) -PathType Leaf)) { throw ('Incomplete self-contained publish: ' + $required) }
    }
    if (Test-Path -LiteralPath $portable) { Remove-Item -LiteralPath $portable -Recurse -Force }
    Move-Item -LiteralPath $merged -Destination $portable
    if (-not $NoArchive) {
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $zip = Join-Path $release ('FramePort-' + $version + '-win-x64-portable.zip')
        $temporaryZip = Join-Path $work 'portable.zip'
        [IO.Compression.ZipFile]::CreateFromDirectory($portable, $temporaryZip, [IO.Compression.CompressionLevel]::Optimal, $false)
        Move-Item -LiteralPath $temporaryZip -Destination $zip -Force
        Write-Host ('Portable ZIP: ' + $zip)
    }
    Write-Host ('Portable files: ' + $portable)
} finally {
    Set-Location -LiteralPath $oldLocation.Path
    $env:NUGET_PACKAGES = $previousPackages
    $env:DOTNET_CLI_HOME = $previousCliHome
    $env:NUGET_HTTP_CACHE_PATH = $previousHttpCache
    $env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = $previousFirstRun
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = $previousTelemetry
    $env:DOTNET_NOLOGO = $previousLogo
    if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
}

<#
.SYNOPSIS
Builds the Microsoft.Net.Compilers.Toolset NuGet package from this checkout.

.DESCRIPTION
Packs the compiler in this checkout, including the C# guard statement, into the local NuGet feed at
artifacts\guard-feed. A project that references the package compiles with this compiler instead of the
one in the .NET SDK. The demo in .guard\demo restores from that feed.

Each run builds a package with a new prerelease version (<VersionPrefix>-guard.<UTC timestamp>), replaces
the previous one and records the version in GuardCompilerPackage.props next to it. The demo imports that
file, so its next restore picks up the new compiler instead of reusing an older one from the NuGet cache.

.PARAMETER Configuration
The configuration to build and pack. The default is Release.

.PARAMETER NoRestore
Skips restoring the Roslyn projects. Use it when they are already restored.

.PARAMETER LaunchVS
After the package is built, also builds the Roslyn Visual Studio extension from this checkout, deploys it to
the RoslynDev hive and starts Visual Studio in that hive with .guard\demo\GuardDemo.slnx loaded. Only that
instance understands guard in the editor. Deploying replaces any Roslyn extension already deployed to the
hive, and the build takes several minutes. It requires Visual Studio with the "Visual Studio extension
development" workload. Close any Visual Studio instance that uses the RoslynDev hive first.

.EXAMPLE
.\.guard\build-compiler-package.ps1
dotnet run --project .guard\demo

.EXAMPLE
.\.guard\build-compiler-package.ps1 -LaunchVS
#>
[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',

    [switch]$NoRestore,

    [switch]$LaunchVS
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repoRoot 'src/NuGet/Microsoft.Net.Compilers.Toolset/AnyCpu/Microsoft.Net.Compilers.Toolset.Package.msbuildproj'

# The demo's NuGet.config refers to this feed.
$feed = Join-Path $repoRoot 'artifacts/guard-feed'
$staging = Join-Path $repoRoot 'artifacts/guard-feed-staging'

# Matches VSSDKTargetPlatformRegRootSuffix in eng/targets/Settings.props.
$rootSuffix = 'RoslynDev'

if ($LaunchVS) {
    # Fail before the long builds if Visual Studio can't be launched or the extension can't be deployed.
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
    $devenv = $null
    if (Test-Path -LiteralPath $vswhere) {
        $devenv = & $vswhere -latest -prerelease -products * -requires Microsoft.VisualStudio.Component.VSSDK -property productPath | Select-Object -First 1
    }

    if (-not $devenv -or -not (Test-Path -LiteralPath $devenv)) {
        throw 'Visual Studio with the "Visual Studio extension development" workload was not found.'
    }

    $running = @(Get-CimInstance Win32_Process -Filter "Name = 'devenv.exe'" | Where-Object { $_.CommandLine -match "(?i)/rootsuffix\s+$rootSuffix(\s|$)" })
    if ($running.Count -gt 0) {
        throw "Close the Visual Studio instance that uses the $rootSuffix hive first (process $($running.ProcessId -join ', ')). The extension can't be deployed while it runs."
    }
}

$prefix = dotnet msbuild $project -getProperty:VersionPrefix | Select-Object -Last 1
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($prefix)) {
    throw 'Could not evaluate the compiler package version.'
}

$version = '{0}-guard.{1}' -f $prefix.Trim(), [DateTime]::UtcNow.ToString('yyyyMMddHHmmss', [Globalization.CultureInfo]::InvariantCulture)

if (Test-Path -LiteralPath $staging) {
    Remove-Item -LiteralPath $staging -Recurse -Force
}

$null = New-Item -ItemType Directory -Path $staging

try {
    $arguments = @('pack', $project, '--configuration', $Configuration, '--output', $staging, '--verbosity', 'minimal', "-p:PackageVersion=$version")
    if ($NoRestore) {
        $arguments += '--no-restore'
    }

    & dotnet @arguments
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet pack failed with exit code $LASTEXITCODE."
    }

    $package = Join-Path $staging "Microsoft.Net.Compilers.Toolset.$version.nupkg"
    if (-not (Test-Path -LiteralPath $package)) {
        throw "The package was not produced: $package"
    }

    # Replace the old package only after the new one was built successfully.
    $null = New-Item -ItemType Directory -Force -Path $feed
    Get-ChildItem -LiteralPath $feed -Filter 'Microsoft.Net.Compilers.Toolset.*.nupkg' | Remove-Item -Force
    Move-Item -LiteralPath $package -Destination $feed

    $props = @"
<Project>
  <PropertyGroup>
    <GuardCompilerVersion>$version</GuardCompilerVersion>
  </PropertyGroup>
</Project>

"@
    [IO.File]::WriteAllText((Join-Path $feed 'GuardCompilerPackage.props'), $props, (New-Object Text.UTF8Encoding($false)))
}
finally {
    Remove-Item -LiteralPath $staging -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host "Built Microsoft.Net.Compilers.Toolset $version ($Configuration) in $feed"

if (-not $LaunchVS) {
    Write-Host 'Try it with: dotnet run --project .guard\demo'
    return
}

# This project contains the language services that make the editor understand guard. Deploying also
# builds its ServiceHub and dependency extensions.
$buildArguments = @(
    '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $repoRoot 'eng/build.ps1'),
    '-build', '-configuration', $Configuration,
    '-solution', 'src/VisualStudio/Setup/Roslyn.VisualStudio.Setup.csproj',
    '-deployExtensions', '-rootSuffix', $rootSuffix)
if (-not $NoRestore) {
    $buildArguments += '-restore'
}

& powershell.exe @buildArguments
if ($LASTEXITCODE -ne 0) {
    throw "Building and deploying the Visual Studio extension failed with exit code $LASTEXITCODE."
}

$demoSolution = Join-Path $PSScriptRoot 'demo/GuardDemo.slnx'
Start-Process -FilePath $devenv -ArgumentList '/rootSuffix', $rootSuffix, "`"$demoSolution`""
Write-Host "Started Visual Studio in the $rootSuffix hive with $demoSolution"

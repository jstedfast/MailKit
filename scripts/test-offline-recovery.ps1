#Requires -Version 7.0
<#
.SYNOPSIS
Tests recovery using the package artifacts, not the production projects.
.DESCRIPTION
CI: pwsh -NoProfile -File scripts\test-offline-recovery.ps1
On windows-latest, initialize submodules recursively and install .NET SDKs 8/10
and nuget.exe. The default builds the production packages and uses the build's
restored third-party nupkgs (including SQLite) as a read-only dependency feed.
Alternatively supply a flat PackageDirectory with one offline nupkg and matching
MailKit and MimeKit.Core packages. This path needs only pwsh and .NET 8 SDK/runtime;
DependencySource defaults to nuget.org. Neither path contacts an IMAP service.
The unique obj workspace is removed on success and retained on failure.
#>
[CmdletBinding()]
param(
    [string] $PackageDirectory,
    [string] $DependencySource
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Invoke-Dotnet {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet $args failed ($LASTEXITCODE)" }
}

function Copy-BuildInputs($from, $to) {
    & robocopy $from $to /E /XD bin obj .git /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "Could not stage $from ($LASTEXITCODE)" }
}

$id = 'MailKit.Net.Imap.Offline'
$root = Split-Path $PSScriptRoot
$work = Join-Path $root 'obj' ('offline-recovery-' + [guid]::NewGuid().ToString('N'))
$consumer = Join-Path $work 'consumer'
$cache = Join-Path $work 'packages'
$config = Join-Path $work 'NuGet.Config'
$project = Join-Path $consumer 'OfflineRecoverySmoke.csproj'
$envBackup = @{}
$passed = $false
try {
    New-Item -ItemType Directory -Path $consumer | Out-Null
    if (!$PackageDirectory) {
        if (!$IsWindows) { throw 'Use -PackageDirectory to consume prebuilt artifacts on non-Windows hosts.' }
        Get-Command nuget.exe -ErrorAction Stop | Out-Null
        $src = Join-Path $work 'src'
        $feed = Join-Path $work 'feed'
        New-Item -ItemType Directory -Path $feed | Out-Null
        # Preserve the release nuspecs' relative paths without touching checkout bin/obj.
        foreach ($dir in @('MailKit', $id, 'nuget', 'submodules\MimeKit\MimeKit', 'submodules\MimeKit\nuget')) {
            Copy-BuildInputs (Join-Path $root $dir) (Join-Path $src $dir)
        }
        foreach ($dir in @('.', 'submodules\MimeKit')) {
            Copy-Item (Join-Path $root $dir '*.md') (Join-Path $src $dir)
        }
        $sources = if ($DependencySource) { @('--source', $DependencySource) } else { @() }
        Invoke-Dotnet pack (Join-Path $src $id "$id.csproj") -c Release -o $feed @sources
        foreach ($specPath in @('nuget\MailKit.nuspec', 'submodules\MimeKit\nuget\MimeKit.Core.nuspec')) {
            & nuget.exe pack (Join-Path $src $specPath) -OutputDirectory $feed -NonInteractive -Verbosity quiet
            if ($LASTEXITCODE -ne 0) { throw "nuget pack $specPath failed ($LASTEXITCODE)" }
        }
        if (!$DependencySource) {
            $producerAssets = Get-Content (Join-Path $src $id 'obj' 'project.assets.json') -Raw | ConvertFrom-Json -AsHashtable
            $DependencySource = $producerAssets.project.restore.packagesPath
        }
    } else {
        $feed = (Resolve-Path -LiteralPath $PackageDirectory).Path
        if (!$DependencySource) { $DependencySource = 'https://api.nuget.org/v3/index.json' }
    }

    $packages = @(Get-ChildItem -LiteralPath $feed -Filter "$id.*.nupkg" -File | Where-Object Name -NotLike '*.symbols.nupkg')
    if ($packages.Count -ne 1) { throw "Expected one $id package in $feed" }
    $package = $packages[0]
    $archive = [IO.Compression.ZipFile]::OpenRead($package.FullName)
    try {
        $reader = [IO.StreamReader]::new($archive.GetEntry("$id.nuspec").Open())
        try { [xml] $spec = $reader.ReadToEnd() } finally { $reader.Dispose() }
    } finally { $archive.Dispose() }
    $version = [string] $spec.package.metadata.version
    foreach ($name in @('NUGET_PACKAGES', 'NUGET_HTTP_CACHE_PATH', 'NUGET_PLUGINS_CACHE_PATH')) {
        $envBackup[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
        [Environment]::SetEnvironmentVariable($name, (Join-Path $work $name), 'Process')
    }
    Copy-Item (Join-Path $PSScriptRoot 'OfflineRecoverySmoke' '*.cs*') -Destination $consumer
    @"
<configuration>
  <packageSources><clear/>
    <add key="artifacts" value="$([Security.SecurityElement]::Escape($feed))"/>
    <add key="dependencies" value="$([Security.SecurityElement]::Escape($DependencySource))"/>
  </packageSources>
  <fallbackPackageFolders><clear/></fallbackPackageFolders>
  <packageSourceMapping><clear/>
    <packageSource key="artifacts"><package pattern="$id"/><package pattern="MailKit"/><package pattern="MimeKit.Core"/></packageSource>
    <packageSource key="dependencies"><package pattern="*"/></packageSource>
  </packageSourceMapping>
</configuration>
"@ | Set-Content -LiteralPath $config
    Invoke-Dotnet restore $project --configfile $config --packages $cache "-p:OfflineVersion=$version"
    $assets = Get-Content (Join-Path $consumer 'obj' 'project.assets.json') -Raw | ConvertFrom-Json -AsHashtable
    foreach ($lib in $assets.libraries.Values) {
        if ($lib.type -ne 'package') { throw "Unexpected non-package dependency: $($lib.type)" }
    }
    $restored = Join-Path $cache $assets.libraries["$id/$version"].path
    $hash = (Get-FileHash $package.FullName).Hash
    if ((Get-FileHash (Get-ChildItem $restored -Filter '*.nupkg').FullName).Hash -ne $hash) { throw 'Restored package hash mismatch' }
    Write-Host "Consumer resolved $id/$version SHA256 $hash"
    Invoke-Dotnet build $project -c Release --no-restore "-p:OfflineVersion=$version"
    $dll = Join-Path $consumer 'bin' 'Release' 'net8.0' 'OfflineRecoverySmoke.dll'
    $account = Join-Path $work 'account'
    Invoke-Dotnet $dll queue $account
    Invoke-Dotnet $dll recover $account
    $passed = $true
} finally {
    foreach ($name in $envBackup.Keys) { [Environment]::SetEnvironmentVariable($name, $envBackup[$name], 'Process') }
    if ($passed) { Remove-Item -LiteralPath $work -Recurse -Force } else { Write-Host "Artifacts: $work" }
}

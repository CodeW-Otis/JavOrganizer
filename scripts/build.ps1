#Requires -Version 5.1
<#
.SYNOPSIS
    Builds the JavOrganizer plugin for one or every supported Jellyfin line.

.DESCRIPTION
    Produces one publish folder per build under .\dist\, each ready
    to be copied into a server's plugins directory:

        dist\JavOrganizer-10.8\   (Jellyfin 10.8.x, net6.0)
        dist\JavOrganizer-10.9\   (Jellyfin 10.9.x and every later version,
                                   including releases not yet published,
                                   net8.0)

    Two builds cover the whole supported range. 10.8 needs its own because
    Jellyfin 10.9 moved IPluginServiceRegistrator to another namespace and
    changed its RegisterServices signature, and that interface has to be
    implemented against whichever the running server exposes. Everything
    that changed after 10.9 is resolved at runtime instead, so the 10.9
    build needs no successor as new Jellyfin versions arrive.

    On top of the two builds it writes one release zip per Jellyfin version
    line. Jellyfin picks a plugin build by comparing the targetAbi in the
    manifest with its own version, and every line therefore needs its own
    zip whose .meta sidecar carries that line's targetAbi - even when the
    bytes inside are the same build.

    Each folder also contains the .meta sidecar file Jellyfin uses to
    recognize a manually installed plugin.

.PARAMETER JellyfinVersion
    Build only this build (10.8 or 10.9). Omit to build both.

.PARAMETER Configuration
    Build configuration; defaults to Release.

.EXAMPLE
    .\scripts\build.ps1                       # build everything
    .\scripts\build.ps1 -JellyfinVersion 10.9 # build only the 10.9-and-later build
#>
param(
    [ValidateSet('10.8', '10.9')]
    [string]$JellyfinVersion,
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSCommandPath)
$dist = Join-Path $root 'dist'

$pluginGuid = 'e9e8bfe2-5e0f-4d1a-9a3c-7b7ea4e7581c'
$pluginName = 'JavOrganizer'
$csproj = Join-Path $root 'src\Jellyfin.Plugin.JavOrganizer\Jellyfin.Plugin.JavOrganizer.csproj'
$csprojText = Get-Content -Raw -LiteralPath $csproj
if ($csprojText -notmatch '<Version>([^<]+)</Version>') {
    throw "Could not read <Version> from $csproj"
}
$pluginVersion = $Matches[1].Trim()
if ($pluginVersion.Split('.').Count -eq 3) {
    $pluginVersion += '.0'
}

# Every Jellyfin version line the plugin supports, the build that serves it
# and the targetAbi that build advertises for that line. A server accepts a
# plugin whose targetAbi is not newer than itself, so the newest build is
# offered to every line from 10.9 up - including versions released later.
$lines = @(
    @{ slug = '108'; abi = '10.8.13.0'; build = '10.8' }
    @{ slug = '109'; abi = '10.9.11.0'; build = '10.9' }
    @{ slug = '1010'; abi = '10.10.7.0'; build = '10.9' }
    @{ slug = '1011'; abi = '10.11.11.0'; build = '10.9' }
    @{ slug = '120'; abi = '12.0.0.0'; build = '10.9' }
    @{ slug = '121'; abi = '12.1.0.0'; build = '10.9' }
    @{ slug = '122'; abi = '12.2.0.0'; build = '10.9' }
    @{ slug = '123'; abi = '12.3.0.0'; build = '10.9' }
    @{ slug = '124'; abi = '12.4.0.0'; build = '10.9' }
)

$targets = if ($JellyfinVersion) { @($JellyfinVersion) } else { @('10.8', '10.9') }

$failed = @()
foreach ($v in $targets) {
    Write-Host ""
    Write-Host "=== Building JavOrganizer for Jellyfin $v ===" -ForegroundColor Cyan
    $out = Join-Path $dist "$pluginName-$v"

    dotnet publish $csproj `
        -c $Configuration `
        -p:JellyfinVersion=$v `
        -o $out

    if ($LASTEXITCODE -ne 0) {
        $failed += $v
        continue
    }

    # Meta sidecar: Jellyfin reads this to register a manually installed plugin.
    $meta = @{
        guid        = $pluginGuid
        name        = $pluginName
        version     = $pluginVersion
        targetAbi   = ($lines | Where-Object { $_.build -eq $v } | Select-Object -First 1).abi
        source      = $pluginName
        status      = 'Active'
        autoUpdate  = $false
        installDate = (Get-Date).ToUniversalTime().ToString('o')
    } | ConvertTo-Json -Compress

    Set-Content -Path (Join-Path $out 'Jellyfin.Plugin.JavOrganizer.dll.meta') -Value $meta

    # One release zip per Jellyfin version line this build serves. The zip
    # holds the plugin dll + dependency + meta sidecar at its root, and the
    # meta carries that line's own targetAbi.
    foreach ($line in $lines | Where-Object { $_.build -eq $v }) {
        $stage = Join-Path $dist "_stage-$($line.slug)"
        if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
        New-Item -ItemType Directory -Path $stage | Out-Null
        Copy-Item -Path (Join-Path $out '*') -Destination $stage

        $lineMeta = @{
            guid        = $pluginGuid
            name        = $pluginName
            version     = $pluginVersion
            targetAbi   = $line.abi
            source      = $pluginName
            status      = 'Active'
            autoUpdate  = $false
            installDate = (Get-Date).ToUniversalTime().ToString('o')
        } | ConvertTo-Json -Compress
        Set-Content -Path (Join-Path $stage 'Jellyfin.Plugin.JavOrganizer.dll.meta') -Value $lineMeta

    $zip = Join-Path $dist "$pluginName-$($line.slug)-v$pluginVersion.zip"
        if (Test-Path $zip) { Remove-Item $zip -Force }
        Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip
        Remove-Item $stage -Recurse -Force

        # Jellyfin's InstallationManager verifies the downloaded zip with MD5
        # and compares it to the manifest's `checksum` field, so the catalog
        # checksum MUST be the MD5. Publishing a SHA-256 there makes every
        # catalog install fail with "The checksum of the received data doesn't
        # match" (issue #1). The SHA-256 is kept as an extra integrity sidecar.
        $md5 = (Get-FileHash $zip -Algorithm MD5).Hash.ToLowerInvariant()
        $hash = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
        Write-Host "OK   $out" -ForegroundColor Green
        Write-Host "ZIP  $zip  (targetAbi $($line.abi))" -ForegroundColor Green
        Write-Host "MD5    $md5  (manifest checksum)" -ForegroundColor Green
        Write-Host "SHA256 $hash" -ForegroundColor Green
        $md5 | Set-Content "$zip.md5"
        $hash | Set-Content "$zip.sha256"
    }
}

Write-Host ""
if ($failed.Count -gt 0) {
    Write-Host "FAILED targets: $($failed -join ', ')" -ForegroundColor Red
    exit 1
}

Write-Host "All requested targets built into $dist" -ForegroundColor Green

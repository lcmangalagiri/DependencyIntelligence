<#
.SYNOPSIS
  Regenerates THIRD-PARTY-NOTICES.md from the packages the solution resolves.

.DESCRIPTION
  Run it after changing package references, after `dotnet restore`:
      pwsh scripts/update-third-party-notices.ps1
  The license of each package is read from its published metadata in the NuGet cache.
  Packages used only by the test project are listed separately from those that can be distributed.
#>
$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$cache = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path ([Environment]::GetFolderPath('UserProfile')) '.nuget/packages' }
$sep = [IO.Path]::DirectorySeparatorChar

function Get-Packages([scriptblock]$include) {
  $found = @{}
  Get-ChildItem $root -Recurse -Filter project.assets.json |
    Where-Object { $_.FullName -like "*${sep}obj${sep}*" -and (& $include $_.FullName) } |
    ForEach-Object {
      $json = Get-Content $_.FullName -Raw | ConvertFrom-Json
      foreach ($library in $json.libraries.PSObject.Properties) {
        if ($library.Value.type -eq 'package') { $found[$library.Name] = $true }
      }
    }

  foreach ($key in ($found.Keys | Sort-Object)) {
    $name, $version = $key -split '/', 2
    $dir = Join-Path $cache (Join-Path $name.ToLowerInvariant() $version)
    $nuspec = Get-ChildItem $dir -Filter *.nuspec -ErrorAction SilentlyContinue | Select-Object -First 1

    $license = 'see package'
    $url = ''
    if ($nuspec) {
      $metadata = ([xml](Get-Content $nuspec.FullName -Raw)).package.metadata
      if ($metadata.license) {
        $license = if ($metadata.license.'#text') { $metadata.license.'#text' } else { [string]$metadata.license }
      }
      elseif ($metadata.licenseUrl -like '*corefx*') { $license = 'MIT' }        # points at the .NET (corefx) MIT license
      elseif ($metadata.licenseUrl -like '*xunit*') { $license = 'Apache-2.0' }  # points at xunit's Apache-2.0 license
      elseif ($metadata.licenseUrl) { $license = 'see ' + $metadata.licenseUrl }
      if ($metadata.projectUrl) { $url = [string]$metadata.projectUrl }
    }

    [pscustomobject]@{ Package = $name; Version = $version; License = $license; Url = $url }
  }
}

function Format-Rows($rows) {
  foreach ($row in $rows) {
    $name = if ($row.Url) { "[$($row.Package)]($($row.Url))" } else { $row.Package }
    $license = if ($row.License -match '^[A-Za-z0-9.\-]+$') { "[$($row.License)](https://spdx.org/licenses/$($row.License).html)" } else { $row.License }
    "| $name | $($row.Version) | $license |"
  }
}

$distributed = @(Get-Packages { param($path) $path -notlike "*${sep}tests${sep}*" })
$all = @(Get-Packages { param($path) $true })
$testOnly = @($all | Where-Object { $name = $_.Package; -not ($distributed | Where-Object { $_.Package -eq $name }) })

if ($distributed.Count -eq 0) { throw 'No packages found. Run `dotnet restore` first.' }

$lines = @(
  '# Third-party notices',
  '',
  'Dependency Intelligence is licensed under the Apache License 2.0 (see `LICENSE`). It depends on the open-source packages below,',
  'each under its own license. The license of each package is read from its published metadata when the dependencies are restored.',
  'The full text of each license is included in the package itself and at the SPDX link.',
  '',
  '## Packages used by the application, tools and libraries',
  '',
  '| Package | Version | License |',
  '|---------|---------|---------|'
)
$lines += Format-Rows $distributed
$lines += @(
  '',
  '## Packages used only to build and test (not distributed)',
  '',
  '| Package | Version | License |',
  '|---------|---------|---------|'
)
$lines += Format-Rows $testOnly
$lines += @(
  '',
  'Data from [OSV.dev](https://osv.dev) is queried at run time; it is not bundled. Advisories published there are licensed by their respective sources (see https://google.github.io/osv.dev/data/#data-sources).'
)

# UTF-8 without a byte order mark, with Unix line endings, so diffs stay clean
$text = ($lines -join "`n") + "`n"
[IO.File]::WriteAllText((Join-Path $root 'THIRD-PARTY-NOTICES.md'), $text, (New-Object Text.UTF8Encoding($false)))
Write-Host "Wrote THIRD-PARTY-NOTICES.md: $($distributed.Count) distributed, $($testOnly.Count) build/test-only packages."

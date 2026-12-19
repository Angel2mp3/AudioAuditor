[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string] $SbomPath,
    [Parameter(Mandatory = $true)][string] $OutputPath,
    [Parameter(Mandatory = $true)][string] $MitLicensePath,
    [Parameter(Mandatory = $true)][string] $ApacheLicensePath
)

$ErrorActionPreference = 'Stop'
$expected = '01B3600FF6B24EE4E884D34A1DE0904AB94DDD4141597DC141B9A6EE6DD300C4'
if ((Get-FileHash -LiteralPath $SbomPath -Algorithm SHA256).Hash -ne $expected) {
    throw 'The c2patool 0.27.15 SBOM digest did not match the audited release.'
}
if ((Get-FileHash -LiteralPath $MitLicensePath -Algorithm SHA256).Hash -ne
    '89375A50DE90D2DCAA04406086DA832AD452EBCAF6AB402EF3D51B8401A67C71' -or
    (Get-FileHash -LiteralPath $ApacheLicensePath -Algorithm SHA256).Hash -ne
    '86BDD5DAFAB77451044B6FD6D2EFAB23E3410CE658EB097F04C04F4F54AED62F') {
    throw 'A c2pa-rs controlling license text did not match its reviewed digest.'
}
$sbom = Get-Content -LiteralPath $SbomPath -Raw -Encoding UTF8 | ConvertFrom-Json
if ($sbom.spdxVersion -notlike 'SPDX-*' -or @($sbom.packages).Count -ne 453) {
    throw 'The c2patool SBOM structure or package count was unexpected.'
}

$tab = [char]9
$lines = [Collections.Generic.List[string]]::new()
$lines.Add('c2patool 0.27.15 - complete SPDX component inventory')
$lines.Add('======================================================')
$lines.Add('')
$lines.Add('Official project: https://github.com/contentauth/c2pa-rs')
$lines.Add('Official Windows SBOM SHA-256: ' + $expected)
$lines.Add('')
$lines.Add('c2patool/c2pa-rs is MIT OR Apache-2.0. Both complete license texts')
$lines.Add('are bundled separately. This table lists all components incorporated')
$lines.Add('into the audited Windows executable and their declared licenses.')
$lines.Add('')
$lines.Add('Component' + $tab + 'Version' + $tab + 'Declared license' + $tab + 'Homepage')
foreach ($package in @($sbom.packages) | Sort-Object name, versionInfo) {
    $license = if ($package.licenseDeclared) { $package.licenseDeclared } else { 'NOASSERTION' }
    $projectUrl = if ($package.homepage) { $package.homepage } else { $package.downloadLocation }
    $lines.Add($package.name + $tab + $package.versionInfo + $tab + $license + $tab + $projectUrl)
}
$lines.Add('')
$lines.Add('Upstream declarations and bundled license texts contain the controlling terms.')
$lines.Add('')
$lines.Add('MIT LICENSE')
$lines.Add('===========')
$lines.AddRange([string[]](Get-Content -LiteralPath $MitLicensePath -Encoding UTF8))
$lines.Add('')
$lines.Add('APACHE LICENSE 2.0')
$lines.Add('==================')
$lines.AddRange([string[]](Get-Content -LiteralPath $ApacheLicensePath -Encoding UTF8))
[IO.File]::WriteAllLines($OutputPath, $lines, [Text.UTF8Encoding]::new($false))

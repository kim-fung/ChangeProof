$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'installer-support.ps1')
$root = Join-Path ([IO.Path]::GetTempPath()) ('changeproof-installer-test-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $root | Out-Null
$archive = Join-Path $root 'fixture.zip'
$companion = Join-Path $PSScriptRoot '..\Companion\ChangeProof.Companion.json'
$pin = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes('fixture desktop')))

function Write-Part($Zip, [string]$Name, [string]$Content) {
    $stream = $Zip.CreateEntry($Name).Open()
    try { $stream.Write([Text.Encoding]::UTF8.GetBytes($Content)) } finally { $stream.Dispose() }
}
function New-Fixture([string]$Minimum = '10.0.22000.0', [switch]$Manifest, [switch]$ModelHost, [switch]$WrongManifest) {
    if (Test-Path -LiteralPath $archive) { Remove-Item -LiteralPath $archive }
    $zip = [IO.Compression.ZipFile]::Open($archive, [IO.Compression.ZipArchiveMode]::Create)
    try {
        Write-Part $zip 'AppxManifest.xml' @"
<Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10">
  <Identity Name="ChangeProof.Desktop" Publisher="CN=ChangeProof" Version="0.1.0.1" ProcessorArchitecture="x64"/>
  <Dependencies><TargetDeviceFamily Name="Windows.Desktop" MinVersion="$Minimum"/></Dependencies>
</Package>
"@
        Write-Part $zip 'ChangeProof.Desktop.dll' 'fixture desktop'
        if ($WrongManifest) { Write-Part $zip 'ChangeProof.Companion.json' '{}' }
        elseif ($Manifest) { [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $companion, 'ChangeProof.Companion.json') | Out-Null }
        if ($ModelHost) { Write-Part $zip 'ChangeProof.ModelHost.dll' 'fixture model host' }
    } finally { $zip.Dispose() }
}
function Assert-Rejected([string]$Reason, [scriptblock]$Action) {
    try { & $Action | Out-Null }
    catch {
        if ($_.Exception.Message -notlike "*$Reason*") { throw }
        return
    }
    throw "Expected rejection: $Reason"
}

try {
    New-Fixture -Minimum '10.0.17763.0'
    Read-PackageContents $archive Prior | Out-Null
    Assert-Rejected 'build 22000' { Read-PackageContents $archive Rehearsal }
    New-Fixture
    Read-PackageContents $archive Rehearsal | Out-Null
    Assert-Rejected 'ChangeProof.Companion.json' { Read-PackageContents $archive Integrated $pin }
    New-Fixture -Manifest
    Assert-Rejected 'rehearsal does not include' { Read-PackageContents $archive Rehearsal }
    Assert-Rejected 'ChangeProof.ModelHost.dll' { Read-PackageContents $archive Integrated $pin }
    New-Fixture -WrongManifest -ModelHost
    Assert-Rejected 'staging pin' { Read-PackageContents $archive Integrated $pin }
    New-Fixture -Manifest -ModelHost
    Assert-Rejected 'Desktop assembly' { Read-PackageContents $archive Integrated ('0' * 64) }
    $contents = Read-PackageContents $archive Integrated $pin
    if ($contents.desktopSha256 -cne $pin -or $contents.version -cne '0.1.0.1') { throw 'Missing package evidence.' }

    $workspace = New-Item -ItemType Directory -Path (Join-Path $root 'workspace')
    $locked = Join-Path $workspace.FullName 'locked.txt'
    Set-Content -LiteralPath $locked 'original'
    Set-Content -LiteralPath (Join-Path $workspace.FullName 'observable.txt') 'changed'
    $before = Get-CollectorWorkspaceHashes $workspace.FullName
    Set-Content -LiteralPath $locked 'different'
    if (-not (Compare-Object $before (Get-CollectorWorkspaceHashes $workspace.FullName))) { throw 'Missed pre-existing file change.' }
    Remove-Item -LiteralPath $locked
    Assert-Rejected 'workspace contents' { Get-CollectorWorkspaceHashes $workspace.FullName }

    # Exercise refusal paths only; any attempt to touch UI is an error.
    function winapp { throw 'Unexpected UI request.' }
    function Read-Host { 'PASS' }
    Assert-Rejected 'Uninstall not confirmed' { Confirm-AttendedUninstall 6>$null }
    $output = Join-Path $root 'refused'
    & (Join-Path $PSScriptRoot 'installer-lifecycle.ps1') -RunKind Integrated -PreflightOnly `
        -PriorPackage $archive -CandidatePackage $archive -PriorSha256 $pin -CandidateSha256 $pin `
        -SignerThumbprint ('0' * 40) -ExpectedComputerName '<not-a-guest>' -TargetProvenance 'fixture' -ArtifactDirectory $output
    $report = Get-Content -Raw -LiteralPath (Join-Path $output 'lifecycle-results.json') | ConvertFrom-Json
    if ($LASTEXITCODE -ne 1 -or $report.results.Count -ne 1 -or $report.results[0].detail -notlike '*Expected target name*' -or
        $report.runKind -ne 'Integrated' -or $report.candidate -or $report.attendedCheckpoint -ne 'NOT RUN') {
        throw 'Wrong-target preflight must stop before package, UI or attended checks.'
    }
    function Get-AppxPackage { [pscustomobject]@{ PackageFullName = 'other' } }
    $output = Join-Path $root 'wrong-app'
    & (Join-Path $PSScriptRoot 'accessibility-ui-tests.ps1') -AppPid 0 -ArtifactDirectory $output `
        -InstalledPackageFullName 'fixture' -CandidateSha256 $pin -CandidateSourceSha ('0' * 40) -CandidateDesktopSha256 $pin
    $report = Get-Content -Raw -LiteralPath (Join-Path $output 'accessibility-results.json') | ConvertFrom-Json
    if ($LASTEXITCODE -ne 1 -or $report.results[0].detail -notlike '*does not match the lifecycle candidate*' -or
        @($report.results | Where-Object status -ne 'not-run').Count -ne 1 -or $report.actualScreenReaderRun -or $report.visualReviewPassed) {
        throw 'Wrong installed target must not drive UI or claim attended evidence.'
    }
    Write-Output 'Passed offline: candidate inventory, workspace changes, uninstall confirmation, wrong-target and wrong-app refusal. No deployment or UI.'
} finally {
    Remove-Item -LiteralPath $root -Recurse
}
exit 0

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'installer-support.ps1')
$root = [IO.Directory]::CreateTempSubdirectory('changeproof-installer-test-')
$archive = Join-Path $root.FullName 'fixture.zip'
$pin = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes('fixture desktop')))
$workflow = $env:WINAPP_UI_WORKFLOW_ID

function Write-Part($Zip, [string]$Name, [string]$Content) {
    $stream = $Zip.CreateEntry($Name).Open()
    try { $stream.Write([Text.Encoding]::UTF8.GetBytes($Content)) } finally { $stream.Dispose() }
}
function New-Fixture([string]$Minimum = '10.0.22000.0', [string]$Architecture = 'x64', [string]$Extra) {
    if (Test-Path -LiteralPath $archive) { Remove-Item -LiteralPath $archive }
    $zip = [IO.Compression.ZipFile]::Open($archive, [IO.Compression.ZipArchiveMode]::Create)
    try {
        Write-Part $zip 'AppxManifest.xml' @"
<Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10">
  <Identity Name="ChangeProof.Desktop" Publisher="CN=ChangeProof" Version="0.1.0.1" ProcessorArchitecture="$Architecture"/>
  <Dependencies><TargetDeviceFamily Name="Windows.Desktop" MinVersion="$Minimum"/></Dependencies>
</Package>
"@
        Write-Part $zip 'ChangeProof.Desktop.dll' 'fixture desktop'
        Write-Part $zip 'ChangeProof.Desktop.exe' 'fixture executable'
        if ($Extra) { Write-Part $zip $Extra 'extra entry' }
    } finally { $zip.Dispose() }
}
function Assert-Rejected([string]$Reason, [scriptblock]$Action) {
    try { & $Action | Out-Null }
    catch {
        if (-not $_.Exception.Message.Contains($Reason)) { throw }
        return
    }
    throw "Expected rejection: $Reason"
}

# The lifecycle entry points are exercised on refusal paths only, never on the host's package inventory.
function winapp { throw 'Unexpected UI request.' }
function Add-AppxPackage { throw 'Unexpected install.' }
function Remove-AppxPackage { throw 'Unexpected uninstall.' }
function Get-AppxPackage { $fixturePackage }
function Get-Process { $fixtureProcesses }
function Read-Host {
    if ($ownedAppPid -ne 0) { throw 'Harness retained process ownership during handoff.' }
    $reply
}
try {
    New-Fixture -Minimum '10.0.17763.0'
    Read-PackageContents $archive -Prior | Out-Null
    Assert-Rejected 'build 22000' { Read-PackageContents $archive }
    New-Fixture -Architecture 'arm64'
    Assert-Rejected 'architecture' { Read-PackageContents $archive }
    New-Fixture -Extra 'changeproof.desktop.DLL'
    Assert-Rejected 'one nonempty' { Read-PackageContents $archive }
    foreach ($extra in 'ChangeProof.Companion.json', 'ChangeProof.ModelHost.dll', 'nested/ChangeProof.Execution.Host.exe') {
        New-Fixture -Extra $extra
        Assert-Rejected 'ordinary preview' { Read-PackageContents $archive }
    }
    New-Fixture
    Assert-Rejected 'Desktop assembly' { Read-PackageContents $archive -DesktopSha256 ('0' * 64) }
    $contents = Read-PackageContents $archive -DesktopSha256 $pin
    if ($contents.desktopSha256 -cne $pin -or $contents.version -cne '0.1.0.1') { throw 'Missing package evidence.' }
    $hash = (Get-FileHash -LiteralPath $archive).Hash
    Assert-FilePin $archive $hash
    [IO.File]::AppendAllText($archive, 'different')
    Assert-Rejected 'hash mismatch' { Assert-FilePin $archive $hash }
    $fixturePackage = [pscustomobject]@{
        Name = 'ChangeProof.Desktop'; Publisher = 'CN=ChangeProof'; Architecture = 'X64'; Version = '0.1.0.1'
        PackageFullName = 'fixture'; PackageFamilyName = 'fixture-family'; InstallLocation = $root.FullName
        IsDevelopmentMode = $false
    }
    $dll = Join-Path $root.FullName 'ChangeProof.Desktop.dll'
    $image = Join-Path $root.FullName 'ChangeProof.Desktop.exe'
    [IO.File]::WriteAllText($dll, 'fixture desktop')
    [IO.File]::WriteAllText($image, 'fixture executable')
    $fixtureProcesses = @([pscustomobject]@{ Path = Join-Path $root.FullName 'other\ChangeProof.Desktop.exe' })
    Assert-AppClosed $image
    $fixtureProcesses += [pscustomobject]@{ Path = $image.ToUpperInvariant() }
    Assert-Rejected 'still running' { Assert-AppClosed $image }
    $fixtureProcesses = @()
    Assert-AppClosed $image
    Get-InstalledPreview $contents 'fixture' | Out-Null
    Assert-Rejected 'identity/version' { Get-InstalledPreview $contents 'other' }
    $fixturePackage.IsDevelopmentMode = $true
    Assert-Rejected 'identity/version' { Get-InstalledPreview $contents 'fixture' }
    $fixturePackage.IsDevelopmentMode = $false
    [IO.File]::WriteAllText($dll, 'different')
    Assert-Rejected 'hash mismatch' { Get-InstalledPreview $contents 'fixture' }

    $workspace = $root.CreateSubdirectory('workspace').FullName
    $locked = Join-Path $workspace 'locked.txt'
    Set-Content -LiteralPath $locked 'original'
    Set-Content -LiteralPath (Join-Path $workspace 'observable.txt') 'changed'
    $before = [ordered]@{ workspace = Get-CollectorWorkspaceHashes $workspace }
    Assert-Workspaces $root.FullName $before
    Set-Content -LiteralPath $locked 'different'
    Assert-Rejected 'workspace changed' { Assert-Workspaces $root.FullName $before }
    Set-Content -LiteralPath (Join-Path $workspace 'extra.txt') 'extra'
    Assert-Rejected 'workspace contents' { Assert-Workspaces $root.FullName $before }
    Remove-Item -LiteralPath $locked
    Assert-Rejected 'workspace contents' { Assert-Workspaces $root.FullName $before }
    $reply = 'PASS'
    $ownedAppPid = 42
    $owner = [ref]$ownedAppPid
    Assert-Rejected 'Uninstall not confirmed' { Confirm-AttendedUninstall $owner $contents 6>$null }
    if ($ownedAppPid -ne 0) { throw 'Refused handoff must not leave a process to stop.' }
    $reply = 'UNINSTALL'
    $ownedAppPid = 42
    Confirm-AttendedUninstall $owner $contents 6>$null
    if ($ownedAppPid -ne 0) { throw 'Removal consent must not authorize process termination.' }

    $checks = @{
        PriorPackage = $archive; CandidatePackage = $archive; PriorSha256 = $hash; CandidateSha256 = $hash
        SignerThumbprint = '0' * 40; ExpectedComputerName = '<not-a-guest>'; TargetProvenance = 'fixture'
        PreflightOnly = $true
    }
    foreach ($mode in 'Rehearsal', 'AttendedPreview') {
        $output = Join-Path $root.FullName $mode
        if ($mode -eq 'AttendedPreview') { $checks.AttendedPreview = $true }
        & (Join-Path $PSScriptRoot 'installer-lifecycle.ps1') @checks -ArtifactDirectory $output
        $report = Get-Content -Raw -LiteralPath (Join-Path $output 'lifecycle-results.json') | ConvertFrom-Json
        $reason = if ($mode -eq 'Rehearsal') { 'Expected target name' } else { 'requires both source revisions' }
        if ($LASTEXITCODE -ne 1 -or $report.results.Count -ne 1 -or -not $report.results[0].detail.Contains($reason) -or
            $report.runKind -cne $mode -or $report.candidate -or $report.attendedCheckpoint -ne 'NOT RUN' -or
            $env:WINAPP_UI_WORKFLOW_ID -cne $workflow) { throw "Unexpected $mode refusal or UI workflow change." }
    }
    $output = Join-Path $root.FullName 'wrong-app'
    & (Join-Path $PSScriptRoot 'accessibility-ui-tests.ps1') -AppPid 0 -ArtifactDirectory $output `
        -InstalledPackageFullName 'other' -CandidateSha256 $hash -CandidateSourceSha ('a' * 40) -CandidateDesktopSha256 $pin
    $report = Get-Content -Raw -LiteralPath (Join-Path $output 'accessibility-results.json') | ConvertFrom-Json
    if ($LASTEXITCODE -ne 1 -or $report.results[0].detail -notlike '*does not match the lifecycle candidate*' -or
        @($report.results | Where-Object status -eq 'not-run').Count -ne 4 -or $report.actualScreenReaderRun -or
        $report.visualReviewPassed -or $env:WINAPP_UI_WORKFLOW_ID -cne $workflow) {
        throw 'Wrong installed target must not drive UI or claim attended evidence.'
    }
    Write-Output 'Passed offline: preview inventory, pins, installed identity, app closure, workspace, removal consent and preflight/UI refusals. No deployment or UI.'
} finally {
    $root.Delete($true)
}
exit 0

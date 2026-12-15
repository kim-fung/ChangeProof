param(
    [Parameter(Mandatory)][string]$PriorPackage,
    [Parameter(Mandatory)][string]$CandidatePackage,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string]$PriorSha256,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string]$CandidateSha256,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{40}$')][string]$SignerThumbprint,
    [Parameter(Mandatory)][string]$ExpectedComputerName,
    [Parameter(Mandatory)][string]$TargetProvenance,
    [Parameter(Mandatory)][string]$ArtifactDirectory,
    [switch]$DisposableTargetAcknowledged,
    [switch]$PreflightOnly,
    [switch]$AttendedPreview,
    [ValidatePattern('^[a-fA-F0-9]{40}$')][string]$PriorSourceSha,
    [ValidatePattern('^[a-fA-F0-9]{40}$')][string]$CandidateSourceSha,
    [ValidatePattern('^[a-fA-F0-9]{64}$')][string]$CandidateDesktopSha256
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
. (Join-Path $PSScriptRoot 'export-support.ps1')
. (Join-Path $PSScriptRoot 'installer-support.ps1')
$results = [Collections.Generic.List[object]]::new()
$ownedAppPid = 0
$ownedImage = $null
$ownedStart = $null
$prior = $candidate = $installed = $null
$beforeHash = $afterHash = $proxyReport = $null
$workspaces = [ordered]@{}
$attendedCheckpoint = 'NOT RUN'
$uiActive = $false
$ArtifactDirectory = [IO.Path]::GetFullPath($ArtifactDirectory)
if (Test-Path -LiteralPath $ArtifactDirectory) { throw 'Use a fresh artifact directory.' }
New-Item -ItemType Directory -Path $ArtifactDirectory | Out-Null
$previousWorkflow = $env:WINAPP_UI_WORKFLOW_ID
$env:WINAPP_UI_WORKFLOW_ID = [guid]::NewGuid().ToString('N')

function Checked([string[]]$Arguments) {
    $output = @(& winapp @Arguments)
    if ($LASTEXITCODE -ne 0) { throw "winapp failed: $($Arguments -join ' ')`n$($output -join "`n")" }
    $output
}
function UI([string[]]$Arguments) {
    $script:uiActive = $true
    Checked (@('ui') + $Arguments + @('-a', "$script:ownedAppPid"))
}
function Release-Workflow {
    if ($script:uiActive) {
        Checked @('ui', 'yield') | Out-Null
        $script:uiActive = $false
    }
}
function Read-Package([string]$Path, [string]$Hash, [string]$SourceSha, [switch]$Previous) {
    Assert-FilePin $Path $Hash
    $signature = Get-AuthenticodeSignature -LiteralPath $Path
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -ine $SignerThumbprint) {
        throw "Package must already have a valid, explicitly pinned trusted signature ($($signature.Status)). This script never imports certificates."
    }
    $pin = if (-not $Previous) { $CandidateDesktopSha256 }
    $contents = Read-PackageContents $Path -Prior:$Previous -DesktopSha256 $pin
    $contents.sha256 = $Hash
    $contents.signer = $signature.SignerCertificate.Thumbprint
    $contents.sourceShaFromBuildRecord = $SourceSha
    $contents
}
function Install-PinnedPackage([string]$Path, $Expected) {
    Assert-FilePin $Path $Expected.sha256
    Add-AppxPackage -Path $Path -ErrorAction Stop
    $package = Get-InstalledPreview $Expected
    $Expected.packageFullName = $package.PackageFullName
    $Expected.family = $package.PackageFamilyName
    $package
}
function Assert-Workspaces {
    foreach ($entry in $workspaces.GetEnumerator()) {
        $current = Get-CollectorWorkspaceHashes (Join-Path $ArtifactDirectory $entry.Key)
        if (($entry.Value -join ':') -cne ($current -join ':')) { throw 'External collector workspace changed.' }
    }
    function Assert-AppClosed([string]$Image) {
        if (@(Get-Process -ErrorAction Stop | Where-Object Path -IEQ $Image).Count) {
            throw 'An instance of this installed app is still running.'
        }
    }
}
function Check([string]$Name, [scriptblock]$Action) {
    & $Action | Out-Null
    $results.Add(@{ name = $Name; status = 'verified' })
}
function Stop-OwnedApp {
    if ($script:ownedAppPid -gt 0) {
        $process = Get-Process -Id $script:ownedAppPid -ErrorAction SilentlyContinue
        if ($process) {
            if ($process.Path -ine $script:ownedImage -or $process.StartTime -ne $script:ownedStart) {
                throw 'The recorded PID no longer identifies this test app.'
            }
            Stop-Process -Id $script:ownedAppPid -ErrorAction Stop
            if (-not $process.WaitForExit(10000)) { throw 'The test app did not stop.' }
        }
        $script:ownedAppPid = 0
    }
}
function Start-InstalledApp($Package) {
    $script:ownedImage = Join-Path $Package.InstallLocation 'ChangeProof.Desktop.exe'
    Assert-AppClosed $script:ownedImage
    Start-Process "shell:AppsFolder\$($Package.PackageFamilyName)!App"
    for ($i = 0; $i -lt 40; $i++) {
        Start-Sleep -Milliseconds 250
        $processes = @(Get-Process -ErrorAction Stop | Where-Object Path -IEQ $script:ownedImage)
        if ($processes.Count -eq 1) {
            $script:ownedStart = $processes[0].StartTime
            $script:ownedAppPid = $processes[0].Id
            break
        }
    }
    if ($script:ownedAppPid -le 0) { throw 'Installed AUMID activation did not yield one matching process.' }
    UI @('wait-for', 'StartSession', '-t', '10000')
}
function Save-Receipt([string]$Path) {
    $main = @(UI @('list-windows', '--json') | ConvertFrom-Json) |
        Where-Object title -eq 'ChangeProof' | Select-Object -First 1
    if (-not $main) { throw 'No installed application window.' }
    UI @('invoke', 'ExportJson') | Out-Null
    UI @('wait-for', 'ExportPreview', '-t', '3000') | Out-Null
    UI @('invoke', 'PrimaryButton') | Out-Null
    $picker = $null
    for ($i = 0; $i -lt 30 -and -not $picker; $i++) {
        Start-Sleep -Milliseconds 300
        $picker = @(Checked @('ui', 'list-windows', '--json') | ConvertFrom-Json) |
            Where-Object { $_.title -eq 'Save As' -and [string]$_.ownerHwnd -eq [string]$main.hwnd } |
            Select-Object -First 1
    }
    if (-not $picker) { throw 'Owned privacy-reviewed export picker did not appear.' }
    Checked @('ui', 'set-value', 'FileNameControlHost', $Path, '-w', "$($picker.hwnd)") | Out-Null
    Checked @('ui', 'invoke', 'Save', '-w', "$($picker.hwnd)") | Out-Null
    Read-CompletedReceiptExport $Path | Out-Null
}
try {
    if ($AttendedPreview -and (-not $PriorSourceSha -or -not $CandidateSourceSha -or -not $CandidateDesktopSha256)) {
        throw 'Attended preview requires both source revisions and the independent candidate desktop assembly pin.'
    }
    if (-not $AttendedPreview -and ($PriorSourceSha -or $CandidateSourceSha -or $CandidateDesktopSha256)) {
        throw 'Use -AttendedPreview with source and assembly pins; rehearsal does not pause before removal.'
    }
    Check 'Declared target matches Windows 11 x64 workstation' {
        if ($env:COMPUTERNAME -ine $ExpectedComputerName -or [string]::IsNullOrWhiteSpace($TargetProvenance)) {
            throw 'Expected target name and independently recorded disposable-image provenance are required.'
        }
        $os = Get-CimInstance Win32_OperatingSystem
        if ([int]$os.BuildNumber -lt 22000 -or $os.ProductType -ne 1 -or
            [Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64') {
            throw 'This run requires a Windows 11 x64 client target.'
        }
        Assert-PreviewUser
    }
    Check 'Pinned package identities and trusted signatures; strictly increasing version' {
        $script:PriorPackage = [IO.Path]::GetFullPath($PriorPackage)
        $script:CandidatePackage = [IO.Path]::GetFullPath($CandidatePackage)
        $script:prior = Read-Package $PriorPackage $PriorSha256 $PriorSourceSha -Previous
        $script:candidate = Read-Package $CandidatePackage $CandidateSha256 $CandidateSourceSha
        if ([version]$script:candidate.version -le [version]$script:prior.version) { throw 'Candidate version must be higher than the prior compatible version.' }
    }
    Check 'No existing ChangeProof package or logical history store on target' {
        if (@(Get-AppxPackage -Name 'ChangeProof.Desktop*' -ErrorAction Stop).Count -or
            (Test-Path -LiteralPath (Join-Path $env:LOCALAPPDATA 'ChangeProof'))) {
            throw 'Target is not clean for this lifecycle test. Do not remove existing user packages/history to make it pass.'
        }
        $residualData = @(Get-ChildItem -LiteralPath (Join-Path $env:LOCALAPPDATA 'Packages') -Directory -Filter 'ChangeProof.Desktop*')
        if ($residualData.Count) { throw 'Residual ChangeProof package data requires a new clean target, not cleanup of unknown data.' }
    }
    if (-not $PreflightOnly) {
        if (-not $DisposableTargetAcknowledged) { throw 'Install/uninstall requires explicit disposable-target acknowledgement and prior guest-only trust approval.' }
        if ($AttendedPreview -and (-not [Environment]::UserInteractive -or [Console]::IsInputRedirected)) {
            throw 'Attended preview requires an interactive console before installation.'
        }
        Get-Command winapp -ErrorAction Stop | Out-Null
        Check 'Prior package installs and first AUMID activation exposes real UI' {
            $script:installed = Install-PinnedPackage $PriorPackage $script:prior
            Start-InstalledApp $script:installed
        }
        Check 'Prior app creates and exports an actual deterministic receipt' {
            Release-Workflow
            $script:seedDirectory = Join-Path $ArtifactDirectory 'prior-session'
            & (Join-Path $PSScriptRoot 'collector-ui-tests.ps1') -AppPid $script:ownedAppPid -ArtifactDirectory $script:seedDirectory
            if ($LASTEXITCODE -ne 0) { throw 'Prior app receipt/export acceptance failed.' }
            $script:beforeExport = Join-Path $script:seedDirectory 'incomplete-coverage-receipt.json'
            $script:before = Read-CompletedReceiptExport $script:beforeExport
            if ($script:before.id -cnotmatch '^[a-f0-9]{32}$') { throw 'Actual prior receipt has no valid session ID.' }
            $script:beforeHash = (Get-FileHash -LiteralPath $script:beforeExport).Hash
            $workspaces['prior-session\workspace'] = Get-CollectorWorkspaceHashes (Join-Path $script:seedDirectory 'workspace')
            if ([IO.File]::ReadAllText((Join-Path $script:seedDirectory 'workspace\observable.txt')).Trim() -cne 'changed') {
                throw 'The prior fixture did not create the expected file.'
            }
        }
        Check 'In-place candidate upgrade preserves package family' {
            Stop-OwnedApp
            Assert-AppClosed $script:ownedImage
            Get-InstalledPreview $prior $prior.packageFullName | Out-Null
            $script:installed = Install-PinnedPackage $CandidatePackage $candidate
            if ($script:installed.PackageFamilyName -cne $prior.family) { throw 'Upgrade changed package family.' }
            Start-InstalledApp $script:installed
        }
        Check 'Upgraded UI finds prior history and exports byte-identical receipt' {
            UI @('invoke', 'HistoryNav') | Out-Null
            UI @('set-value', 'HistorySearch', $script:before.id) | Out-Null
            UI @('invoke', 'RefreshHistory') | Out-Null
            $tree = UI @('inspect', 'SessionHistory', '--json') | ConvertFrom-Json
            function Nodes($items) { foreach ($item in $items) { $item; Nodes $item.children } }
            $rows = @(Nodes @($tree.windows | ForEach-Object elements) |
                Where-Object { $_.type -eq 'ListItem' -and $_.name -like "*$($script:before.id)*" })
            if ($rows.Count -ne 1) { throw 'Prior receipt is not uniquely selectable in upgraded history.' }
            UI @('invoke', $rows[0].selector, '--action', 'select') | Out-Null
            UI @('wait-for', 'ReceiptHeading', '--value', $script:before.id, '--contains', '-t', '5000') | Out-Null
            $afterExport = Join-Path $ArtifactDirectory 'upgraded-preserved-receipt.json'
            Save-Receipt $afterExport
            $script:afterHash = (Get-FileHash -LiteralPath $afterExport).Hash
            Assert-FilePin $script:beforeExport $script:beforeHash
            if ($script:afterHash -cne $script:beforeHash) {
                throw 'Exported prior receipt changed across the package upgrade.'
            }
            Assert-Workspaces
        }
        Release-Workflow
        if ($AttendedPreview) {
            Get-InstalledPreview $candidate $candidate.packageFullName | Out-Null
            $proxyDirectory = Join-Path $ArtifactDirectory 'installed-accessibility'
            $proxyReport = 'installed-accessibility\accessibility-results.json'
            & (Join-Path $PSScriptRoot 'accessibility-ui-tests.ps1') -AppPid $ownedAppPid -ArtifactDirectory $proxyDirectory `
                -InstalledPackageFullName $candidate.packageFullName -CandidateSha256 $candidate.sha256 `
                -CandidateSourceSha $CandidateSourceSha -CandidateDesktopSha256 $candidate.desktopSha256 -AttemptKeyboard
            if ($LASTEXITCODE -ne 0) { throw 'Installed accessibility proxies failed. Preserve the guest for inspection.' }
            foreach ($theme in 'light', 'dark') {
                $key = "installed-accessibility\$theme\workspace"
                $workspaces[$key] = Get-CollectorWorkspaceHashes (Join-Path $ArtifactDirectory $key)
            }
            $attendedCheckpoint = 'Removal not confirmed'
            Confirm-AttendedUninstall ([ref]$ownedAppPid) $candidate
            $attendedCheckpoint = 'Removal confirmed; no accessibility verdict'
        }
        Check 'Uninstall removes package while leaving external workspace untouched' {
            if (-not $AttendedPreview) { Stop-OwnedApp }
            Assert-Workspaces
            Assert-FilePin $CandidatePackage $candidate.sha256
            $current = Get-InstalledPreview $candidate $candidate.packageFullName
            if ($current.PackageFamilyName -cne $prior.family) { throw 'Candidate family changed; refusing removal.' }
            Assert-AppClosed $script:ownedImage
            Remove-AppxPackage -Package $current.PackageFullName -ErrorAction Stop
            if (@(Get-AppxPackage -Name 'ChangeProof.Desktop' -ErrorAction Stop).Count) { throw 'Package remains installed.' }
            Assert-Workspaces
        }
    }
} catch {
    $results.Add(@{ name = 'Lifecycle qualification'; status = 'failed'; detail = "$_" })
} finally {
    try { Stop-OwnedApp }
    catch { $results.Add(@{ name = 'Close task-owned test app'; status = 'failed'; detail = "$_" }) }
    try { Release-Workflow }
    catch { $results.Add(@{ name = 'Release UI workflow'; status = 'failed'; detail = "$_" }) }
    $env:WINAPP_UI_WORKFLOW_ID = $previousWorkflow
    [ordered]@{
        runKind = if ($AttendedPreview) { 'AttendedPreview' } else { 'Rehearsal' }
        prior = $prior; candidate = $candidate
        osVersion = [Environment]::OSVersion.Version.ToString()
        architecture = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
        priorReceiptSha256 = $beforeHash; upgradedReceiptSha256 = $afterHash
        workspaceHashes = $workspaces; accessibilityProxyReport = $proxyReport; attendedCheckpoint = $attendedCheckpoint
        target = $env:COMPUTERNAME; targetProvenance = $TargetProvenance
        targetCleanliness = 'Operator-supplied image provenance plus explicit no-existing-package/data checks; not inferred from a development-host smoke.'
        preflightOnly = [bool]$PreflightOnly
        signingClass = 'Pinned artifact signer; trust must be approved and provisioned separately on this disposable target.'
        results = @($results.ToArray())
    } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $ArtifactDirectory 'lifecycle-results.json')
}
if (@($results | Where-Object status -eq 'failed').Count) { exit 1 }
exit 0

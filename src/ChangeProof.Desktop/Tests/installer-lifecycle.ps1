param(
    [Parameter(Mandatory)][ValidateSet('Rehearsal', 'Integrated')][string]$RunKind,
    [Parameter(Mandatory)][string]$PriorPackage,
    [Parameter(Mandatory)][string]$CandidatePackage,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string]$PriorSha256,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{64}$')][string]$CandidateSha256,
    [Parameter(Mandatory)][ValidatePattern('^[a-fA-F0-9]{40}$')][string]$SignerThumbprint,
    [ValidatePattern('^[a-fA-F0-9]{40}$')][string]$PriorSourceSha,
    [ValidatePattern('^[a-fA-F0-9]{40}$')][string]$CandidateSourceSha,
    [ValidatePattern('^[a-fA-F0-9]{64}$')][string]$CandidateDesktopSha256,
    [Parameter(Mandatory)][string]$ExpectedComputerName,
    [Parameter(Mandatory)][string]$TargetProvenance,
    [Parameter(Mandatory)][string]$ArtifactDirectory,
    [switch]$DisposableTargetAcknowledged,
    [switch]$PreflightOnly
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
. (Join-Path $PSScriptRoot 'export-support.ps1')
. (Join-Path $PSScriptRoot 'installer-support.ps1')
$results = [Collections.Generic.List[object]]::new()
$ownedAppPid = 0
$ownedImage = $null
$prior = $candidate = $installed = $null
$beforeHash = $afterHash = $null
$attendedCheckpoint = 'NOT RUN'
$proxyReport = $null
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
function Read-Package([string]$Path, [string]$Hash, [string]$Profile, [string]$SourceSha) {
    $actual = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
    if ($actual -ine $Hash) { throw "$Profile package hash mismatch." }
    $signature = Get-AuthenticodeSignature -LiteralPath $path
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -ine $SignerThumbprint) {
        throw "$Profile package must already have a valid, explicitly pinned trusted signature ($($signature.Status)). This script never imports certificates."
    }
    $contents = Read-PackageContents $Path $Profile $CandidateDesktopSha256
    $contents.sha256 = $actual
    $contents.signer = $signature.SignerCertificate.Thumbprint
    $contents.sourceShaFromBuildRecord = $SourceSha
    $contents
}
function Install-PinnedPackage([string]$Path, $Expected) {
    if ((Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash -cne $Expected.sha256) {
        throw 'Package bytes changed after preflight.'
    }
    Add-AppxPackage -Path $Path -ErrorAction Stop
    $package = Get-AppxPackage -Name 'ChangeProof.Desktop' -ErrorAction Stop
    if (@($package).Count -ne 1 -or $package.Version -ne $Expected.version -or
        $package.Publisher -cne $Expected.publisher -or $package.Architecture -ine 'X64') {
        throw 'Installed package identity/version mismatch.'
    }
    $package
}
function Check([string]$Name, [scriptblock]$Action) {
    & $Action | Out-Null
    $results.Add(@{ name = $Name; status = 'verified' })
}
function Stop-OwnedApp {
    if ($script:ownedAppPid -gt 0) {
        $process = Get-Process -Id $script:ownedAppPid -ErrorAction SilentlyContinue
        if ($process) {
            if ($process.Path -ine $script:ownedImage) { throw 'The recorded PID no longer identifies this test app.' }
            Stop-Process -Id $script:ownedAppPid -ErrorAction Stop
            if (-not $process.WaitForExit(10000)) { throw 'The test app did not stop.' }
        }
        $script:ownedAppPid = 0
    }
}
function Start-InstalledApp($Package) {
    $script:ownedImage = Join-Path $Package.InstallLocation 'ChangeProof.Desktop.exe'
    $existing = @(Get-Process -ErrorAction Stop | Where-Object Path -IEQ $script:ownedImage)
    if ($existing.Count) { throw 'An instance of this installed app is already running.' }
    Start-Process "shell:AppsFolder\$($Package.PackageFamilyName)!App"
    for ($i = 0; $i -lt 40; $i++) {
        Start-Sleep -Milliseconds 250
        $processes = @(Get-Process -ErrorAction Stop | Where-Object Path -IEQ $script:ownedImage)
        if ($processes.Count -eq 1) { $script:ownedAppPid = $processes[0].Id; break }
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
    Check 'Declared target matches Windows 11 x64 workstation' {
        if ($env:COMPUTERNAME -ine $ExpectedComputerName -or [string]::IsNullOrWhiteSpace($TargetProvenance)) {
            throw 'Expected target name and independently recorded disposable-image provenance are required.'
        }
        $os = Get-CimInstance Win32_OperatingSystem
        if ([int]$os.BuildNumber -lt 22000 -or $os.ProductType -ne 1 -or
            [Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64') {
            throw 'This run requires a Windows 11 x64 client target.'
        }
    }
    Check 'Pinned package identities and trusted signatures; strictly increasing version' {
        if ($RunKind -eq 'Integrated' -and (-not $PriorSourceSha -or -not $CandidateSourceSha -or -not $CandidateDesktopSha256)) {
            throw 'Integrated qualification requires both full source revisions and the independent candidate desktop assembly pin.'
        }
        $script:PriorPackage = [IO.Path]::GetFullPath($PriorPackage)
        $script:CandidatePackage = [IO.Path]::GetFullPath($CandidatePackage)
        $script:prior = Read-Package $PriorPackage $PriorSha256 'Prior' $PriorSourceSha
        $script:candidate = Read-Package $CandidatePackage $CandidateSha256 $RunKind $CandidateSourceSha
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
        if ([Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
                [Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run as the non-elevated test user.' }
        if ($RunKind -eq 'Integrated' -and (-not [Environment]::UserInteractive -or [Console]::IsInputRedirected)) {
            throw 'Integrated qualification requires an attended console before installation.'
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
            $script:before = Get-Content -LiteralPath $script:beforeExport -Raw | ConvertFrom-Json
            if (-not $script:before.id) { throw 'Actual prior receipt has no session ID.' }
            $script:beforeHash = (Get-FileHash -LiteralPath $script:beforeExport).Hash
            $script:workspace = Join-Path $script:seedDirectory 'workspace'
            if ([IO.File]::ReadAllText((Join-Path $script:workspace 'observable.txt')).Trim() -cne 'changed') {
                throw 'The prior fixture did not create the expected file.'
            }
            $script:workspaceHashes = Get-CollectorWorkspaceHashes $script:workspace
        }
        Check 'In-place candidate upgrade preserves package family' {
            $script:family = $script:installed.PackageFamilyName
            Stop-OwnedApp
            $script:installed = Install-PinnedPackage $CandidatePackage $script:candidate
            if ($script:installed.PackageFamilyName -cne $script:family) { throw 'Upgrade changed package family.' }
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
            if ($script:afterHash -cne $script:beforeHash) {
                throw 'Exported prior receipt changed across the package upgrade.'
            }
        }
        if ($RunKind -eq 'Integrated') {
            Release-Workflow
            $proxyDirectory = Join-Path $ArtifactDirectory 'installed-accessibility'
            & (Join-Path $PSScriptRoot 'accessibility-ui-tests.ps1') -AppPid $ownedAppPid -ArtifactDirectory $proxyDirectory `
                -InstalledPackageFullName $installed.PackageFullName -CandidateSha256 $candidate.sha256 `
                -CandidateSourceSha $CandidateSourceSha -CandidateDesktopSha256 $candidate.desktopSha256 -AttemptKeyboard
            $proxyReport = 'installed-accessibility\accessibility-results.json'
            if ($LASTEXITCODE -ne 0) {
                $results.Add(@{ name = 'Installed accessibility proxies'; status = 'failed'; detail = 'See installed-accessibility results.' })
            }
            # After handoff, even an interrupted prompt must not kill an operator's live session.
            $ownedAppPid = 0
            Write-Host "Upgraded $($installed.PackageFullName) is installed. Record attended results separately for SHA-256 $($candidate.sha256)."
            $attendedCheckpoint = 'Uninstall not confirmed'
            Confirm-AttendedUninstall
            $attendedCheckpoint = 'Uninstall confirmed; attended evidence must be assessed separately'
        }
        Check 'Uninstall removes package while leaving external workspace untouched' {
            Stop-OwnedApp
            $current = Get-AppxPackage -Name 'ChangeProof.Desktop' -ErrorAction Stop
            if (@($current).Count -ne 1 -or $current.PackageFullName -cne $script:installed.PackageFullName -or
                @(Get-Process -ErrorAction Stop | Where-Object Path -IEQ $script:ownedImage).Count) {
                throw 'Candidate changed or is still running; refusing removal.'
            }
            Remove-AppxPackage -Package $script:installed.PackageFullName -ErrorAction Stop
            if (@(Get-AppxPackage -Name 'ChangeProof.Desktop' -ErrorAction Stop).Count) { throw 'Package remains installed.' }
            if (Compare-Object $script:workspaceHashes (Get-CollectorWorkspaceHashes $script:workspace) -SyncWindow 0) {
                throw 'Uninstall altered the external test workspace.'
            }
        }
    }
} catch {
    $results.Add(@{ name = 'Lifecycle qualification'; status = 'failed'; detail = "$_" })
} finally {
    try { Stop-OwnedApp; Release-Workflow }
    catch { $results.Add(@{ name = 'Close task-owned test app'; status = 'failed'; detail = "$_" }) }
    $env:WINAPP_UI_WORKFLOW_ID = $previousWorkflow
    [ordered]@{
        runKind = $RunKind; prior = $prior; candidate = $candidate
        osVersion = [Environment]::OSVersion.Version.ToString()
        architecture = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
        priorReceiptSha256 = $beforeHash; upgradedReceiptSha256 = $afterHash
        accessibilityProxyReport = $proxyReport; attendedCheckpoint = $attendedCheckpoint
        target = $env:COMPUTERNAME; targetProvenance = $TargetProvenance
        targetCleanliness = 'Operator-supplied image provenance plus explicit no-existing-package/data checks; not inferred from a development-host smoke.'
        preflightOnly = [bool]$PreflightOnly
        signingClass = 'Pinned artifact signer; trust must be approved and provisioned separately on this disposable target.'
        results = @($results.ToArray())
    } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $ArtifactDirectory 'lifecycle-results.json')
}
if (@($results | Where-Object status -eq 'failed').Count) { exit 1 }
exit 0

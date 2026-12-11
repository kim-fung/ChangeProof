param(
    [Parameter(Mandatory)][string]$PriorPackage,
    [Parameter(Mandatory)][string]$CandidatePackage,
    [Parameter(Mandatory)][string]$PriorSha256,
    [Parameter(Mandatory)][string]$CandidateSha256,
    [Parameter(Mandatory)][string]$SignerThumbprint,
    [Parameter(Mandatory)][string]$ExpectedComputerName,
    [Parameter(Mandatory)][string]$TargetProvenance,
    [Parameter(Mandatory)][string]$ArtifactDirectory,
    [switch]$DisposableTargetAcknowledged,
    [switch]$PreflightOnly
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
. (Join-Path $PSScriptRoot 'export-support.ps1')
$results = [Collections.Generic.List[object]]::new()
$ownedAppPid = 0
$ownedImage = $null
$previousWorkflow = $env:WINAPP_UI_WORKFLOW_ID
$env:WINAPP_UI_WORKFLOW_ID = [guid]::NewGuid().ToString('N')
$ArtifactDirectory = [IO.Path]::GetFullPath($ArtifactDirectory)
if (Test-Path -LiteralPath $ArtifactDirectory) { throw 'Use a fresh artifact directory.' }
New-Item -ItemType Directory -Path $ArtifactDirectory | Out-Null

function Checked([string[]]$Arguments) {
    $output = @(& winapp @Arguments)
    if ($LASTEXITCODE -ne 0) { throw "winapp failed: $($Arguments -join ' ')`n$($output -join "`n")" }
    $output
}
function UI([string[]]$Arguments) { Checked (@('ui') + $Arguments + @('-a', "$script:ownedAppPid")) }
function Read-Package([string]$Path, [string]$Hash) {
    $path = [IO.Path]::GetFullPath($Path)
    if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash -ine $Hash) { throw "Package hash mismatch: $path" }
    $signature = Get-AuthenticodeSignature -LiteralPath $path
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Thumbprint -ine $SignerThumbprint) {
        throw "Package must already have a valid, explicitly pinned trusted signature: $path ($($signature.Status)). This script never imports certificates."
    }
    $zip = [IO.Compression.ZipFile]::OpenRead($path)
    try {
        $reader = [IO.StreamReader]::new($zip.GetEntry('AppxManifest.xml').Open())
        try { [xml]$manifest = $reader.ReadToEnd() } finally { $reader.Dispose() }
        if ($manifest.Package.Identity.Name -cne 'ChangeProof.Desktop' -or
            $manifest.Package.Identity.Publisher -cne 'CN=ChangeProof' -or
            $manifest.Package.Identity.ProcessorArchitecture -cne 'x64') {
            throw 'Unexpected package identity, publisher or architecture.'
        }
        [pscustomobject]@{
            path = $path; version = [version]$manifest.Package.Identity.Version
            identity = $manifest.Package.Identity.Name; publisher = $manifest.Package.Identity.Publisher
            sha256 = $Hash; signer = $signature.SignerCertificate.Thumbprint
        }
    } finally { $zip.Dispose() }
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
            $process.WaitForExit(10000) | Out-Null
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
        $script:prior = Read-Package $PriorPackage $PriorSha256
        $script:candidate = Read-Package $CandidatePackage $CandidateSha256
        if ($script:candidate.version -le $script:prior.version) { throw 'Candidate version must be higher than the prior compatible version.' }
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
        Check 'Prior package installs and first AUMID activation exposes real UI' {
            Add-AppxPackage -Path $script:prior.path -ErrorAction Stop
            $script:installed = Get-AppxPackage -Name 'ChangeProof.Desktop' -ErrorAction Stop
            if (@($script:installed).Count -ne 1 -or $script:installed.Version -ne $script:prior.version) { throw 'Prior installed identity/version mismatch.' }
            Start-InstalledApp $script:installed
        }
        Check 'Prior app creates and exports an actual deterministic receipt' {
            $script:seedDirectory = Join-Path $ArtifactDirectory 'prior-session'
            & (Join-Path $PSScriptRoot 'collector-ui-tests.ps1') -AppPid $script:ownedAppPid -ArtifactDirectory $script:seedDirectory
            if ($LASTEXITCODE -ne 0) { throw 'Prior app receipt/export acceptance failed.' }
            $script:beforeExport = Join-Path $script:seedDirectory 'incomplete-coverage-receipt.json'
            $script:before = Get-Content -LiteralPath $script:beforeExport -Raw | ConvertFrom-Json
            if (-not $script:before.id) { throw 'Actual prior receipt has no session ID.' }
        }
        Check 'In-place candidate upgrade preserves package family' {
            $script:family = $script:installed.PackageFamilyName
            Stop-OwnedApp
            Add-AppxPackage -Path $script:candidate.path -ErrorAction Stop
            $script:installed = Get-AppxPackage -Name 'ChangeProof.Desktop' -ErrorAction Stop
            if ($script:installed.PackageFamilyName -cne $script:family -or $script:installed.Version -ne $script:candidate.version) {
                throw 'Upgrade changed family or failed to install candidate version.'
            }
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
            if ((Get-FileHash -LiteralPath $afterExport).Hash -cne (Get-FileHash -LiteralPath $script:beforeExport).Hash) {
                throw 'Exported prior receipt changed across the package upgrade.'
            }
        }
        Check 'Uninstall removes package while leaving external workspace untouched' {
            Stop-OwnedApp
            Remove-AppxPackage -Package $script:installed.PackageFullName -ErrorAction Stop
            if (@(Get-AppxPackage -Name 'ChangeProof.Desktop' -ErrorAction Stop).Count) { throw 'Package remains installed.' }
            $workspaceFile = Join-Path $script:seedDirectory 'workspace\observable.txt'
            if (-not (Test-Path -LiteralPath $workspaceFile) -or
                [IO.File]::ReadAllText($workspaceFile).Trim() -cne 'changed') {
                throw 'Uninstall altered the external test workspace.'
            }
        }
    }
} catch {
    $results.Add(@{ name = 'Lifecycle qualification'; status = 'failed'; detail = "$_" })
} finally {
    try { Stop-OwnedApp; Checked @('ui', 'yield') | Out-Null }
    catch { $results.Add(@{ name = 'Close task-owned test app'; status = 'failed'; detail = "$_" }) }
    $env:WINAPP_UI_WORKFLOW_ID = $previousWorkflow
    [ordered]@{
        target = $env:COMPUTERNAME; targetProvenance = $TargetProvenance
        targetCleanliness = 'Operator-supplied image provenance plus explicit no-existing-package/data checks; not inferred from a development-host smoke.'
        preflightOnly = [bool]$PreflightOnly
        signingClass = 'Pinned artifact signer; trust must be approved and provisioned separately on this disposable target.'
        results = @($results.ToArray())
    } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $ArtifactDirectory 'lifecycle-results.json')
}
if (@($results | Where-Object status -eq 'failed').Count) { exit 1 }

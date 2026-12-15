[CmdletBinding(DefaultParameterSetName = 'Development')]
param(
    [Parameter(Mandatory)][int]$AppPid,
    [Parameter(Mandatory)][string]$ArtifactDirectory,
    [Parameter(Mandatory, ParameterSetName = 'Installed')][string]$InstalledPackageFullName,
    [Parameter(Mandatory, ParameterSetName = 'Installed')][ValidatePattern('^[a-fA-F0-9]{64}$')][string]$CandidateSha256,
    [Parameter(Mandatory, ParameterSetName = 'Installed')][ValidatePattern('^[a-fA-F0-9]{40}$')][string]$CandidateSourceSha,
    [Parameter(Mandatory, ParameterSetName = 'Installed')][ValidatePattern('^[a-fA-F0-9]{64}$')][string]$CandidateDesktopSha256,
    [switch]$AttemptKeyboard
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
. (Join-Path $PSScriptRoot 'installer-support.ps1')
$ArtifactDirectory = [IO.Path]::GetFullPath($ArtifactDirectory)
if (Test-Path -LiteralPath $ArtifactDirectory) { throw 'Use a fresh artifact directory.' }
New-Item -ItemType Directory -Path $ArtifactDirectory | Out-Null
$previousWorkflow = $env:WINAPP_UI_WORKFLOW_ID
$env:WINAPP_UI_WORKFLOW_ID = [guid]::NewGuid().ToString('N')
$results = [Collections.Generic.List[object]]::new()
$appearance = [Collections.Generic.List[object]]::new()
$originalTheme = $null
$privacyDialogOpen = $false
$target = 'local development registration, not a clean installed MSIX'
$uiActive = $false
function Checked([string[]]$Arguments) {
    $output = @(& winapp @Arguments 2>&1)
    if ($LASTEXITCODE -ne 0) { throw "winapp failed: $($Arguments -join ' ')`n$($output -join "`n")" }
    $output
}
function UI([string[]]$Arguments) {
    $script:uiActive = $true
    Checked (@('ui') + $Arguments + @('-a', "$AppPid"))
}
function Release-Workflow {
    if ($script:uiActive) {
        Checked @('ui', 'yield') | Out-Null
        $script:uiActive = $false
    }
}
function Property([string]$Id) { UI @('get-property', $Id, '--json') | ConvertFrom-Json }
function Check([string]$Name, [scriptblock]$Action) {
    & $Action | Out-Null
    $results.Add(@{ name = $Name; status = 'verified'; evidenceClass = 'UIA proxy, not attended assistive technology or visual review' })
}
function Theme([string]$Name) {
    UI @('invoke', 'SettingsItem') | Out-Null
    UI @('invoke', 'ThemeChoice', '--action', 'expand') | Out-Null
    $main = @(UI @('list-windows', '--json') | ConvertFrom-Json) |
        Where-Object title -eq 'ChangeProof' | Select-Object -First 1
    $popup = @(UI @('list-windows', '--json') | ConvertFrom-Json) |
        Where-Object { $_.title -eq 'PopupHost' -and [string]$_.ownerHwnd -eq [string]$main.hwnd } |
        Select-Object -First 1
    if (-not $popup) { throw 'Owned appearance popup is missing.' }
    Checked @('ui', 'invoke', $Name, '--type', 'ListItem', '--action', 'select', '-w', "$($popup.hwnd)") | Out-Null
    $value = UI @('get-value', 'ThemeChoice', '--json') | ConvertFrom-Json
    if ($value.text -cne $Name) { throw "Wrong app-scoped appearance selection: $($value.text)" }
}
try {
    if ($PSCmdlet.ParameterSetName -eq 'Installed') {
        $target = 'installed target not yet verified'
        $package = Get-AppxPackage -Name 'ChangeProof.Desktop' -ErrorAction Stop
        if (@($package).Count -ne 1 -or $package.PackageFullName -cne $InstalledPackageFullName -or
            $package.IsDevelopmentMode -or $package.Publisher -cne 'CN=ChangeProof' -or $package.Architecture -ine 'X64' -or
            (Get-Process -Id $AppPid -ErrorAction Stop).Path -ine (Join-Path $package.InstallLocation 'ChangeProof.Desktop.exe') -or
            (Get-FileHash -LiteralPath (Join-Path $package.InstallLocation 'ChangeProof.Desktop.dll')).Hash -ine $CandidateDesktopSha256) {
            throw 'PID or installed assembly does not match the lifecycle candidate.'
        }
        Assert-PreviewUser
        $target = 'installed candidate verified against lifecycle package and desktop assembly'
    }
    UI @('invoke', 'NewSessionNav') | Out-Null
    Check 'New-session app controls expose names and native roles' {
        foreach ($id in @('Workspace', 'BrowseWorkspace', 'AgentChoice', 'Executable', 'Arguments',
                'TaskDescription', 'UseCopilotAcp', 'ObservationOnly', 'AllowNetwork', 'AllowIsolatedGui',
                'AdvancedPermissions', 'StartSession', 'SessionStatus')) {
            $item = Property $id
            if ([string]::IsNullOrWhiteSpace($item.properties.Name) -or
                [string]::IsNullOrWhiteSpace($item.properties.ControlType)) { throw "Missing accessible name or role: $id" }
        }
    }
    if ($AttemptKeyboard) {
        try {
            UI @('focus', 'Workspace') | Out-Null
            UI @('send-keys', 'tab', '--via', 'send-input') | Out-Null
            if ((Property 'BrowseWorkspace').properties.HasKeyboardFocus -ne 'True') { throw 'Tab did not reach workspace Browse.' }
            $results.Add(@{ name = 'Keyboard Tab from workspace reaches Browse'; status = 'verified'; evidenceClass = 'Actual input plus UIA focus, not visual focus-ring review' })
        } catch {
            if ("$_" -match 'No interactive desktop|session is locked|secure desktop') {
                $results.Add(@{ name = 'Keyboard Tab from workspace reaches Browse'; status = 'not-run'; detail = 'Interactive desktop is locked/unavailable; no alternate input route attempted.' })
            } else { throw }
        }
    } else {
        $results.Add(@{ name = 'Keyboard Tab from workspace reaches Browse'; status = 'not-run'; detail = 'Run with -AttemptKeyboard on an approved unlocked test desktop.' })
    }
    Check 'Validation dialog names its Close button and assigns default keyboard focus' {
        UI @('set-value', 'Workspace', '') | Out-Null
        UI @('invoke', 'StartSession') | Out-Null
        UI @('wait-for', 'CloseButton', '-t', '3000') | Out-Null
        $close = Property 'CloseButton'
        if ($close.properties.Name -cne 'Close' -or $close.properties.HasKeyboardFocus -ne 'True') { throw 'Validation dialog default focus/name is missing.' }
        UI @('inspect', '--json') | Set-Content -LiteralPath (Join-Path $ArtifactDirectory 'validation-dialog-uia.json')
        UI @('invoke', 'CloseButton') | Out-Null
        if ((Property 'SessionStatus').properties.Name -notlike '*existing workspace*') { throw 'Updated failure status has no accessible name.' }
    }
    UI @('invoke', 'SettingsItem') | Out-Null
    $originalTheme = (UI @('get-value', 'ThemeChoice', '--json') | ConvertFrom-Json).text
    foreach ($theme in @('Light', 'Dark')) {
        Theme $theme
        Check "$theme selection, incomplete-coverage workflow and native export (UIA only)" {
            $color = (Property 'ModelEndpoint').properties.ForegroundColor
            if ([string]::IsNullOrWhiteSpace($color) -or $color -eq 'Unavailable') { throw "$theme text color is unavailable." }
            $appearance.Add(@{ theme = $theme; editForegroundColor = $color })
            $directory = Join-Path $ArtifactDirectory $theme.ToLowerInvariant()
            Release-Workflow
            & (Join-Path $PSScriptRoot 'collector-ui-tests.ps1') -AppPid $AppPid -ArtifactDirectory $directory
            if ($LASTEXITCODE -ne 0) { throw "$theme collector/export UI check failed." }
            $warning = Property 'SnapshotCoverage'
            if ($warning.properties.Name -notlike '*INCOMPLETE*') { throw 'Incomplete coverage warning has no accessible text.' }
            UI @('invoke', 'ExportJson') | Out-Null
            UI @('wait-for', 'ExportPreview', '-t', '3000') | Out-Null
            $script:privacyDialogOpen = $true
            $preview = Property 'ExportPreview'
            if ([string]::IsNullOrWhiteSpace($preview.properties.Name) -or $preview.properties.IsReadOnly -ne 'True') {
                throw 'Privacy review must expose a named read-only export.'
            }
            $dialogClose = Property 'CloseButton'
            if ($dialogClose.properties.Name -cne 'Cancel' -or $dialogClose.properties.ControlType -cne 'Button') {
                throw 'Privacy review must expose a named native Cancel button.'
            }
            UI @('inspect', '--json') | Set-Content -LiteralPath (Join-Path $directory 'privacy-dialog-uia.json')
            UI @('invoke', 'CloseButton') | Out-Null
            $script:privacyDialogOpen = $false
        }
    }
    if ($appearance.Count -ne 2 -or $appearance[0].editForegroundColor -eq $appearance[1].editForegroundColor) {
        throw 'App-scoped Light/Dark did not produce different inspectable text colors.'
    }
} catch {
    $results.Add(@{ name = 'Accessibility proxy acceptance'; status = 'failed'; detail = "$_" })
} finally {
    foreach ($name in @('Complete keyboard-only workflow and visible focus', 'Light/Dark visual layout and contrast', 'System High Contrast workflow', 'Attended screen-reader names, roles and announcements')) {
        $results.Add(@{ name = $name; status = 'not-run'; detail = 'Record separately during attended review. Tab, UIA properties and colors do not prove this outcome.' })
    }
    try {
        if ($privacyDialogOpen) { UI @('invoke', 'CloseButton') | Out-Null }
        if ($originalTheme) {
            Theme $originalTheme
            UI @('invoke', 'SaveSettings') | Out-Null
        }
    } catch { $results.Add(@{ name = 'Restore original app appearance'; status = 'failed'; detail = "$_" }) }
    try { Release-Workflow }
    catch { $results.Add(@{ name = 'Release UI workflow'; status = 'failed'; detail = "$_" }) }
    $env:WINAPP_UI_WORKFLOW_ID = $previousWorkflow
    [ordered]@{
        target = $target; appPid = $AppPid; installedPackageFullName = $InstalledPackageFullName
        candidateSha256FromLifecycle = $CandidateSha256; candidateSourceSha = $CandidateSourceSha
        candidateDesktopSha256 = $CandidateDesktopSha256
        osVersion = [Environment]::OSVersion.Version.ToString()
        architecture = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
        actualScreenReaderRun = $false; visualReviewPassed = $false
        appearanceProperties = @($appearance.ToArray()); results = @($results.ToArray())
    } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $ArtifactDirectory 'accessibility-results.json')
}
if (@($results | Where-Object status -eq 'failed').Count) { exit 1 }
exit 0

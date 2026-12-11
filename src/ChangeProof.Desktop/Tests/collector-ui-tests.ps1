param(
    [Parameter(Mandatory)][int]$AppPid,
    [Parameter(Mandatory)][string]$ArtifactDirectory
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$previousWorkflow = $env:WINAPP_UI_WORKFLOW_ID
$env:WINAPP_UI_WORKFLOW_ID = [guid]::NewGuid().ToString('N')
$ArtifactDirectory = [IO.Path]::GetFullPath($ArtifactDirectory)
$workspace = Join-Path $ArtifactDirectory 'workspace'
if (Test-Path -LiteralPath $workspace) { throw 'Use a fresh collector fixture directory.' }
New-Item -ItemType Directory $workspace -Force | Out-Null
$lockedPath = Join-Path $workspace 'locked.txt'
Set-Content -LiteralPath $lockedPath 'synthetic locked file'
$lockedFile = [IO.File]::Open($lockedPath, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
$results = [Collections.Generic.List[object]]::new()
function Checked([string[]]$Arguments) {
    $output = @(& winapp @Arguments)
    if ($LASTEXITCODE -ne 0) { throw "winapp failed: $($Arguments -join ' ')`n$($output -join "`n")" }
    $output
}
function UI([string[]]$Arguments) { Checked (@('ui') + $Arguments + @('-a', "$AppPid")) }
try {
    $main = @(UI @('list-windows', '--json') | ConvertFrom-Json) | Where-Object title -eq 'ChangeProof' | Select-Object -First 1
    if (-not $main) { throw 'No real ChangeProof window.' }
    UI @('invoke', 'SettingsItem') | Out-Null
    UI @('invoke', 'ModelEnabled', '--action', 'toggle-off') | Out-Null
    UI @('invoke', 'SaveSettings') | Out-Null
    UI @('invoke', 'NewSessionNav') | Out-Null
    UI @('set-value', 'Workspace', $workspace) | Out-Null
    UI @('set-value', 'Executable', "$env:SystemRoot\System32\cmd.exe") | Out-Null
    UI @('set-value', 'Arguments', '["/d","/c","echo changed>observable.txt & echo COLLECTOR_FIXTURE_OK"]') | Out-Null
    UI @('set-value', 'TaskDescription', 'Create observable.txt; preserve the pre-existing locked file.') | Out-Null
    UI @('invoke', 'UseCopilotAcp', '--action', 'toggle-off') | Out-Null
    UI @('invoke', 'ObservationOnly', '--action', 'toggle-on') | Out-Null
    UI @('invoke', 'AdvancedPermissions', '--action', 'expand') | Out-Null
    UI @('set-value', 'EnvironmentVariables', '{}') | Out-Null
    UI @('set-value', 'DeniedPaths', '[]') | Out-Null
    UI @('invoke', 'StartSession') | Out-Null
    UI @('invoke', 'PrimaryButton') | Out-Null
    UI @('wait-for', 'ReceiptHeading', '--value', 'Completed', '--contains', '-t', '20000') | Out-Null
    UI @('invoke', 'CoverageTab') | Out-Null
    UI @('wait-for', 'SnapshotCoverage', '--value', 'INCOMPLETE', '--contains', '-t', '3000') | Out-Null
    $results.Add(@{ name = 'Real unreadable file produces visible incomplete-coverage warning'; status = 'PASS' })
    UI @('invoke', 'ExportJson') | Out-Null
    UI @('wait-for', 'ExportPreview', '-t', '3000') | Out-Null
    UI @('invoke', 'PrimaryButton') | Out-Null
    $picker = $null
    for ($i = 0; $i -lt 30 -and -not $picker; $i++) {
        Start-Sleep -Milliseconds 500
        $picker = @(Checked @('ui', 'list-windows', '--json') | ConvertFrom-Json) |
            Where-Object { $_.title -eq 'Save As' -and [string]$_.ownerHwnd -eq [string]$main.hwnd } |
            Select-Object -First 1
    }
    if (-not $picker) { throw 'Owned export picker unavailable.' }
    $exportPath = Join-Path $ArtifactDirectory 'incomplete-coverage-receipt.json'
    Checked @('ui', 'set-value', 'FileNameControlHost', $exportPath, '-w', "$($picker.hwnd)") | Out-Null
    Checked @('ui', 'invoke', 'Save', '-w', "$($picker.hwnd)") | Out-Null
    $exportReady = $false
    for ($i = 0; $i -lt 30; $i++) {
        try {
            $stream = [IO.File]::Open($exportPath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::None)
            $stream.Dispose()
            $exportReady = $true
            break
        } catch [IO.IOException] {
            $readError = $_
            Start-Sleep -Milliseconds 200
        }
    }
    if (-not $exportReady) { throw "Export did not finish writing: $readError" }
    $receipt = Get-Content -LiteralPath $exportPath -Raw | ConvertFrom-Json
    if ('locked.txt' -notin $receipt.baseline.incompletePaths -or 'locked.txt' -notin $receipt.final.incompletePaths) {
        throw 'Both snapshots must preserve the unreadable-path omission.'
    }
    if (@($receipt.changes | Where-Object path -eq 'locked.txt').Count) { throw 'Unreadable file was misreported as a change/deletion.' }
    if (@($receipt.changes | Where-Object { $_.path -eq 'observable.txt' -and $_.kind -eq 'created' }).Count -ne 1) {
        throw 'The independently observable change was lost.'
    }
    $results.Add(@{ name = 'Privacy-reviewed export preserves omissions without invented deletion'; status = 'PASS' })
} catch {
    $results.Add(@{ name = 'Incomplete collector coverage acceptance'; status = 'FAIL'; detail = "$_" })
} finally {
    $lockedFile.Dispose()
    try { Checked @('ui', 'yield') | Out-Null }
    catch { $results.Add(@{ name = 'Release UI workflow'; status = 'FAIL'; detail = "$_" }) }
    $env:WINAPP_UI_WORKFLOW_ID = $previousWorkflow
    $failed = @($results | Where-Object status -eq 'FAIL').Count
    @{ target = 'local'; appPid = $AppPid; passed = $results.Count - $failed; failed = $failed; results = @($results.ToArray()) } |
        ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $ArtifactDirectory 'test-results.json')
}
if ($failed) { exit 1 }

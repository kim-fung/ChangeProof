param(
    [Parameter(Mandatory)][int]$AppPid,
    [Parameter(Mandatory)][ValidateSet('local')][string]$Target,
    [string]$ArtifactDirectory = (Join-Path $env:USERPROFILE ("ChangeProof-ui-tests\" + [guid]::NewGuid().ToString('N')))
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$previousWorkflow = $env:WINAPP_UI_WORKFLOW_ID
$env:WINAPP_UI_WORKFLOW_ID = [guid]::NewGuid().ToString('N')
$results = [Collections.Generic.List[object]]::new()
$screenshots = [Collections.Generic.List[string]]::new()
$ArtifactDirectory = [IO.Path]::GetFullPath($ArtifactDirectory)
New-Item -ItemType Directory -Force $ArtifactDirectory | Out-Null
$workspace = Join-Path $ArtifactDirectory 'workspace'
if (Test-Path -LiteralPath $workspace) { throw 'Use a fresh artifact directory; the workspace must not already exist.' }
New-Item -ItemType Directory $workspace | Out-Null

function Checked([string[]]$Arguments) {
    $output = @(& winapp @Arguments)
    if ($LASTEXITCODE -ne 0) { throw "winapp failed: $($Arguments -join ' ')`n$($output -join "`n")" }
    $output
}
function UI([string[]]$Arguments) { Checked (@('ui') + $Arguments + @('-a', "$AppPid")) }
function Step([string]$Name, [scriptblock]$Action) {
    try { & $Action | Out-Null; $results.Add(@{ name = $Name; status = 'PASS' }) }
    catch { $results.Add(@{ name = $Name; status = 'FAIL'; detail = "$_" }); throw }
}
function Screenshot([string]$Name) {
    $path = Join-Path $ArtifactDirectory $Name
    Start-Sleep -Milliseconds 250
    UI @('screenshot', '--output', $path) | Out-Null
    if (-not (Test-Path -LiteralPath $path) -or (Get-Item -LiteralPath $path).Length -eq 0) {
        throw "Screenshot was not delivered: $path"
    }
    $screenshots.Add($path)
}

try {
    Step 'Real packaged window exposes named controls' {
        if ($AppPid -le 0 -or -not (Get-Process -Id $AppPid -ErrorAction SilentlyContinue)) { throw 'App PID is not running.' }
        $tree = UI @('inspect', '--interactive', '--json') | ConvertFrom-Json
        if (-not $tree.windows -or -not ($tree.windows | Where-Object elementCount -gt 0)) { throw 'No real UI tree.' }
        UI @('invoke', 'NewSessionNav')
        UI @('wait-for', 'Workspace', '-t', '5000')
        Screenshot '01-new-session.png'
    }
    Step 'Default containment is explicit and validation rejects missing workspace' {
        UI @('invoke', 'ObservationOnly', '--action', 'toggle-off')
        UI @('set-value', 'Workspace', '')
        UI @('invoke', 'StartSession')
        UI @('wait-for', 'CloseButton', '-t', '3000')
        UI @('invoke', 'CloseButton')
    }
    Set-Content -LiteralPath (Join-Path $workspace 'modified.txt') 'before'
    Set-Content -LiteralPath (Join-Path $workspace 'deleted.txt') 'delete'
    Set-Content -LiteralPath (Join-Path $workspace 'preexisting.txt') 'original'
    & git -C $workspace init --quiet
    if ($LASTEXITCODE -ne 0) { throw 'Synthetic git initialization failed.' }
    & git -C $workspace add .
    if ($LASTEXITCODE -ne 0) { throw 'Synthetic git add failed.' }
    & git -C $workspace -c user.name=ChangeProof-Test -c user.email=test@example.invalid commit --quiet -m baseline
    if ($LASTEXITCODE -ne 0) { throw 'Synthetic git commit failed.' }
    Set-Content -LiteralPath (Join-Path $workspace 'preexisting.txt') 'preserve existing user edit'
    $workload = 'echo READY & set /p CP_LINE= & echo created>created.txt & echo after>modified.txt & del deleted.txt & exit /b 0'
    $arguments = ConvertTo-Json -Compress -InputObject @('/d', '/c', $workload)
    Step 'Explicit observation-only consent precedes real launch' {
        UI @('set-value', 'Workspace', $workspace)
        UI @('set-value', 'Executable', "$env:SystemRoot\System32\cmd.exe")
        UI @('set-value', 'Arguments', $arguments)
        UI @('invoke', 'ObservationOnly', '--action', 'toggle-on')
        UI @('invoke', 'StartSession')
        UI @('wait-for', 'PrimaryButton', '-t', '3000')
        Screenshot '02-boundary-consent.png'
        UI @('invoke', 'PrimaryButton')
        UI @('wait-for', 'TerminalOutput', '--value', 'READY', '--contains', '-t', '15000')
        Screenshot '03-live-output.png'
    }
    Step 'Interactive line input completes and creates a real receipt' {
        UI @('set-value', 'StandardInput', 'input accepted')
        UI @('invoke', 'SendLine')
        UI @('wait-for', 'ReceiptHeading', '--value', 'Completed', '--contains', '-t', '20000')
        if ((Get-Content -LiteralPath (Join-Path $workspace 'created.txt') -Raw).Trim() -ne 'created') { throw 'Created file missing.' }
        if ((Get-Content -LiteralPath (Join-Path $workspace 'modified.txt') -Raw).Trim() -ne 'after') { throw 'Modified file wrong.' }
        if (Test-Path -LiteralPath (Join-Path $workspace 'deleted.txt')) { throw 'Deleted file still present.' }
        if ((Get-Content -LiteralPath (Join-Path $workspace 'preexisting.txt') -Raw).Trim() -ne 'preserve existing user edit') { throw 'Pre-existing user edit was changed.' }
        UI @('invoke', 'FilesTab')
        UI @('wait-for', 'FileChanges', '-t', '3000')
        Screenshot '04-files.png'
    }
    Step 'Export requires privacy review and supports cancellation' {
        UI @('invoke', 'ExportMarkdown')
        UI @('wait-for', 'PrimaryButton', '-t', '3000')
        Screenshot '05-export-privacy.png'
        UI @('invoke', 'CloseButton')
    }
    Step 'History is searchable after a real session' {
        UI @('invoke', 'HistoryNav')
        UI @('set-value', 'HistorySearch', 'cmd.exe')
        UI @('invoke', 'Refresh')
        UI @('wait-for', 'SessionHistory', '-t', '3000')
        Screenshot '06-history.png'
    }
    Step 'Stop preserves a partial receipt' {
        UI @('invoke', 'NewSessionNav')
        $waiting = ConvertTo-Json -Compress -InputObject @('/d', '/c', 'echo WAITING & set /p CP_LINE=')
        UI @('set-value', 'Arguments', $waiting)
        UI @('invoke', 'StartSession')
        UI @('invoke', 'PrimaryButton')
        UI @('wait-for', 'TerminalOutput', '--value', 'WAITING', '--contains', '-t', '15000')
        UI @('invoke', 'StopSession')
        UI @('wait-for', 'ReceiptHeading', '--value', 'Cancelled', '--contains', '-t', '20000')
        Screenshot '07-cancelled.png'
    }
    Step 'Settings are reachable and use native appearance controls' {
        UI @('invoke', 'SettingsItem')
        UI @('wait-for', 'ThemeChoice', '-t', '3000')
        Screenshot '08-settings.png'
    }
}
catch {
    if (-not @($results | Where-Object status -eq 'FAIL').Count) {
        $results.Add(@{ name = 'Test setup'; status = 'FAIL'; detail = "$_" })
    }
}
finally {
    try { Checked @('ui', 'yield') | Out-Null }
    catch { $results.Add(@{ name = 'Release UI workflow'; status = 'FAIL'; detail = "$_" }) }
    $env:WINAPP_UI_WORKFLOW_ID = $previousWorkflow
    $failed = @($results | Where-Object status -eq 'FAIL').Count
    [ordered]@{
        target = $Target; appPid = $AppPid; workspace = $workspace
        passed = $results.Count - $failed; failed = $failed
        results = @($results.ToArray()); screenshots = @($screenshots.ToArray())
    } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $ArtifactDirectory 'test-results.json')
}
Write-Output "Results: $ArtifactDirectory\test-results.json"
if ($failed) { exit 1 }

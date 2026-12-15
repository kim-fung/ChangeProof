param(
    [Parameter(Mandatory)][int]$AppPid,
    [Parameter(Mandatory)][string]$LaunchConfiguration,
    [Parameter(Mandatory)][string]$ArtifactDirectory,
    [string]$AnalysisEndpoint,
    [string]$AnalysisModel
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
. (Join-Path $PSScriptRoot 'export-support.ps1')
if ([string]::IsNullOrWhiteSpace($AnalysisEndpoint) -xor [string]::IsNullOrWhiteSpace($AnalysisModel)) {
    throw 'Supply both AnalysisEndpoint and AnalysisModel for optional post-run analysis.'
}
$analysisRequested = ![string]::IsNullOrWhiteSpace($AnalysisEndpoint)
$previousWorkflow = $env:WINAPP_UI_WORKFLOW_ID
$env:WINAPP_UI_WORKFLOW_ID = [guid]::NewGuid().ToString('N')
$results = [Collections.Generic.List[object]]::new()
$ArtifactDirectory = [IO.Path]::GetFullPath($ArtifactDirectory)
New-Item -ItemType Directory -Force $ArtifactDirectory | Out-Null
$exportPath = Join-Path $ArtifactDirectory 'copilot-observation-receipt.json'
if (Test-Path -LiteralPath $exportPath) { throw 'Use a fresh export path.' }
$launch = Get-Content -LiteralPath $LaunchConfiguration -Raw | ConvertFrom-Json

function Checked([string[]]$Arguments) {
    $output = @(& winapp @Arguments)
    if ($LASTEXITCODE -ne 0) { throw "winapp failed: $($Arguments -join ' ')`n$($output -join "`n")" }
    $output
}
function UI([string[]]$Arguments) { Checked (@('ui') + $Arguments + @('-a', "$AppPid")) }
function Step([string]$Name, [scriptblock]$Action) {
    & $Action | Out-Null
    $results.Add(@{ name = $Name; status = 'PASS' })
}
try {
    $windows = @(UI @('list-windows', '--json') | ConvertFrom-Json)
    $main = $windows | Where-Object title -eq 'ChangeProof' | Select-Object -First 1
    if (-not $main) { throw 'No packaged ChangeProof window in the local target.' }
    Step 'Apply post-run analysis settings (configuration only)' {
        UI @('invoke', 'SettingsItem')
        UI @('wait-for', 'ModelEnabled', '-t', '3000')
        if ($analysisRequested) {
            UI @('set-value', 'ModelEndpoint', $AnalysisEndpoint)
            UI @('set-value', 'ModelName', $AnalysisModel)
            UI @('invoke', 'ModelEnabled', '--action', 'toggle-on')
        } else {
            UI @('invoke', 'ModelEnabled', '--action', 'toggle-off')
        }
        UI @('invoke', 'SaveSettings')
    }
    Step 'Start named agent from plain-language task with observation-only consent' {
        UI @('invoke', 'NewSessionNav')
        UI @('set-value', 'Workspace', $launch.workingDirectory)
        UI @('set-value', 'Executable', $launch.executable)
        UI @('set-value', 'Arguments', (ConvertTo-Json -Compress -InputObject @($launch.arguments)))
        UI @('set-value', 'TaskDescription', 'Say hello to a developer reviewing an AI session, in one short sentence. Do not use tools.')
        UI @('invoke', 'ObservationOnly', '--action', 'toggle-on')
        UI @('invoke', 'UseCopilotAcp', '--action', 'toggle-on')
        UI @('invoke', 'AdvancedPermissions', '--action', 'expand')
        UI @('set-value', 'DeniedPaths', '[]')
        UI @('set-value', 'EnvironmentVariables', (ConvertTo-Json -Compress -InputObject $launch.environment))
        UI @('invoke', 'StartSession')
        UI @('wait-for', 'PrimaryButton', '-t', '3000')
        UI @('invoke', 'PrimaryButton')
        UI @('wait-for', 'AgentStatus', '--value', 'ACP turn ended: end_turn', '--contains', '-t', '120000')
        $reply = UI @('get-value', 'TerminalOutput', '--json') | ConvertFrom-Json
        if ([string]::IsNullOrWhiteSpace($reply.text)) { throw 'The real agent did not produce readable reply text.' }
    }
    Step 'Send a normal follow-up and finish with EOF rather than cancellation' {
        UI @('set-value', 'StandardInput', 'Thank you. Reply with one short sentence without using tools.')
        UI @('invoke', 'SendLine')
        UI @('invoke', 'CloseInput')
        UI @('wait-for', 'ReceiptHeading', '--value', 'Completed', '--contains', '-t', '120000')
    }
    Step 'Privacy-reviewed native picker saves the actual agent receipt' {
        UI @('invoke', 'ExportJson')
        UI @('wait-for', 'ExportPreview', '-t', '3000')
        UI @('invoke', 'PrimaryButton')
        $picker = $null
        for ($i = 0; $i -lt 30 -and -not $picker; $i++) {
            Start-Sleep -Milliseconds 500
            $picker = @(Checked @('ui', 'list-windows', '--json') | ConvertFrom-Json) |
                Where-Object { $_.title -eq 'Save As' -and [string]$_.ownerHwnd -eq [string]$main.hwnd } |
                Select-Object -First 1
        }
        if (-not $picker) { throw 'The owned Save As picker did not become available.' }
        Checked @('ui', 'set-value', 'FileNameControlHost', $exportPath, '-w', "$($picker.hwnd)")
        Checked @('ui', 'invoke', 'Save', '-w', "$($picker.hwnd)")
        $script:receipt = Read-CompletedReceiptExport $exportPath
        if ($receipt.contained -or $receipt.status -ne 'completed') { throw 'Receipt misrepresented the observation-only execution.' }
        if (-not @($receipt.events | Where-Object kind -eq 'agent.protocol').Count) { throw 'Underlying ACP evidence missing.' }
        if (@($receipt.events | Where-Object kind -eq 'agent.error').Count) { throw 'Agent reported an error; inspect the saved receipt.' }
        if (@($receipt.events | Where-Object { $_.kind -eq 'agent.status' -and $_.message -like 'ACP turn ended: end_turn*' }).Count -lt 2) {
            throw 'Both real conversation turns must complete.'
        }
    }
    if ($analysisRequested) {
        $results.Add((Get-PostRunAnalysisResult -Receipt $receipt))
    }
} catch {
    $results.Add(@{ name = 'Named-agent acceptance'; status = 'FAIL'; detail = "$_" })
} finally {
    try { Checked @('ui', 'yield') | Out-Null }
    catch { $results.Add(@{ name = 'Release UI workflow'; status = 'FAIL'; detail = "$_" }) }
    $env:WINAPP_UI_WORKFLOW_ID = $previousWorkflow
    $failed = @($results | Where-Object status -eq 'FAIL').Count
    [ordered]@{
        target = 'local'; appPid = $AppPid; export = $exportPath
        passed = @($results | Where-Object status -eq 'PASS').Count; failed = $failed
        skipped = @($results | Where-Object status -eq 'SKIP').Count
        empty = @($results | Where-Object status -eq 'EMPTY').Count
        results = @($results.ToArray())
    } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $ArtifactDirectory 'test-results.json')
}
if ($failed) { exit 1 }

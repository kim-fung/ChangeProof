param(
    [Parameter(Mandatory)][int]$AppPid,
    [Parameter(Mandatory)][string]$LaunchConfiguration,
    [Parameter(Mandatory)][string]$ArtifactDirectory,
    [string]$AnalysisEndpoint,
    [string]$AnalysisModel,
    [switch]$ContainedLocalModel,
    [string]$AgentEndpoint,
    [string]$AgentModel,
    [string]$TaskText = 'Say hello to a developer reviewing an AI session, in one short sentence. Do not use tools.',
    [string]$ExpectedRelativeFile,
    [string]$ExpectedFileContent
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$previousWorkflow = $env:WINAPP_UI_WORKFLOW_ID
$env:WINAPP_UI_WORKFLOW_ID = [guid]::NewGuid().ToString('N')
$results = [Collections.Generic.List[object]]::new()
$ArtifactDirectory = [IO.Path]::GetFullPath($ArtifactDirectory)
New-Item -ItemType Directory -Force $ArtifactDirectory | Out-Null
$exportPath = Join-Path $ArtifactDirectory $(if ($ContainedLocalModel) { 'copilot-contained-local-model-receipt.json' } else { 'copilot-observation-receipt.json' })
if (Test-Path -LiteralPath $exportPath) { throw 'Use a fresh export path.' }
$launch = Get-Content -LiteralPath $LaunchConfiguration -Raw | ConvertFrom-Json
$codingAction = $null
if ($ExpectedRelativeFile) {
    if ([IO.Path]::GetFileName($ExpectedRelativeFile) -ne $ExpectedRelativeFile -or
        $ExpectedRelativeFile.IndexOfAny([IO.Path]::GetInvalidFileNameChars()) -ge 0 -or
        $ExpectedRelativeFile -in @('.', '..') -or
        (Test-Path -LiteralPath (Join-Path $launch.workingDirectory $ExpectedRelativeFile))) {
        throw 'The optional coding observation requires a new, single relative filename.'
    }
}
if ($ContainedLocalModel -and (-not $AgentEndpoint -or -not $AgentModel)) {
    throw 'Contained local-model testing requires its explicit endpoint and loaded model.'
}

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
    Step 'Configure explicit optional post-run analysis' {
        UI @('invoke', 'SettingsItem')
        UI @('wait-for', 'ModelEnabled', '-t', '3000')
        if ($ContainedLocalModel) {
            UI @('set-value', 'LocalAgentEndpoint', $AgentEndpoint)
            UI @('set-value', 'LocalAgentModel', $AgentModel)
        }
        if ($AnalysisEndpoint -and $AnalysisModel) {
            UI @('set-value', 'ModelEndpoint', $AnalysisEndpoint)
            UI @('set-value', 'ModelName', $AnalysisModel)
            UI @('invoke', 'ModelEnabled', '--action', 'toggle-on')
        } else {
            UI @('invoke', 'ModelEnabled', '--action', 'toggle-off')
        }
        UI @('invoke', 'SaveSettings')
    }
    Step 'Start named agent from plain-language task with explicit boundary consent' {
        UI @('invoke', 'NewSessionNav')
        UI @('set-value', 'Workspace', $launch.workingDirectory)
        UI @('set-value', 'Executable', $launch.executable)
        UI @('set-value', 'Arguments', (ConvertTo-Json -Compress -InputObject @($launch.arguments)))
        UI @('set-value', 'TaskDescription', $TaskText)
        if ($ContainedLocalModel) { UI @('invoke', 'AllowLocalModel', '--action', 'toggle-on') }
        UI @('invoke', 'ObservationOnly', '--action', $(if ($ContainedLocalModel) { 'toggle-off' } else { 'toggle-on' }))
        UI @('invoke', 'AllowNetwork', '--action', 'toggle-off')
        UI @('invoke', 'AllowIsolatedGui', '--action', $(if ($ContainedLocalModel) { 'toggle-on' } else { 'toggle-off' }))
        UI @('invoke', 'UseCopilotAcp', '--action', 'toggle-on')
        UI @('invoke', 'AdvancedPermissions', '--action', 'expand')
        UI @('set-value', 'DeniedPaths', '[]')
        UI @('set-value', 'EnvironmentVariables', $(if ($ContainedLocalModel) { '{}' } else { ConvertTo-Json -Compress -InputObject $launch.environment }))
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
        if ($receipt.contained -ne [bool]$ContainedLocalModel -or $receipt.status -ne 'completed' -or $receipt.exitCode -ne 0) {
            throw 'Receipt did not confirm the requested execution boundary.'
        }
        if ($ContainedLocalModel -and (-not $receipt.launch.policy.allowLocalModel -or $receipt.launch.policy.allowNetwork)) {
            throw 'Receipt did not preserve the local-model-only policy with general egress denied.'
        }
        if ($ContainedLocalModel) {
            $usage = @($receipt.events | Where-Object kind -eq 'localmodel.usage')
            if ($usage.Count -ne 1 -or $usage[0].message -notmatch 'completed: ([0-9]+); rejected: [0-9]+; failed: 0' -or
                [int]$Matches[1] -lt 2 -or $usage[0].message -notlike '*Session listener stopped*') {
                throw 'Both model turns must complete and the session listener must stop without an inference failure.'
            }
            if (@($receipt.launch.environment.PSObject.Properties.Name | Where-Object {
                $_ -in @('COPILOT_PROVIDER_BEARER_TOKEN', 'CHANGEPROOF_LOCAL_MODEL_TOKEN')
            }).Count) {
                throw 'Native-only capability environment must not enter the persisted launch request.'
            }
        }
        if (-not @($receipt.events | Where-Object kind -eq 'agent.protocol').Count) { throw 'Underlying ACP evidence missing.' }
        if (@($receipt.events | Where-Object kind -eq 'agent.error').Count) { throw 'Agent reported an error; inspect the saved receipt.' }
        if (-not @($receipt.events | Where-Object {
            $_.kind -eq 'stdout' -and $_.source -like 'Copilot ACP*' -and
            -not [string]::IsNullOrWhiteSpace($_.message) -and $_.message -notmatch '^(Info|Error):'
        }).Count) { throw 'No readable agent reply was recorded beyond diagnostics.' }
        if (@($receipt.events | Where-Object { $_.kind -eq 'agent.status' -and $_.message -like 'ACP turn ended: end_turn*' }).Count -lt 2) {
            throw 'Both real conversation turns must complete.'
        }
        if ($ExpectedRelativeFile) {
            $path = Join-Path $launch.workingDirectory $ExpectedRelativeFile
            $exists = Test-Path -LiteralPath $path -PathType Leaf
            $matchesContent = $exists -and ([IO.File]::ReadAllText($path) -eq $ExpectedFileContent)
            $change = @($receipt.changes | Where-Object { $_.path -eq $ExpectedRelativeFile -and $_.kind -eq 'created' })
            $script:codingAction = [ordered]@{
                requestedFile = $ExpectedRelativeFile
                exists = $exists
                contentMatches = $matchesContent
                independentlyDetected = $change.Count -eq 1
                verified = $matchesContent -and $change.Count -eq 1
                note = 'Model prose and end_turn are not proof of an edit. No host edit or tool approval was performed by this test.'
            }
        }
    }
    if ($AnalysisEndpoint -and $AnalysisModel) {
        Step 'Optional local review succeeds independently of agent conversation' {
            $receipt = Get-Content -LiteralPath $exportPath -Raw | ConvertFrom-Json
            if (@($receipt.limitations | Where-Object { $_ -like 'Local analysis unavailable:*' }).Count) {
                throw 'Optional local review failed; inspect the saved receipt limitation.'
            }
        }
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
        passed = $results.Count - $failed; failed = $failed
        codingAction = $codingAction
        results = @($results.ToArray())
    } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $ArtifactDirectory 'test-results.json')
}
if ($failed) { exit 1 }

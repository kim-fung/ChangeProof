$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'export-support.ps1')
$directory = Join-Path ([IO.Path]::GetTempPath()) ('changeproof-export-test-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $directory | Out-Null
$path = Join-Path $directory 'receipt.json'
$job = $null
try {
    [IO.File]::WriteAllText($path, '')
    $job = Start-Job -ArgumentList $path -ScriptBlock {
        param($Path)
        $ErrorActionPreference = 'Stop'
        function Write-Fixture([string]$Text) {
            # The polling reader briefly holds the placeholder exclusively.
            for ($attempt = 0; ; $attempt++) {
                try { [IO.File]::WriteAllText($Path, $Text); return }
                catch [IO.IOException] {
                    if ($attempt -ge 20 -or ($_.Exception.GetBaseException().HResult -band 0xffff) -ne 32) { throw }
                    Start-Sleep -Milliseconds 25
                }
            }
        }
        Start-Sleep -Milliseconds 400
        Write-Fixture '{"id":'
        Start-Sleep -Milliseconds 400
        Write-Fixture '{"id":"synthetic-export","status":"completed"}'
    }
    $receipt = Read-CompletedReceiptExport $path
    Wait-Job $job | Out-Null
    Receive-Job $job -ErrorAction Stop | Out-Null
    if ($receipt.id -cne 'synthetic-export') { throw 'Accepted an empty/partial picker file as a receipt.' }
    [IO.File]::WriteAllText($path, '{}')
    $rejected = $false
    try { Read-CompletedReceiptExport $path | Out-Null }
    catch [IO.InvalidDataException] { $rejected = $true }
    if (-not $rejected) { throw 'Accepted a complete JSON object without receipt identity.' }
    Write-Output 'Passed: empty/partial export waits for receipt; nonreceipt JSON is rejected.'

    $receipt = @{
        summary = 'ChangeProof local analysis: skipped (no recorded file changes or native MXC denials to review).'
        findings = @(@{ title = 'Review task alignment'; detail = 'Compare observed changes.'; verified = $false; evidenceIds = @() })
        events = @(@{ id = 'agent'; kind = 'agent.protocol' })
        changes = @(@{ id = 'change' })
    }
    function Assert-Analysis([string]$Expected) {
        $export = $receipt | ConvertTo-Json -Depth 6 | ConvertFrom-Json
        $actual = Get-PostRunAnalysisResult -Receipt $export
        if ($actual.status -cne $Expected) { throw "Expected analysis $Expected; got $($actual.status)." }
    }
    Assert-Analysis 'SKIP'
    $receipt.summary = 'ChangeProof local analysis: no suggestions returned.'
    Assert-Analysis 'EMPTY'
    $receipt.summary = 'ChangeProof local analysis: unverified suggestions included: 1.'
    Assert-Analysis 'FAIL'
    $suggestion = @{
        title = 'Observed file change'; verified = $false; evidenceIds = @('agent')
        detail = 'Unverified model interpretation; independently review the referenced evidence. Compare the change.'
    }
    $receipt.findings += $suggestion
    Assert-Analysis 'FAIL'
    $suggestion.evidenceIds = @('change')
    Assert-Analysis 'PASS'
    $receipt.events += @{ id = 'change'; kind = 'stdout' }
    Assert-Analysis 'FAIL'
    $receipt.events = @(@{ id = 'denied'; kind = 'policy.denied'; source = 'agent-reported' })
    $suggestion.title = 'Recorded policy denial'
    $suggestion.evidenceIds = @('denied')
    Assert-Analysis 'FAIL'
    $receipt.events[0].source = 'MXC native captureDenials/block'
    Assert-Analysis 'PASS'
    $receipt.limitations = @('Local analysis unavailable: synthetic failure')
    Assert-Analysis 'FAIL'
    Write-Output 'Passed: skipped, empty, cited and failed analysis remain separate from agent and deterministic evidence.'
} finally {
    if ($job) { Stop-Job $job; Remove-Job $job }
    Remove-Item -LiteralPath $path -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $directory
}

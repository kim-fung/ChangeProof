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
        Start-Sleep -Milliseconds 400
        [IO.File]::WriteAllText($Path, '{"id":')
        Start-Sleep -Milliseconds 400
        [IO.File]::WriteAllText($Path, '{"id":"synthetic-export","status":"completed"}')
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
} finally {
    if ($job) { Stop-Job $job; Remove-Job $job }
    Remove-Item -LiteralPath $path -ErrorAction SilentlyContinue
    Remove-Item -LiteralPath $directory
}

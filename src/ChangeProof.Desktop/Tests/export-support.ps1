function Read-CompletedReceiptExport {
    param([Parameter(Mandatory)][string]$Path)
    $readError = 'The picker has not delivered an export.'
    for ($attempt = 0; $attempt -lt 60; $attempt++) {
        try {
            $stream = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::None)
            try {
                $reader = [IO.StreamReader]::new($stream)
                try { $text = $reader.ReadToEnd() } finally { $reader.Dispose() }
            } finally { $stream.Dispose() }
            # The save picker can create an empty file before the app starts writing.
            if ([string]::IsNullOrWhiteSpace($text)) { throw [IO.IOException]::new('The picker file is still empty.') }
            $document = [System.Text.Json.JsonDocument]::Parse($text)
            $document.Dispose()
            $receipt = ConvertFrom-Json -InputObject $text -ErrorAction Stop
            if (-not $receipt.id -or -not $receipt.status) { throw [IO.InvalidDataException]::new('The export is not a receipt.') }
            return $receipt
        } catch [IO.IOException] {
            $readError = $_.Exception.Message
        } catch [System.Text.Json.JsonException] {
            $readError = $_.Exception.Message
        }
        Start-Sleep -Milliseconds 200
    }
    throw "Receipt export did not finish writing: $readError"
}

function Get-PostRunAnalysisResult {
    param([Parameter(Mandatory)]$Receipt)
    $result = @{ name = 'Optional post-run local analysis'; status = 'FAIL' }
    if ($Receipt.limitations -clike 'Local analysis unavailable:*') {
        $result.detail = 'Analysis unavailable. Inspect the receipt limitation separately from the agent conversation.'
        return $result
    }
    # Deterministic task-alignment findings can also be unverified. Require the adapter's own finding and citation.
    $suggestions = @($Receipt.findings | Where-Object {
        $_.detail -clike 'Unverified model interpretation; independently review the referenced evidence. ?*'
    })
    if (!$suggestions.Count -and $Receipt.summary -clike '*ChangeProof local analysis: skipped (*).') {
        $result.status = 'SKIP'
        $result.detail = 'Inference was skipped; no model finding observed.'
        return $result
    }
    if (!$suggestions.Count -and $Receipt.summary -clike '*ChangeProof local analysis: no suggestions returned.') {
        $result.status = 'EMPTY'
        $result.detail = 'Analysis returned no suggestions; no model finding observed.'
        return $result
    }
    $result.detail = 'Missing or inconsistent post-run analysis evidence.'
    if ($Receipt.summary -cnotmatch 'ChangeProof local analysis: unverified suggestions included: ([1-3])\.$' -or
        $suggestions.Count -ne [int]$Matches[1]) { return $result }
    $cited = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($finding in $suggestions) {
        if ($finding.verified -isnot [bool] -or $finding.verified -or
            $finding.evidenceIds -isnot [array] -or $finding.evidenceIds.Count -ne 1) { return $result }
        $id = $finding.evidenceIds[0]
        if ($id -isnot [string] -or [string]::IsNullOrWhiteSpace($id) -or !$cited.Add($id)) { return $result }
        $changes = @($Receipt.changes | Where-Object id -CEQ $id)
        $events = @($Receipt.events | Where-Object id -CEQ $id)
        if ($changes.Count + $events.Count -ne 1) { return $result }
        if ($changes.Count -and $finding.title -cne 'Observed file change') { return $result }
        if ($events.Count -and ($finding.title -cne 'Recorded policy denial' -or $events[0].kind -cne 'policy.denied' -or
                $events[0].source -cne 'MXC native captureDenials/block')) { return $result }
    }
    $result.status = 'PASS'
    $result.detail = "Observed $($suggestions.Count) cited, unverified model suggestion(s). Accuracy and task success are not established."
    return $result
}

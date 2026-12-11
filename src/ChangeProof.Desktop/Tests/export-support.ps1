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

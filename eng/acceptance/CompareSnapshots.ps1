#requires -Version 7.6
param([Parameter(Mandatory)][string]$CoreAssembly)
$ErrorActionPreference = 'Stop'
$dll = (Resolve-Path -LiteralPath $CoreAssembly).ProviderPath
$null = [Reflection.Assembly]::LoadFrom($dll)
function State([string]$Path, [string]$Content, [bool]$KeepText = $false) {
    $bytes = [Text.Encoding]::UTF8.GetBytes($Content)
    $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))
    $text = if ($KeepText) { $Content } else { [NullString]::Value }
    [ChangeProof.Core.FileState]::new($Path, $hash, $bytes.Length, $text)
}
$old = [Collections.Generic.List[ChangeProof.Core.FileState]]::new()
$new = [Collections.Generic.List[ChangeProof.Core.FileState]]::new()
for ($i = 0; $i -lt 3000; $i++) {
    $text = "moved-$i" + $(if ($i -lt 24) { 'x' * 51000 } else { '' })
    $old.Add((State "old/$i" $text ($i -lt 24)))
    $new.Add((State "new/$i" $text ($i -lt 24)))
}
for ($i = 0; $i -lt 2000; $i++) {
    $old.Add((State "removed/$i" "delete-$i"))
    $new.Add((State "added/$i" "create-$i"))
}
for ($i = 0; $i -lt 1000; $i++) {
    $old.Add((State "kept/$i" "same-$i"))
    $new.Add((State "kept/$i" $(if ($i -lt 400) { "modified-$i" } else { "same-$i" })))
}
foreach ($i in 1,2) {
    $old.Add((State "duplicate-old/$i" 'two-old'))
    $new.Add((State "duplicate-new/$i" 'two-new'))
}
$old.Add((State 'single-old' 'two-new'))
$new.Add((State 'single-new' 'two-old'))
for ($i = 0; $i -lt 128; $i++) {
    $old.Add((State "hidden-after/$i/file" "before-$i"))
    $new.Add((State "hidden-before/$i/file" "after-$i"))
}
$before = [ChangeProof.Core.WorkspaceSnapshot]::new()
$after = [ChangeProof.Core.WorkspaceSnapshot]::new()
$before.Files = $old.ToArray()
$after.Files = $new.ToArray()
if ($null -ne $before.Files[24].Text -or $null -eq $after.Files[0].Text) { throw 'Incorrect fixture text coverage.' }
foreach ($omissions in 0,128) {
    if ($omissions) {
        $before.IncompletePaths = [string[]](0..127 | ForEach-Object { "hidden-before/$_" })
        $after.IncompletePaths = [string[]](0..127 | ForEach-Object { "hidden-after/$_" })
        $before.Errors = $after.Errors = [string[]]@('Synthetic missing subtrees')
    }
    $samples = foreach ($iteration in 1..7) {
        $timer = [Diagnostics.Stopwatch]::StartNew()
        $delta = [ChangeProof.Core.WorkspaceScanner]::Compare($before, $after)
        $timer.Stop()
        if ($delta.Count -ne (7662 - 2 * $omissions)) { throw 'Wrong delta count.' }
        if ($iteration -gt 2) { $timer.Elapsed.TotalMilliseconds }
    }
    $kinds = @{}
    $ids = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $previous = $null
    $chars = $omitted = 0
    $rows = foreach ($change in $delta) {
        if ([string]::CompareOrdinal($previous, $change.Path) -ge 0 -or !$ids.Add($change.Id) -or
            !$change.Attribution.Contains('cannot be attributed') -or ($omissions -and $change.Path.StartsWith('hidden-'))) {
            throw 'Invalid order, identity, attribution or omission.'
        }
        $previous = $change.Path
        $kinds[$change.Kind]++
        $chars += $change.Diff.Length
        if ($change.Diff -like 'Text diff omitted: aggregate*') { $omitted++ }
        [ordered]@{ kind = $change.Kind; path = $change.Path; previousPath = $change.PreviousPath
            before = $change.BeforeHash; after = $change.AfterHash; diff = $change.Diff
            attribution = $change.Attribution; manifest = $change.DependencyManifest; lockfile = $change.Lockfile }
    }
    if ($kinds.renamed -ne 3000 -or $kinds.modified -ne 400 -or $kinds.created -ne (2131 - $omissions) -or
        $kinds.deleted -ne (2131 - $omissions) -or $chars -gt 2097152 -or !$omitted) { throw 'Unexpected categories or diff limits.' }
    $json = ConvertTo-Json -InputObject $rows -Compress -Depth 3
    $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($json)))
    [ordered]@{ filesPerSide = $old.Count; omissionsPerSide = $omissions; changes = $delta.Count
        kinds = $kinds; diffChars = $chars; budgetNotices = $omitted; normalizedSha256 = $digest
        medianMs = [Math]::Round(($samples | Sort-Object)[2], 3); samplesMs = @($samples | ForEach-Object { [Math]::Round($_, 3) })
        coreSha256 = (Get-FileHash -LiteralPath $dll).Hash } | ConvertTo-Json -Compress
}

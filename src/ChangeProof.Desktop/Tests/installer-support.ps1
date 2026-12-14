function Get-PackageEntryHash($Archive, [string]$Name) {
    $entries = @($Archive.Entries | Where-Object FullName -IEQ $Name)
    if ($entries.Count -ne 1 -or $entries[0].Length -eq 0) { throw "Expected one nonempty package-root $Name." }
    $stream = $entries[0].Open()
    try { (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash } finally { $stream.Dispose() }
}

function Read-PackageContents {
    param(
        [Parameter(Mandatory)][string]$Path,
        [Parameter(Mandatory)][ValidateSet('Prior', 'Rehearsal', 'Integrated')][string]$Profile,
        [string]$CandidateDesktopSha256
    )
    $zip = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        $reader = [IO.StreamReader]::new($zip.GetEntry('AppxManifest.xml').Open())
        try { [xml]$manifest = $reader.ReadToEnd() } finally { $reader.Dispose() }
        $identity = $manifest.Package.Identity
        if ($identity.Name -cne 'ChangeProof.Desktop' -or $identity.Publisher -cne 'CN=ChangeProof' -or
            $identity.ProcessorArchitecture -cne 'x64') {
            throw 'Unexpected package identity, publisher or architecture.'
        }
        $targets = @($manifest.Package.Dependencies.TargetDeviceFamily)
        if ($Profile -ne 'Prior' -and
            (-not ($targets | Where-Object { $_.Name -in 'Windows.Desktop', 'Windows.Universal' }) -or
             ($targets | Where-Object { $_.MinVersion -cne '10.0.22000.0' }))) {
            throw 'The generated candidate manifest must require Windows 11 build 22000.'
        }
        $contents = [ordered]@{
            identity = $identity.Name; publisher = $identity.Publisher; architecture = $identity.ProcessorArchitecture
            version = ([version]$identity.Version).ToString(); minimumOS = @($targets | ForEach-Object MinVersion)
        }
        if ($Profile -eq 'Rehearsal' -and ($zip.GetEntry('ChangeProof.Companion.json') -or $zip.GetEntry('ChangeProof.ModelHost.dll'))) {
            throw 'The rehearsal does not include the staged companion manifest or ModelHost.'
        }
        if ($Profile -eq 'Integrated') {
            $contents.companionManifestSha256 = Get-PackageEntryHash $zip 'ChangeProof.Companion.json'
            if ($contents.companionManifestSha256 -cne '256D834FE1C72D0A126C4E386084BDD31E721332C532AF7ECA5578F32F619D18') {
                throw 'Integrated candidate companion manifest does not match the approved staging pin.'
            }
            $contents.modelHostSha256 = Get-PackageEntryHash $zip 'ChangeProof.ModelHost.dll'
            $contents.desktopSha256 = Get-PackageEntryHash $zip 'ChangeProof.Desktop.dll'
            if ($contents.desktopSha256 -ine $CandidateDesktopSha256) {
                throw 'Desktop assembly does not match the independently recorded integrated build.'
            }
        }
        $contents
    } finally { $zip.Dispose() }
}

function Confirm-AttendedUninstall {
    Write-Host 'Check keyboard, visible focus, dialogs, Narrator or NVDA speech, Light, Dark and High Contrast.'
    Write-Host 'Finish all sessions, restore guest settings and close ChangeProof.'
    if ((Read-Host 'Type UNINSTALL to proceed with removal (not an accessibility verdict)') -cne 'UNINSTALL') {
        throw 'Uninstall not confirmed; preserve the guest for inspection.'
    }
}

function Get-CollectorWorkspaceHashes([string]$Workspace) {
    $items = @(Get-ChildItem -LiteralPath $Workspace -Force)
    if ($items.Count -ne 2 -or $items.Name -cnotcontains 'locked.txt' -or $items.Name -cnotcontains 'observable.txt' -or
        ($items | Where-Object { $_.PSIsContainer -or $_.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) })) {
        throw 'Unexpected external collector workspace contents.'
    }
    foreach ($name in 'locked.txt', 'observable.txt') {
        (Get-FileHash -LiteralPath (Join-Path $Workspace $name) -Algorithm SHA256).Hash
    }
}

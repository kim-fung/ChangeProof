function Assert-FilePin([string]$Path, [string]$Sha256) {
    if ((Get-FileHash -LiteralPath $Path -Algorithm SHA256 -ErrorAction Stop).Hash -ine $Sha256) {
        throw 'File hash mismatch. Stop and verify the approved build record.'
    }
}

function Get-PackageEntry($Archive, [string]$Name) {
    $entries = @($Archive.Entries | Where-Object FullName -IEQ $Name)
    if ($entries.Count -ne 1 -or $entries[0].Length -eq 0) { throw "Expected one nonempty package-root $Name." }
    $entries[0]
}

function Get-PackageEntryHash($Archive, [string]$Name) {
    $stream = (Get-PackageEntry $Archive $Name).Open()
    try { (Get-FileHash -InputStream $stream -Algorithm SHA256).Hash } finally { $stream.Dispose() }
}

function Read-PackageContents([string]$Path, [switch]$Prior, [string]$DesktopSha256) {
    $zip = [IO.Compression.ZipFile]::OpenRead($Path)
    try {
        $reader = [IO.StreamReader]::new((Get-PackageEntry $zip 'AppxManifest.xml').Open())
        try { [xml]$manifest = $reader.ReadToEnd() } finally { $reader.Dispose() }
        $identity = $manifest.Package.Identity
        if ($identity.Name -cne 'ChangeProof.Desktop' -or $identity.Publisher -cne 'CN=ChangeProof' -or
            $identity.ProcessorArchitecture -cne 'x64' -or -not $identity.Version) {
            throw 'Unexpected package identity, publisher, version or architecture.'
        }
        $targets = @($manifest.Package.Dependencies.TargetDeviceFamily)
        if (-not $Prior -and (-not ($targets | Where-Object { $_.Name -in 'Windows.Desktop', 'Windows.Universal' }) -or
            ($targets | Where-Object { $_.MinVersion -cne '10.0.22000.0' }))) {
            throw 'The generated candidate manifest must require Windows 11 build 22000.'
        }
        if ($zip.Entries | Where-Object { $_.FullName -match '(^|[/\\])ChangeProof\.(Companion\.json|ModelHost\.(dll|exe)|Execution\.Host\.(dll|exe))$' }) {
            throw 'This harness accepts ordinary preview packages only.'
        }
        $desktop = Get-PackageEntryHash $zip 'ChangeProof.Desktop.dll'
        if ($DesktopSha256 -and $desktop -ine $DesktopSha256) {
            throw 'Desktop assembly does not match the independent build record.'
        }
        [ordered]@{
            identity = $identity.Name; publisher = $identity.Publisher; architecture = $identity.ProcessorArchitecture
            version = ([version]$identity.Version).ToString(); minimumOS = @($targets | ForEach-Object MinVersion)
            desktopSha256 = $desktop; executableSha256 = Get-PackageEntryHash $zip 'ChangeProof.Desktop.exe'
        }
    } finally { $zip.Dispose() }
}

function Assert-PreviewUser {
    if ([Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
            [Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Run as the non-elevated test user.' }
}

function Assert-AppClosed([string]$Image) {
    if (@(Get-Process -ErrorAction Stop | Where-Object Path -IEQ $Image).Count) {
        throw 'An instance of this installed app is still running.'
    }
}

function Get-InstalledPreview($Expected, [string]$FullName) {
    $packages = @(Get-AppxPackage -Name 'ChangeProof.Desktop' -ErrorAction Stop)
    $package = $packages[0]
    if ($packages.Count -ne 1 -or $package.IsDevelopmentMode -or
        $package.Name -cne $Expected.identity -or $package.Publisher -cne $Expected.publisher -or
        $package.Architecture -ine $Expected.architecture -or [version]$package.Version -ne [version]$Expected.version -or
        -not $package.PackageFullName -or -not $package.PackageFamilyName -or -not $package.InstallLocation -or
        ($FullName -and $package.PackageFullName -cne $FullName)) {
        throw 'Installed package identity/version mismatch.'
    }
    Assert-FilePin (Join-Path $package.InstallLocation 'ChangeProof.Desktop.dll') $Expected.desktopSha256
    Assert-FilePin (Join-Path $package.InstallLocation 'ChangeProof.Desktop.exe') $Expected.executableSha256
    $package
}

function Confirm-AttendedUninstall([ref]$OwnedPid, $Candidate) {
    # Give up cleanup ownership before the operator can start a session or interrupt the prompt.
    $OwnedPid.Value = 0
    Write-Host "Installed preview $($Candidate.packageFullName), package SHA-256 $($Candidate.sha256). Record attended evidence separately."
    Write-Host 'Check keyboard, visible focus, dialogs, Narrator or NVDA speech, Light, Dark and High Contrast.'
    Write-Host 'Finish all sessions, restore guest settings and close ChangeProof.'
    if ((Read-Host 'Type UNINSTALL to proceed with removal (not an accessibility verdict)') -cne 'UNINSTALL') {
        throw 'Uninstall not confirmed; preserve the guest for inspection.'
    }
}

function Get-CollectorWorkspaceHashes([string]$Workspace) {
    $directory = Get-Item -LiteralPath $Workspace -Force -ErrorAction Stop
    if (-not $directory.PSIsContainer -or $directory.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
        throw 'Expected an ordinary external fixture directory.'
    }
    $items = @(Get-ChildItem -LiteralPath $Workspace -Force -ErrorAction Stop)
    if ($items.Count -ne 2 -or $items.Name -cnotcontains 'locked.txt' -or $items.Name -cnotcontains 'observable.txt' -or
        ($items | Where-Object { $_.PSIsContainer -or $_.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint) })) {
        throw 'Unexpected external collector workspace contents.'
    }
    foreach ($name in 'locked.txt', 'observable.txt') {
        (Get-FileHash -LiteralPath (Join-Path $Workspace $name) -Algorithm SHA256 -ErrorAction Stop).Hash
    }
}

function Assert-Workspaces([string]$ArtifactDirectory, [Collections.IDictionary]$Workspaces) {
    foreach ($entry in $Workspaces.GetEnumerator()) {
        $current = Get-CollectorWorkspaceHashes (Join-Path $ArtifactDirectory $entry.Key)
        if (($entry.Value -join ':') -cne ($current -join ':')) { throw 'External collector workspace changed.' }
    }
}

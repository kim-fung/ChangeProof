[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $OutputDirectory
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$output = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $output) {
    throw "Select a new output directory; an existing payload is never reused: $output"
}

# Publishing is unprivileged. Installation is a separate, explicitly authorized
# administrator operation in the approved target, never on a session launch.
dotnet publish (Join-Path $root 'src\ChangeProof.Cli\ChangeProof.Cli.csproj') `
    -c Release -r win-x64 --self-contained true --nologo --verbosity quiet `
    -p:UseAppHost=true -p:DebugType=None -p:DebugSymbols=false --output $output
if ($LASTEXITCODE -ne 0) { throw "Companion publish failed ($LASTEXITCODE)." }

python (Join-Path $PSScriptRoot 'build-companion-manifest.py') --payload $output
if ($LASTEXITCODE -ne 0) { throw "Companion manifest creation failed ($LASTEXITCODE)." }

$manifest = Join-Path $output 'ChangeProof.Companion.json'
Get-FileHash -LiteralPath $manifest -Algorithm SHA256
Write-Output "Candidate payload: $output"
Write-Output 'Not installed or packaged-qualified. Verify this build through the approved distribution channel before guest-admin provisioning.'

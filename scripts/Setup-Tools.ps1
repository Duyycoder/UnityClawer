#Requires -Version 5.1
<#
.SYNOPSIS
    Downloads the external toolchain pinned in tools.requirements.json and writes tools.local.json.

.DESCRIPTION
    UnityClawer drives external decompilers (jadx, apktool, Cpp2IL, Il2CppDumper, ILSpy,
    Ghidra, dex2jar, Vineflower, CFR). None of them are in the repository. This script
    fetches each one, verifies it against the pinned sha256, lays it out under tools/,
    and generates the tools.local.json that ToolRegistry reads.

    Re-running is cheap: anything already present is left alone unless -Force is passed.

.PARAMETER Tier
    Which groups to install. core = the default rip pipeline, fidelity = Ghidra
    (546 MB, but the only way IL2CPP field loads get resolved), deep = the --deep
    JVM fallback decompilers. Defaults to all three.

.PARAMETER Force
    Re-download and re-extract even when the target already exists.

.PARAMETER ListOnly
    Print the plan and the current state without downloading anything.

.EXAMPLE
    .\scripts\Setup-Tools.ps1

.EXAMPLE
    .\scripts\Setup-Tools.ps1 -Tier core
    Skips the 546 MB Ghidra download and the --deep fallbacks.
#>
[CmdletBinding()]
param(
    [ValidateSet('core', 'fidelity', 'deep')]
    [string[]]$Tier = @('core', 'fidelity', 'deep'),

    [string]$Requirements,
    [string]$ToolsDirectory,
    [string]$Output,

    [switch]$Force,
    [switch]$ListOnly
)

$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
if (-not $Requirements) { $Requirements = Join-Path $repoRoot 'tools.requirements.json' }
if (-not (Test-Path -LiteralPath $Requirements)) {
    throw "Requirements file not found: $Requirements"
}

$spec = Get-Content -LiteralPath $Requirements -Raw -Encoding UTF8 | ConvertFrom-Json

if (-not $ToolsDirectory) { $ToolsDirectory = Join-Path $repoRoot $spec.toolsDirectory }
if (-not $Output) { $Output = Join-Path $repoRoot 'tools.local.json' }

$toolsAbs = [System.IO.Path]::GetFullPath($ToolsDirectory)
$downloadAbs = [System.IO.Path]::GetFullPath((Join-Path $repoRoot $spec.downloadDirectory))
$javaHomeAbs = [System.IO.Path]::GetFullPath((Join-Path $repoRoot $spec.javaHome))
$javaAbs = Join-Path $javaHomeAbs 'bin\java.exe'

# ---------------------------------------------------------------- helpers ---

function Write-Step([string]$Message) { Write-Host "==> $Message" -ForegroundColor Cyan }
function Write-Note([string]$Message) { Write-Host "    $Message" -ForegroundColor DarkGray }
function Write-Warn([string]$Message) { Write-Host "    $Message" -ForegroundColor Yellow }

function Format-Size([long]$Bytes) {
    if ($Bytes -ge 1073741824) { return "{0:N1} GB" -f ($Bytes / 1073741824) }
    if ($Bytes -ge 1048576) { return "{0:N1} MB" -f ($Bytes / 1048576) }
    return "{0:N0} KB" -f ($Bytes / 1024)
}

function Get-Sha256([string]$Path) {
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function New-Directory([string]$Path) {
    if (-not (Test-Path -LiteralPath $Path)) {
        New-Item -ItemType Directory -Path $Path -Force | Out-Null
    }
}

function Get-RemoteFile([string]$Url, [string]$Destination) {
    New-Directory (Split-Path -Parent $Destination)
    $curl = Get-Command curl.exe -ErrorAction SilentlyContinue
    if ($curl) {
        & $curl.Source --location --fail --retry 3 --retry-delay 2 --progress-bar --output $Destination $Url
        if ($LASTEXITCODE -ne 0) {
            if (Test-Path -LiteralPath $Destination) { Remove-Item -LiteralPath $Destination -Force }
            throw "curl.exe exited $LASTEXITCODE downloading $Url"
        }
        return
    }

    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    Invoke-WebRequest -Uri $Url -OutFile $Destination -UseBasicParsing
}

# Fetch into the download cache and verify. Returns the cached file's path.
function Resolve-Archive($Requirement) {
    $cached = Join-Path $downloadAbs $Requirement.fileName

    if ((Test-Path -LiteralPath $cached) -and -not $Force) {
        if ($Requirement.sha256) {
            $actual = Get-Sha256 $cached
            if ($actual -ne $Requirement.sha256) {
                Write-Warn "Cached copy has the wrong hash, downloading again."
                Remove-Item -LiteralPath $cached -Force
            }
        }
    }
    elseif ((Test-Path -LiteralPath $cached) -and $Force) {
        Remove-Item -LiteralPath $cached -Force
    }

    if (-not (Test-Path -LiteralPath $cached)) {
        Write-Note "GET $($Requirement.url)"
        Get-RemoteFile $Requirement.url $cached
    }

    $actual = Get-Sha256 $cached
    if ($Requirement.sha256) {
        if ($actual -ne $Requirement.sha256) {
            throw ("sha256 mismatch for {0}.`n  expected {1}`n  actual   {2}`nThe download is not what this checkout pins. Delete {3} and retry, or update tools.requirements.json if the pin is genuinely stale." -f `
                    $Requirement.id, $Requirement.sha256, $actual, $cached)
        }
        Write-Note ("sha256 ok ({0})" -f (Format-Size (Get-Item -LiteralPath $cached).Length))
    }
    else {
        Write-Warn ("sha256 not pinned for '{0}'. Downloaded hash:" -f $Requirement.id)
        Write-Warn "  $actual"
        Write-Warn "  Add it to tools.requirements.json to make this reproducible."
    }

    return $cached
}

function Expand-ZipArchive([string]$Archive, [string]$Destination) {
    New-Directory $Destination
    $tar = Get-Command tar.exe -ErrorAction SilentlyContinue
    if ($tar) {
        # bsdtar reads zip and is not bound by MAX_PATH, which Ghidra's tree exceeds.
        & $tar.Source -x -f $Archive -C $Destination
        if ($LASTEXITCODE -eq 0) { return }
        Write-Warn "tar.exe exited $LASTEXITCODE, falling back to System.IO.Compression."
    }

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::ExtractToDirectory($Archive, $Destination)
}

function Install-Requirement($Requirement) {
    $target = Join-Path $toolsAbs $Requirement.path

    if ((Test-Path -LiteralPath $target) -and -not $Force) {
        Write-Note "already present: $($Requirement.path)"
        return $true
    }

    switch ($Requirement.kind) {
        'zip' {
            $archive = Resolve-Archive $Requirement
            $destination = Join-Path $toolsAbs $Requirement.extractTo
            if ($Force -and (Test-Path -LiteralPath $destination)) {
                Write-Note "removing $destination"
                Remove-Item -LiteralPath $destination -Recurse -Force
            }
            Write-Note "extracting to $destination"
            Expand-ZipArchive $archive $destination
        }
        'file' {
            $archive = Resolve-Archive $Requirement
            New-Directory (Split-Path -Parent $target)
            Copy-Item -LiteralPath $archive -Destination $target -Force
        }
        'dotnet-tool' {
            if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
                Write-Warn "dotnet SDK not found on PATH, skipping $($Requirement.id)."
                return $false
            }
            $toolPath = Join-Path $toolsAbs $Requirement.toolPath
            $verb = 'install'
            if (Test-Path -LiteralPath $toolPath) { $verb = 'update' }
            Write-Note "dotnet tool $verb $($Requirement.package) --version $($Requirement.version)"
            & dotnet tool $verb $Requirement.package --version $Requirement.version --tool-path $toolPath
            if ($LASTEXITCODE -ne 0) {
                Write-Warn "dotnet tool $verb exited $LASTEXITCODE."
                return $false
            }
        }
        default { throw "Unknown requirement kind '$($Requirement.kind)' for '$($Requirement.id)'." }
    }

    if (-not (Test-Path -LiteralPath $target)) {
        Write-Warn "expected $($Requirement.path) after install, but it is missing."
        return $false
    }

    return $true
}

# --------------------------------------------------- tools.local.json emit ---

$placeholders = [ordered]@{
    '{javaHome}' = $javaHomeAbs
    '{java}'     = $javaAbs
    '{tools}'    = $toolsAbs
}

function Expand-Placeholder([string]$Value) {
    foreach ($key in $placeholders.Keys) {
        $Value = $Value.Replace($key, $placeholders[$key])
    }
    if ($Value -match '^[A-Za-z]:[\\/]') {
        $Value = [System.IO.Path]::GetFullPath($Value)
    }
    return $Value
}

function Expand-Node($Node) {
    if ($null -eq $Node) { return $null }
    if ($Node -is [string]) { return (Expand-Placeholder $Node) }
    if ($Node -is [ValueType]) { return $Node }

    if ($Node -is [System.Collections.IList]) {
        $items = @()
        foreach ($item in $Node) { $items += , (Expand-Node $item) }
        return , ([object[]]$items)
    }

    if ($Node -is [System.Management.Automation.PSCustomObject]) {
        $result = [ordered]@{}
        foreach ($property in $Node.PSObject.Properties) {
            $result[$property.Name] = Expand-Node $property.Value
        }

        # "auto" means: hash whatever file this object points at.
        if ($result.Contains('sha256') -and $result['sha256'] -eq 'auto') {
            $subject = $null
            if ($result.Contains('path')) { $subject = $result['path'] }
            elseif ($result.Contains('command')) { $subject = $result['command'] }

            if ($subject -and (Test-Path -LiteralPath $subject)) {
                $result['sha256'] = Get-Sha256 $subject
            }
            else {
                Write-Warn "cannot hash '$subject', dropping its sha256 pin."
                $result.Remove('sha256')
            }
        }

        return [pscustomobject]$result
    }

    return $Node
}

# ------------------------------------------------------------------- main ---

$selected = @($spec.requirements | Where-Object { $Tier -contains $_.tier })
if ($selected.Count -eq 0) { throw "No requirements match tier(s): $($Tier -join ', ')" }

Write-Host ""
Write-Step "UnityClawer toolchain"
Write-Note "requirements : $Requirements"
Write-Note "tools        : $toolsAbs"
Write-Note "downloads    : $downloadAbs"
Write-Note "manifest     : $Output"
Write-Note "tiers        : $($Tier -join ', ')"
Write-Host ""

if ($ListOnly) {
    $selected | ForEach-Object {
        $target = Join-Path $toolsAbs $_.path
        $state = 'missing'
        if (Test-Path -LiteralPath $target) { $state = 'present' }
        [pscustomobject]@{
            Id      = $_.id
            Tier    = $_.tier
            Version = $_.version
            State   = $state
            Path    = $_.path
        }
    } | Format-Table -AutoSize
    return
}

New-Directory $toolsAbs
New-Directory $downloadAbs

$results = @()

foreach ($requirement in $selected) {
    Write-Step ("{0} {1}  [{2}]" -f $requirement.name, $requirement.version, $requirement.tier)
    $ok = $false
    try {
        $ok = Install-Requirement $requirement
        if ($ok -and $requirement.id -eq 'il2cppdumper') {
            # Stock config waits for a key after dumping, which crashes on redirected input.
            $dumperConfig = Join-Path $toolsAbs (Join-Path $requirement.extractTo 'config.json')
            if (Test-Path $dumperConfig) {
                $config = Get-Content $dumperConfig -Raw | ConvertFrom-Json
                $config.RequireAnyKey = $false
                $config | ConvertTo-Json | Set-Content -Path $dumperConfig -Encoding utf8
            }
        }
    }
    catch {
        Write-Warn $_.Exception.Message
        $ok = $false
    }

    $results += [pscustomobject]@{
        Id     = $requirement.id
        Tier   = $requirement.tier
        Status = $(if ($ok) { 'ok' } else { 'FAILED' })
        Path   = $requirement.path
    }
}

Write-Host ""
Write-Step "Writing $Output"

$emitted = @()
foreach ($requirement in $spec.requirements) {
    if (-not $requirement.emit) { continue }

    $target = Join-Path $toolsAbs $requirement.path
    if (-not (Test-Path -LiteralPath $target)) {
        Write-Note "skipping '$($requirement.id)': not installed"
        continue
    }

    $emitted += , (Expand-Node $requirement.emit)
}

if ($emitted.Count -eq 0) {
    Write-Warn "nothing installed, not writing a manifest."
}
else {
    $manifest = [pscustomobject]@{ tools = [object[]]$emitted }
    $json = $manifest | ConvertTo-Json -Depth 12
    New-Directory ([System.IO.Path]::GetDirectoryName([System.IO.Path]::GetFullPath($Output)))
    [System.IO.File]::WriteAllText($Output, $json, (New-Object System.Text.UTF8Encoding($false)))
    Write-Note "$($emitted.Count) tool entries"
}

Write-Host ""
$results | Format-Table -AutoSize

$failed = @($results | Where-Object { $_.Status -ne 'ok' })
if ($failed.Count -gt 0) {
    Write-Warn "$($failed.Count) requirement(s) failed. UnityClawer still runs, but the matching backends report as missing dependencies."
    exit 1
}

Write-Step "Done. Verify with:"
Write-Note "dotnet build .\UnityClawer.slnx"
Write-Note "dotnet run --project .\src\UnityClawer.Cli -- rip <game.apk>"
Write-Host ""

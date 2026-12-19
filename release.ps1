<#
.SYNOPSIS
  Makes a launcher release: a new version number, a build, and the two files a GitHub release needs.

.DESCRIPTION
  One command, four steps, in the only order that works:

    1. write the new version into Directory.Build.props, which is where the whole solution's version
       lives - the launcher exe, its dlls, the updater and the updater's copy of the update library are
       all stamped from that one number;
    2. build it, in Release;
    3. hand the build to tools\Renegades.ReleaseTool, which writes dist\RenegadesLauncher-v<version>.zip
       plus its .sha256 and then checks the result the way the updater will check it;
    4. print what to upload and the tag to create.

  Step 3 is the reason this script exists rather than four commands typed from memory. A zip made by
  hand is a zip that can carry the wrong version number, and a release whose files report a lower
  version than its tag offers players the same update every single time they start the launcher. The
  tool refuses that here instead of at a player's machine.

  Nothing is uploaded, pushed, or committed. The publishing step stays a human decision, and the tag
  has to point at the commit these bytes came from.

  If the build or the packaging fails, Directory.Build.props is put back the way it was, so the
  repository never claims a version that was never released.

.EXAMPLE
  .\release.ps1 -Bump patch
  1.0.0 becomes 1.0.1 - the usual case: a fix, nobody has to think about numbers.

.EXAMPLE
  .\release.ps1 -Bump minor
  1.0.1 becomes 1.1.0 - something new that players would notice.

.EXAMPLE
  .\release.ps1 -Version 2.0.0
  Say the number out loud instead of bumping it, for a first release or a deliberate jump.
#>
[CmdletBinding()]
param(
    [string] $Version,
    [ValidateSet('patch', 'minor', 'major')] [string] $Bump,
    [string] $Out
)

$ErrorActionPreference = 'Stop'

$root = $PSScriptRoot
$props = Join-Path $root 'Directory.Build.props'
$tool = Join-Path $root 'tools\Renegades.ReleaseTool'

function Read-PropsVersion {
    $text = [System.IO.File]::ReadAllText($props)
    $m = [regex]::Match($text, '<Version>([^<]*)</Version>')
    if (-not $m.Success) { throw "Directory.Build.props has no <Version> in it: $props" }
    return $m.Groups[1].Value.Trim()
}

function Write-PropsVersion([string] $number) {
    $text = [System.IO.File]::ReadAllText($props)
    $updated = [regex]::Replace($text, '<Version>[^<]*</Version>', "<Version>$number</Version>")
    # No byte-order mark: MSBuild reads the file as UTF-8 either way, but a BOM is a surprise in a diff.
    [System.IO.File]::WriteAllText($props, $updated, (New-Object System.Text.UTF8Encoding($false)))
}

# ---------------------------------------------------------------- what number, then

if ([string]::IsNullOrWhiteSpace($Version) -and [string]::IsNullOrWhiteSpace($Bump)) {
    Write-Host 'Say which release this is: -Bump patch|minor|major, or -Version 1.2.3' -ForegroundColor Yellow
    exit 2
}
if (-not [string]::IsNullOrWhiteSpace($Version) -and -not [string]::IsNullOrWhiteSpace($Bump)) {
    Write-Host 'Give one of -Version or -Bump, not both: they answer the same question.' -ForegroundColor Yellow
    exit 2
}

$current = Read-PropsVersion

if (-not [string]::IsNullOrWhiteSpace($Version)) {
    $target = $Version.Trim()
} else {
    $parts = $current.Split('.')
    if ($parts.Count -ne 3 -or ($parts | Where-Object { $_ -notmatch '^\d+$' })) {
        throw "Directory.Build.props says ""$current"", which is not three numbers, so -Bump has nothing to work from. Use -Version."
    }
    $major = [int] $parts[0]; $minor = [int] $parts[1]; $patch = [int] $parts[2]
    switch ($Bump) {
        'patch' { $patch += 1 }
        'minor' { $minor += 1; $patch = 0 }
        'major' { $major += 1; $minor = 0; $patch = 0 }
    }
    $target = "$major.$minor.$patch"
}

if ($target -notmatch '^\d+\.\d+\.\d+$') {
    Write-Host """$target"" is not a version this project releases with. Use three numbers, like 1.0.1." -ForegroundColor Yellow
    exit 2
}

$tag = "v$target"

Write-Host ''
Write-Host "release $tag   (Directory.Build.props goes from $current to $target)"
Write-Host ''

# A release is a tag, and a tag points at a commit. If the tree is dirty, the bytes about to be built
# are not the bytes that commit describes, and the next person to read that tag cannot rebuild this
# release. It is their call to make - so this says it plainly and gets on with the work.
$dirty = @(& git -C $root status --porcelain 2>$null)
if ($dirty.Count -gt 0) {
    Write-Host "note: $($dirty.Count) files in this checkout are not committed. A release should be" -ForegroundColor DarkYellow
    Write-Host '      built from a commit, so the tag points at what players actually got.' -ForegroundColor DarkYellow
    Write-Host ''
}

# ---------------------------------------------------------------- build it

Write-PropsVersion $target

function Restore-Props {
    Write-PropsVersion $current
    Write-Host "Directory.Build.props is back at $current - there is no release $tag, so the repository should not say there is." -ForegroundColor Yellow
}

Write-Host 'building ...'
& dotnet build -c Release
if ($LASTEXITCODE -ne 0) {
    Write-Host ''
    Write-Host "the build failed, so nothing was packaged." -ForegroundColor Red
    Restore-Props
    exit 1
}

# ---------------------------------------------------------------- package it

Write-Host ''
Write-Host 'packaging ...'
$toolArgs = @('run', '--project', $tool, '-c', 'Release', '--', '--version', $target, '--root', $root)
if (-not [string]::IsNullOrWhiteSpace($Out)) { $toolArgs += @('--out', $Out) }

# The tool prints its progress and, at the end, one "asset   <path>" line per file it wrote. Capturing
# the output rather than letting it stream means the instructions at the bottom of this script name the
# files the tool actually made, instead of spelling the release naming rules a second time here.
$packedOut = & dotnet @toolArgs
$packed = $LASTEXITCODE
$packedOut | ForEach-Object { Write-Host $_ }

if ($packed -ne 0) {
    Write-Host ''
    Write-Host "the package was refused, so there is no release $tag to upload." -ForegroundColor Red
    Restore-Props
    exit 1
}

# ---------------------------------------------------------------- what happens next

$assets = @($packedOut | Where-Object { $_ -like 'asset *' } | ForEach-Object { ($_ -split '\s+', 2)[1].Trim() })
if ($assets.Count -ne 2) {
    Write-Host 'the packaging step finished but did not say which files it wrote, so this script will not guess their names.' -ForegroundColor Red
    exit 1
}
$zip = $assets[0]
$sha = $assets[1]

Write-Host ''
Write-Host 'Done. Two files are waiting for you:' -ForegroundColor Green
Write-Host "  $zip"
Write-Host "  $sha"
Write-Host ''
Write-Host 'To publish them, by hand, on github.com:' -ForegroundColor Green
Write-Host "  1. Commit the version change first, so the tag has something to point at:"
Write-Host '       git add Directory.Build.props'
Write-Host "       git commit -m ""launcher $target"""
Write-Host '  2. Tag that commit' -ForegroundColor White
Write-Host "       git tag $tag"
Write-Host "       git push origin $tag"
Write-Host "  3. Create a release from $tag. It must NOT be a draft: a draft is invisible to players."
Write-Host '  4. Upload both files, without renaming either one:'
Write-Host "       $(Split-Path -Leaf $zip)"
Write-Host "       $(Split-Path -Leaf $sha)"
Write-Host '     Those are the only two names the updater asks GitHub for, and a release without the'
Write-Host '     .sha256 is a release the updater will not download.'
Write-Host '  5. Release notes: one or two lines for a player, not a build log.'
Write-Host ''
Write-Host 'And the thing that is easy to forget:' -ForegroundColor Cyan
Write-Host '  players who already have this launcher installed do not see this release yet. Their folder'
Write-Host '  has no RenegadesSelfUpdater.exe in it until the signed patch feed carries one - see'
Write-Host '  docs\self-update-guide.md, section 10. Until that happens, a new release only reaches'
Write-Host '  installs that were built from it or have already updated once.'
Write-Host ''

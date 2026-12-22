[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$AnodePath,

    [Parameter(Mandatory = $true)]
    [string]$Program,

    [string]$ShortcutPath
)

$ErrorActionPreference = 'Stop'

$anode = [IO.Path]::GetFullPath($AnodePath)
$target = [IO.Path]::GetFullPath($Program)

if (-not (Test-Path -LiteralPath $anode -PathType Leaf)) {
    throw "Anode executable was not found: $anode"
}
if ([IO.Path]::GetExtension($anode) -ine '.exe') {
    throw "AnodePath must point to anode.exe: $anode"
}
if (-not (Test-Path -LiteralPath $target -PathType Leaf)) {
    throw "Target executable was not found: $target"
}
if ([IO.Path]::GetExtension($target) -ine '.exe') {
    throw "Program must be an .exe file: $target"
}

if ([string]::IsNullOrWhiteSpace($ShortcutPath)) {
    $desktop = [Environment]::GetFolderPath([Environment+SpecialFolder]::DesktopDirectory)
    if ([string]::IsNullOrWhiteSpace($desktop)) {
        throw 'Windows did not return the current user desktop folder.'
    }
    $name = [IO.Path]::GetFileNameWithoutExtension($target)
    $ShortcutPath = Join-Path $desktop ($name + ' (Anode admin).lnk')
}

$ShortcutPath = [IO.Path]::GetFullPath($ShortcutPath)
$shortcutFolder = [IO.Path]::GetDirectoryName($ShortcutPath)
if (-not [string]::IsNullOrWhiteSpace($shortcutFolder) -and
    -not (Test-Path -LiteralPath $shortcutFolder -PathType Container)) {
    $null = New-Item -ItemType Directory -Path $shortcutFolder -Force
}

$arguments = 'run --elevated "' + $target + '"'
$shell = New-Object -ComObject WScript.Shell
try {
    $shortcut = $shell.CreateShortcut($ShortcutPath)
    $shortcut.TargetPath = $anode
    $shortcut.Arguments = $arguments
    $shortcut.WorkingDirectory = [IO.Path]::GetDirectoryName($anode)
    $shortcut.IconLocation = $target + ',0'
    $shortcut.Description = 'Ask Anode to start this program with administrator rights in its seat.'
    $shortcut.Save()
}
finally {
    if ($null -ne $shell) {
        [void][Runtime.InteropServices.Marshal]::ReleaseComObject($shell)
    }
}

Write-Host "Created elevated-launch shortcut:"
Write-Host "  $ShortcutPath"
Write-Host "Target:"
Write-Host "  $target"
Write-Host 'The shortcut itself is not elevated. Anode shows a target confirmation, then Windows UAC.'

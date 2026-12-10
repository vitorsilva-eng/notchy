# Creates (or updates) a "Notchy" shortcut in the current user's Start menu, pointing at the
# local build in ..\publish\Notchy.exe. Lets Windows search and tools that list installed apps
# (such as Claude's computer use) find Notchy. Remove it by deleting the .lnk file.
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $repo 'publish\Notchy.exe'
if (-not (Test-Path $exe)) { throw "Notchy.exe not found at $exe (build/publish first)" }

$programs = [Environment]::GetFolderPath('Programs')
$lnk = Join-Path $programs 'Notchy.lnk'
$shell = New-Object -ComObject WScript.Shell
$s = $shell.CreateShortcut($lnk)
$s.TargetPath = $exe
$s.WorkingDirectory = Split-Path -Parent $exe
$icon = Join-Path $repo 'NPS_NotchPeninsula-logo.ico'
if (Test-Path $icon) { $s.IconLocation = $icon }
$s.Description = 'Notchy'
$s.Save()
Write-Host "Shortcut created: $lnk -> $exe"

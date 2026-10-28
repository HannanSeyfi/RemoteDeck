# Installs a per-user startup shortcut without requiring administrator rights.
$ErrorActionPreference = 'Stop'
$app = Join-Path $PSScriptRoot 'publish\RemoteDeck.exe'
if (-not (Test-Path -LiteralPath $app -PathType Leaf)) { $app = Join-Path $PSScriptRoot 'RemoteDeck.exe' }
if (-not (Test-Path -LiteralPath $app -PathType Leaf)) { throw "Published executable not found: $app" }
$startup = [Environment]::GetFolderPath('Startup')
$shortcutPath = Join-Path $startup 'RemoteDeck.lnk'
$shell = New-Object -ComObject WScript.Shell
$shortcut = $shell.CreateShortcut($shortcutPath)
$shortcut.TargetPath = $app
$shortcut.WorkingDirectory = Split-Path -Parent $app
$shortcut.Description = 'RemoteDeck local remote control and file transfer'
$shortcut.IconLocation = "$app,0"
$shortcut.Save()
Write-Host "Installed $shortcutPath (starts when this user signs in)"

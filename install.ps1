# Installs or updates the plugin in a UNIGINE C# project without the Editor:
#   powershell -ExecutionPolicy Bypass -File install.ps1 "D:\MyProject"
param([Parameter(Mandatory = $true)][string]$Project)
$ErrorActionPreference = 'Stop'

function Stop-Install([string]$Message) {
    Write-Host "Error: $Message" -ForegroundColor Red
    exit 1
}

if (-not (Test-Path -LiteralPath $Project -PathType Container)) { Stop-Install "no such folder: $Project" }
$Project = (Resolve-Path -LiteralPath $Project).ProviderPath
foreach ($folder in 'bin', 'data') {
    if (-not (Test-Path -LiteralPath (Join-Path $Project $folder))) { Stop-Install "$Project has no '$folder' folder, it is not a UNIGINE project" }
}

$plugin = Join-Path $PSScriptRoot 'plugin'
try {
    Copy-Item (Join-Path $plugin 'bin\*.dll') (Join-Path $Project 'bin') -Force
}
catch { Stop-Install "cannot replace the DLLs, close the game and the Editor. $($_.Exception.Message)" }

$source = Join-Path $plugin 'data'
foreach ($file in Get-ChildItem $source -Recurse -File) {
    $to = Join-Path $Project ('data' + $file.FullName.Substring($source.Length))
    # .meta files keep the IDs by which worlds find the components. Existing ones stay as they are.
    if ($file.Extension -eq '.meta' -and (Test-Path -LiteralPath $to)) { continue }
    New-Item -ItemType Directory -Force (Split-Path $to) | Out-Null
    Copy-Item -LiteralPath $file.FullName $to -Force
}

# The first version had the C# wrapper in RakeAudio.dll; now its source is in data/steam_audio/api.
foreach ($csproj in Get-ChildItem -LiteralPath $Project -Filter *.csproj) {
    $text = [IO.File]::ReadAllText($csproj.FullName)
    $clean = [regex]::Replace($text, '(?s)[ \t]*<Reference Include="RakeAudio">.*?</Reference>[ \t]*\r?\n', '')
    if ($clean -eq $text) { continue }
    $bytes = [IO.File]::ReadAllBytes($csproj.FullName)
    $bom = $bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF
    [IO.File]::WriteAllText($csproj.FullName, $clean, (New-Object Text.UTF8Encoding $bom))
}
$old = Join-Path $Project 'bin\RakeAudio.dll'
if (Test-Path -LiteralPath $old) { Remove-Item -LiteralPath $old -ErrorAction SilentlyContinue }

Write-Host "Done: $Project"
Write-Host 'Open the project in UnigineEditor, it will build the components.'

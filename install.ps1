# Ставит или обновляет плагин в C#-проекте UNIGINE:
#   powershell -ExecutionPolicy Bypass -File install.ps1 "D:\MyProject"
param([Parameter(Mandatory = $true)][string]$Project)
$ErrorActionPreference = 'Stop'

function Stop-Install([string]$Message) {
    Write-Host "Ошибка: $Message" -ForegroundColor Red
    exit 1
}

if (-not (Test-Path -LiteralPath $Project -PathType Container)) { Stop-Install "нет папки $Project" }
$Project = (Resolve-Path -LiteralPath $Project).ProviderPath
foreach ($folder in 'bin', 'data') {
    if (-not (Test-Path -LiteralPath (Join-Path $Project $folder))) { Stop-Install "в $Project нет папки $folder, это не проект UNIGINE" }
}

# Рядом с проектом бывают лишние копии .csproj, настоящий называется как .project.
$all = @(Get-ChildItem -LiteralPath $Project -Filter *.csproj)
$main = @($all | Where-Object { Test-Path -LiteralPath (Join-Path $Project ($_.BaseName + '.project')) })
if ($main.Count -ne 1) { $main = $all }
if ($main.Count -ne 1) { Stop-Install "нужен ровно один .csproj в $Project, найдено: $($main.Count)" }
$csproj = $main[0].FullName
$text = [IO.File]::ReadAllText($csproj)
$group = [regex]::Match($text, '<ItemGroup>(\r?\n)')
$installed = $text -match '<Reference Include="RakeAudio"'
if (-not $installed -and -not $group.Success) { Stop-Install "не понял устройство $csproj" }

$plugin = Join-Path $PSScriptRoot 'plugin'
try {
    Copy-Item (Join-Path $plugin 'bin\*.dll') (Join-Path $Project 'bin') -Force
}
catch { Stop-Install "не удалось заменить DLL, закройте игру и редактор. $($_.Exception.Message)" }

$target = Join-Path $Project 'data\steam_audio'
New-Item -ItemType Directory -Force $target | Out-Null
foreach ($file in Get-ChildItem (Join-Path $plugin 'data\steam_audio') -File) {
    $to = Join-Path $target $file.Name
    # Файлы .meta хранят номера компонентов, по ним их находят миры. Уже существующие не трогаем.
    if ($file.Extension -eq '.meta' -and (Test-Path -LiteralPath $to)) { continue }
    Copy-Item -LiteralPath $file.FullName $to -Force
}

if (-not $installed) {
    $line = $group.Groups[1].Value
    $reference = "`t`t<Reference Include=`"RakeAudio`">$line`t`t`t<HintPath>bin\RakeAudio.dll</HintPath>$line`t`t</Reference>$line"
    $bytes = [IO.File]::ReadAllBytes($csproj)
    $bom = $bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF
    [IO.File]::WriteAllText($csproj, $text.Insert($group.Index + $group.Length, $reference), (New-Object Text.UTF8Encoding $bom))
}
Write-Host "Готово: $csproj"
Write-Host 'Откройте проект в редакторе UNIGINE: он соберёт компоненты сам.'

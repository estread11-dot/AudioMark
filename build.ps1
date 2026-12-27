# Полная сборка AudioMark: тесты ядра, публикация, комплектация, два установщика (редактор и плеер).
# Запуск:  powershell -ExecutionPolicy Bypass -File build.ps1 [-SkipTests]
param([switch]$SkipTests)
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
Set-Location $root

if (-not $SkipTests) {
    dotnet run -c Release --project tests\AudioMark.Tests
    if ($LASTEXITCODE -ne 0) { throw 'Тесты ядра не пройдены' }
}

# Без библиотеки Telegram редактор соберётся, но отправка выпусков работать не будет
if (-not (Test-Path native\win-x64\tdjson.dll)) { throw 'Нет native\win-x64\tdjson.dll — см. native\README.md' }

$pub = Join-Path $root 'build\publish'
if (Test-Path $pub) { Remove-Item $pub -Recurse -Force }
dotnet publish src\AudioMark.App -c Release -r win-x64 --self-contained true -p:PublishReadyToRun=true -p:DebugType=none -o $pub
if ($LASTEXITCODE -ne 0) { throw 'Публикация не удалась' }

# Модуль распознавания речи — отдельная программа со своей средой выполнения (у пользователя .NET может не быть)
dotnet publish src\AudioMark.Transcriber -c Release -r win-x64 --self-contained true -p:DebugType=none -o "$pub\transcriber"
if ($LASTEXITCODE -ne 0) { throw 'Публикация модуля распознавания не удалась' }

# Плеер отрезков: отдельная программа со своим установщиком, в редактор не вкладывается
$pubPlayer = Join-Path $root 'build\publish-player'
if (Test-Path $pubPlayer) { Remove-Item $pubPlayer -Recurse -Force }
dotnet publish src\AudioMark.Player -c Release -r win-x64 --self-contained true -p:DebugType=none -o $pubPlayer
if ($LASTEXITCODE -ne 0) { throw 'Публикация плеера не удалась' }
New-Item -ItemType Directory -Force "$pubPlayer\licenses" | Out-Null
Copy-Item licenses\* "$pubPlayer\licenses"

# FFmpeg: берём установленную на машине сборки копию (gyan.dev, GPL v3)
$ff = (Get-Command ffmpeg.exe).Source
$ffDir = Split-Path $ff
New-Item -ItemType Directory -Force "$pub\ffmpeg" | Out-Null
Copy-Item "$ffDir\ffmpeg.exe", "$ffDir\ffprobe.exe" "$pub\ffmpeg"
New-Item -ItemType Directory -Force "$pub\licenses", "$pub\docs", "$pub\tools" | Out-Null
Copy-Item licenses\* "$pub\licenses"
Copy-Item (Join-Path (Split-Path $ffDir) 'LICENSE') "$pub\licenses\FFmpeg-LICENSE.txt"
Copy-Item (Join-Path (Split-Path $ffDir) 'README.txt') "$pub\licenses\FFmpeg-README.txt"
Copy-Item docs\* "$pub\docs" -Recurse
Set-Content "$pub\tools\ПРОЧТИ.txt" 'Положите сюда yt-dlp.exe, если хотите использовать импорт по ссылке без установки yt-dlp в систему.' -Encoding utf8

$iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw 'Не найден Inno Setup 6 (ISCC.exe)' }
& $iscc /Qp installer\AudioMark.iss
if ($LASTEXITCODE -ne 0) { throw 'Сборка установщика не удалась' }
& $iscc /Qp installer\AudioMarkPlayer.iss
if ($LASTEXITCODE -ne 0) { throw 'Сборка установщика плеера не удалась' }
Get-Item dist\AudioMarkEditor-Setup.exe, dist\AudioMarkPlayer-Setup.exe | Select-Object FullName, @{n='МБ';e={[math]::Round($_.Length/1MB,1)}}

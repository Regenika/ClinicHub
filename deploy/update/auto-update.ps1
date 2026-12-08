# Автообновление ClinicHub на компьютере клиники: новый релиз clinic-v* на GitHub ставится сам, без участия человека.
#
# Ставит тот же архив ClinicHub-Update-<версия>.zip, что и update.cmd вручную (собирает его GitHub, workflow
# «Релиз для клиники»), поэтому на компьютере не нужны ни Git, ни .NET SDK. Релиз появляется после пуша ветки
# release/clinic-v<версия> или тега clinic-v<версия>.
#
# Включить (один раз, от имени администратора; сервер и сайт уже должны быть установлены):
#   powershell -ExecutionPolicy Bypass -File auto-update.ps1 -Register [-Port 8080] [-Hours 21-7]
#     -Hours — ставить обновления только в эти часы (по часам компьютера), например 21-7 — ночью.
#              Без него — в любое время, сервер и сайт недоступны около минуты.
# Выключить:
#   powershell -ExecutionPolicy Bypass -File C:\ClinicHub\Updater\auto-update.ps1 -Unregister
# Приостановить, не выключая: создать файл C:\ClinicHub\Updater\pause.txt (удалить — снова работает).
#
# Как работает: задача Планировщика «ClinicHub Auto-Update» от SYSTEM при включении компьютера и раз в 10 минут
# смотрит релизы на GitHub. Если самый новый релиз clinic-v* ещё не установлен: копия базы (C:\ClinicHub\db\backup.ps1,
# если есть) → api\install.ps1 -Unattended → web\install.ps1 -Unattended → проверка, что сервер и сайт отвечают.
# Подключение к базе, ключи, тексты сайта и журналы установщики сохраняют.
# Если установка релиза не удалась, этот релиз больше не пробуем — ждём следующего (службы запускаются снова).
# Журнал: C:\ClinicHub\Updater\logs. Последние 3 скачанных версии лежат в C:\ClinicHub\Updater\pkg:
# вернуть прошлую — запустить её update.cmd вручную и положить pause.txt, иначе ночью снова встанет новая.
#
# Заменяет прежнее автообновление из исходников (deploy\web\auto-update.ps1, задача «ClinicHub Web Auto-Update»):
# при включении та задача удаляется.

param(
    [switch]$Register,
    [switch]$Unregister,
    [int]$Port = 8080,
    [string]$Hours = ""
)

$ErrorActionPreference = "Stop"
$Root = "C:\ClinicHub\Updater"
$LogDir = Join-Path $Root "logs"
$PkgDir = Join-Path $Root "pkg"
$InstalledFile = Join-Path $Root "installed-release.txt"
$FailedFile = Join-Path $Root "failed-release.txt"
$PortFile = Join-Path $Root "port.txt"
$HoursFile = Join-Path $Root "hours.txt"
$PauseFile = Join-Path $Root "pause.txt"
$ReleasesUrl = "https://api.github.com/repos/Regenika/ClinicHub/releases?per_page=30"
$TaskName = "ClinicHub Auto-Update"
$OldTaskName = "ClinicHub Web Auto-Update"
$ApiService = "ClinicHub API"
$WebService = "ClinicHub Web"

# PowerShell 5.1 по умолчанию не умеет TLS 1.2, а GitHub без него не отвечает.
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
$ProgressPreference = "SilentlyContinue"   # иначе Invoke-WebRequest качает в разы медленнее

function Get-LatestRelease {
    $releases = Invoke-RestMethod -Uri $ReleasesUrl -Headers @{ "User-Agent" = "ClinicHub-Updater"; "Accept" = "application/vnd.github+json" } -TimeoutSec 60
    $releases |
        Where-Object { $_.tag_name -like "clinic-v*" -and -not $_.draft -and -not $_.prerelease } |
        Where-Object { $_.assets | Where-Object { $_.name -like "ClinicHub-Update-*.zip" } } |
        Sort-Object { [DateTime]$_.published_at } -Descending |
        Select-Object -First 1
}

# ── Включение и выключение ───────────────────────────────────────────────────
if ($Register -or $Unregister) {
    $isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)
    if (-not $isAdmin) { throw "Запустите от имени администратора." }

    foreach ($name in $TaskName, $OldTaskName) {
        if (Get-ScheduledTask -TaskName $name -ErrorAction SilentlyContinue) {
            # Сначала остановить идущий запуск, чтобы начатая установка не доделалась уже после выключения.
            Stop-ScheduledTask -TaskName $name -ErrorAction SilentlyContinue
            Unregister-ScheduledTask -TaskName $name -Confirm:$false
        }
    }
    if ($Unregister) {
        Write-Host "Автообновление выключено. Сервер и сайт остаются установленными; папку $Root можно удалить." -ForegroundColor Green
        return
    }

    if (-not (Get-Service $ApiService -ErrorAction SilentlyContinue)) {
        throw "Служба «$ApiService» не установлена. Сначала первая установка (install-clinic.cmd), потом автообновление."
    }
    if ($Hours -and $Hours -notmatch '^\d{1,2}-\d{1,2}$') { throw "Часы укажите так: -Hours 21-7" }

    New-Item -ItemType Directory -Force -Path $Root, $LogDir, $PkgDir | Out-Null
    # Папку меняет только SYSTEM и администраторы: из неё задача запускает скрипты с полными правами.
    & icacls.exe $Root /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" /C /Q | Out-Null
    $self = Join-Path $Root "auto-update.ps1"
    if ($PSCommandPath -ne $self) { Copy-Item $PSCommandPath $self -Force }
    Set-Content $PortFile $Port -Encoding ASCII
    if ($Hours) { Set-Content $HoursFile $Hours -Encoding ASCII } else { Remove-Item $HoursFile -ErrorAction SilentlyContinue }
    # Старое автообновление собирало из исходников; его отметки к релизам не относятся.
    Remove-Item (Join-Path $Root "deployed-commit.txt"), (Join-Path $Root "failed-commit.txt") -ErrorAction SilentlyContinue

    $action = New-ScheduledTaskAction -Execute "powershell.exe" `
        -Argument "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$self`""
    $every10min = New-ScheduledTaskTrigger -Once -At (Get-Date) -RepetitionInterval (New-TimeSpan -Minutes 10)
    $atStartup = New-ScheduledTaskTrigger -AtStartup
    $atStartup.Delay = "PT2M"   # дать сети и службам подняться после перезагрузки
    $settings = New-ScheduledTaskSettingsSet -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Hours 1) `
        -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
    $principal = New-ScheduledTaskPrincipal -UserId "SYSTEM" -LogonType ServiceAccount -RunLevel Highest
    Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $every10min, $atStartup -Settings $settings `
        -Principal $principal -Description "Установка новых релизов ClinicHub (сервер + сайт) с GitHub" -Force | Out-Null

    try {
        $latest = Get-LatestRelease
        $state = if (-not $latest) { "релизов clinic-v* пока нет" }
                 elseif ((Test-Path $InstalledFile) -and (Get-Content $InstalledFile -Raw).Trim() -eq $latest.tag_name) { "$($latest.tag_name) уже установлен" }
                 else { "будет установлен $($latest.tag_name)" }
    } catch { $state = "GitHub сейчас не ответил ($($_.Exception.Message)), задача попробует сама" }
    Start-ScheduledTask -TaskName $TaskName
    $when = if ($Hours) { "в часы $Hours" } else { "в любое время" }
    Write-Host "Автообновление включено: проверка раз в 10 минут, установка $when. Сейчас: $state." -ForegroundColor Green
    Write-Host "Журнал: $LogDir"
    return
}

# ── Проверка и обновление (запускает задача от SYSTEM) ───────────────────────
New-Item -ItemType Directory -Force -Path $LogDir, $PkgDir | Out-Null
$log = Join-Path $LogDir ("update-{0:yyyy-MM-dd}.log" -f (Get-Date))
function Log($text) { Add-Content -Path $log -Value ("{0:yyyy-MM-dd HH:mm:ss} {1}" -f (Get-Date), $text) -Encoding UTF8 }
Get-ChildItem $LogDir -Filter "update-*.log" | Where-Object LastWriteTime -lt (Get-Date).AddDays(-30) | Remove-Item -Force

# Дочерний PowerShell с выводом в журнал: установщики завершаются через exit.
function Run-Script([string]$file, [string[]]$scriptArgs) {
    $outFile = Join-Path $Root "step-output.txt"
    $argLine = @("-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command",
        "`"[Console]::OutputEncoding = [Text.Encoding]::UTF8; & '$file' $($scriptArgs -join ' '); exit `$LASTEXITCODE`"")
    $p = Start-Process powershell.exe -ArgumentList $argLine -Wait -PassThru -NoNewWindow `
        -RedirectStandardOutput $outFile -RedirectStandardError "$outFile.err"
    foreach ($f in $outFile, "$outFile.err") {
        if (Test-Path $f) { Get-Content $f -Encoding UTF8 | Where-Object { $_.Trim() } | ForEach-Object { Log "    $_" } }
    }
    return $p.ExitCode
}

function Test-Url([string]$url) {
    try { $null = Invoke-WebRequest -Uri $url -UseBasicParsing -TimeoutSec 20; return $true } catch { return $false }
}

if (Test-Path $PauseFile) { return }

$tag = $null
try {
    if (-not (Get-Service $ApiService -ErrorAction SilentlyContinue)) { return }   # сервер удалили — обновлять нечего

    $latest = Get-LatestRelease
    if (-not $latest) { return }
    $tag = $latest.tag_name
    $installed = if (Test-Path $InstalledFile) { (Get-Content $InstalledFile -Raw).Trim() } else { "" }
    $failed = if (Test-Path $FailedFile) { (Get-Content $FailedFile -Raw).Trim() } else { "" }
    if ($tag -eq $installed -or $tag -eq $failed) { return }

    if (Test-Path $HoursFile) {
        $h = (Get-Content $HoursFile -Raw).Trim() -split "-"
        $from = [int]$h[0]; $to = [int]$h[1]; $now = (Get-Date).Hour
        $inWindow = if ($from -le $to) { $now -ge $from -and $now -lt $to } else { $now -ge $from -or $now -lt $to }
        if (-not $inWindow) { return }   # дождёмся разрешённых часов, не засоряя журнал
    }

    $port = if (Test-Path $PortFile) { [int](Get-Content $PortFile -Raw).Trim() } else { 8080 }
    $asset = $latest.assets | Where-Object { $_.name -like "ClinicHub-Update-*.zip" } | Select-Object -First 1
    Log "Новый релиз $tag (установлен: $(if ($installed) { $installed } else { 'неизвестно' }))"

    # Скачать и проверить.
    $zip = Join-Path $Root $asset.name
    Invoke-WebRequest -Uri $asset.browser_download_url -OutFile $zip -UseBasicParsing -TimeoutSec 600 `
        -Headers @{ "User-Agent" = "ClinicHub-Updater" }
    if ((Get-Item $zip).Length -ne [long]$asset.size) { throw "архив скачался не целиком" }
    if ($asset.digest -and $asset.digest -like "sha256:*") {
        $hash = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
        if ("sha256:$hash" -ne $asset.digest) { throw "контрольная сумма архива не совпала с GitHub" }
    }
    $pkg = Join-Path $PkgDir $tag
    Remove-Item $pkg -Recurse -Force -ErrorAction SilentlyContinue
    Expand-Archive -Path $zip -DestinationPath $pkg -Force
    Remove-Item $zip -Force
    foreach ($part in "api", "web") {
        if (-not (Test-Path (Join-Path $pkg "$part\install.ps1"))) { throw "в архиве нет $part\install.ps1" }
    }
    $version = if (Test-Path (Join-Path $pkg "VERSION.txt")) { (Get-Content (Join-Path $pkg "VERSION.txt") -Raw).Trim() } else { $tag }
    Log "Скачан: $version"

    # Копия базы перед обновлением: новая версия может менять схему. Без копии не обновляем — попробуем в следующий раз.
    $backupScript = "C:\ClinicHub\db\backup.ps1"
    if (Test-Path $backupScript) {
        Log "Копия базы"
        if ((Run-Script $backupScript @()) -ne 0) {
            $tag = $null   # не помечать релиз неудачным: дело не в нём
            throw "копия базы не удалась — обновление не начато, попробую через 10 минут"
        }
    }

    # Пока качали, автообновление могли выключить или приостановить.
    if ((Test-Path $PauseFile) -or -not (Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue)) {
        Log "Автообновление выключено или приостановлено — устанавливать не буду."
        return
    }

    Log "Устанавливаю сервер"
    if ((Run-Script (Join-Path $pkg "api\install.ps1") @("-Unattended")) -ne 0) { throw "установка сервера не удалась (подробности выше)" }
    Log "Устанавливаю сайт"
    if ((Run-Script (Join-Path $pkg "web\install.ps1") @("-Port", $port, "-Unattended")) -ne 0) { throw "установка сайта не удалась (подробности выше)" }
    Set-Content $InstalledFile $tag -Encoding ASCII
    Remove-Item $FailedFile -ErrorAction SilentlyContinue

    # Проверка: сервер и сайт отвечают (до 2 минут — миграции базы при запуске).
    $apiOk = $false; $webOk = $false
    for ($i = 0; $i -lt 12 -and -not ($apiOk -and $webOk); $i++) {
        Start-Sleep -Seconds 10
        if (-not $apiOk) { $apiOk = Test-Url "http://localhost:5112/api/health" }
        if (-not $webOk) { $webOk = Test-Url "http://localhost:$port/" }
    }
    if ($apiOk -and $webOk) { Log "Готово: установлен $tag, сервер и сайт отвечают" }
    else { Log "ВНИМАНИЕ: установлен $tag, но не отвечает: $(@(if (-not $apiOk) { 'сервер (5112)' }; if (-not $webOk) { "сайт ($port)" }) -join ', ')" }

    # Следующий запуск — версией этого скрипта из релиза, если она там есть.
    $newScript = Join-Path $pkg "auto-update.ps1"
    if (Test-Path $newScript) { Copy-Item $newScript (Join-Path $Root "auto-update.ps1") -Force }

    # Хранить 3 последние версии — для ручного отката.
    Get-ChildItem $PkgDir -Directory | Sort-Object LastWriteTime -Descending | Select-Object -Skip 3 |
        Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
} catch {
    Log "ОШИБКА: $($_.Exception.Message)"
    if ($tag) { Set-Content $FailedFile $tag -Encoding ASCII }
    # Службы могли остаться остановленными посреди установки — пусть работает то, что есть.
    foreach ($name in $ApiService, $WebService) {
        $svc = Get-Service $name -ErrorAction SilentlyContinue
        if ($svc -and $svc.Status -ne "Running") { Start-Service $name -ErrorAction SilentlyContinue }
    }
    exit 1
}

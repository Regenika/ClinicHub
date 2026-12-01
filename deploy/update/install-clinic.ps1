# Установка ClinicHub на компьютер клиники С БАЗОЙ НА ЭТОМ ЖЕ КОМПЬЮТЕРЕ (ADR-0014):
#   1) PostgreSQL 17 (если ещё нет) — служба Windows, слушает только localhost;
#   2) база clinichub и пользователь clinichub со случайным паролем (его никто не вводит и не видит);
#   3) сервер (api\install.ps1) и сайт (web\install.ps1) с этим подключением;
#   4) ночной бэкап базы в C:\ClinicHub\Backups (14 последних копий).
# Повторный запуск безопасен: базу не трогает, пароль пользователя clinichub меняет и раздаёт серверу и сайту заново.
# Запуск: двойной клик по install-clinic.cmd. Обновление уже установленного — update.cmd.

$ErrorActionPreference = "Stop"
$PSNativeCommandArgumentPassing = "Legacy"

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    Start-Process powershell.exe -Verb RunAs -ArgumentList @("-NoProfile", "-ExecutionPolicy", "Bypass", "-File", "`"$PSCommandPath`"")
    return
}

function Step($text) { Write-Host ""; Write-Host "==> $text" -ForegroundColor Cyan }
function Done([string]$text, [string]$color) {
    Write-Host ""
    Write-Host $text -ForegroundColor $color
    Read-Host "Нажмите Enter, чтобы закрыть окно"
}
function Fail([string]$text) { Done $text Red; exit 1 }
function Plain([Security.SecureString]$s) {
    [Runtime.InteropServices.Marshal]::PtrToStringAuto([Runtime.InteropServices.Marshal]::SecureStringToBSTR($s))
}
function RandomSecret([int]$length) {
    $chars = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789".ToCharArray()
    $bytes = New-Object byte[] $length
    [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    -join ($bytes | ForEach-Object { $chars[$_ % $chars.Length] })
}
function Find-Psql {
    Get-ChildItem "C:\Program Files\PostgreSQL\*\bin\psql.exe" -ErrorAction SilentlyContinue |
        Sort-Object { [int]($_.Directory.Parent.Name -replace '\D', '') } -Descending | Select-Object -First 1
}

$version = if (Test-Path (Join-Path $PSScriptRoot "VERSION.txt")) { (Get-Content (Join-Path $PSScriptRoot "VERSION.txt") -Raw).Trim() } else { "?" }
Write-Host "Установка ClinicHub $version с базой PostgreSQL на этом компьютере" -ForegroundColor Green

# ── 1. PostgreSQL ────────────────────────────────────────────────────────────
Step "PostgreSQL"
$psql = Find-Psql
if (-not $psql) {
    Write-Host "PostgreSQL не установлен — поставлю версию 17 через winget."
    Write-Host "Придумайте пароль суперпользователя postgres и сохраните его у себя (в менеджере паролей)."
    Write-Host "Он нужен только администратору базы; сервер и сайт ClinicHub работают под своим пользователем."
    $p1 = Plain (Read-Host "Пароль postgres" -AsSecureString)
    $p2 = Plain (Read-Host "Ещё раз" -AsSecureString)
    if ($p1 -ne $p2) { Fail "Пароли не совпали. Запустите install-clinic.cmd ещё раз." }
    if ($p1.Length -lt 10) { Fail "Пароль короче 10 символов. Запустите install-clinic.cmd ещё раз." }
    if ($p1 -match '"') { Fail "В пароле не должно быть двойных кавычек. Запустите install-clinic.cmd ещё раз." }
    $superPassword = $p1
    if (-not (Get-Command winget -ErrorAction SilentlyContinue)) {
        Fail "Нет winget. Поставьте PostgreSQL 17 вручную с postgresql.org (компоненты: сервер и утилиты командной строки, порт 5432) и запустите install-clinic.cmd снова."
    }
    $override = "--mode unattended --unattendedmodeui none --superpassword `"$superPassword`" --serverport 5432 --enable-components server,commandlinetools"
    & winget install --id PostgreSQL.PostgreSQL.17 --exact --silent --accept-package-agreements --accept-source-agreements --override $override
    $psql = Find-Psql
    if (-not $psql) { Fail "PostgreSQL не установился (winget вернул $LASTEXITCODE). Поставьте его вручную и запустите install-clinic.cmd снова." }
    Write-Host "PostgreSQL установлен: $($psql.Directory.Parent.FullName)" -ForegroundColor Green
} else {
    Write-Host "PostgreSQL уже есть: $($psql.Directory.Parent.FullName)"
    $superPassword = Plain (Read-Host "Пароль суперпользователя postgres" -AsSecureString)
}
$bin = $psql.Directory.FullName
$pgDump = Join-Path $bin "pg_dump.exe"

$env:PGPASSWORD = $superPassword
$env:PGCLIENTENCODING = "UTF8"
function Sql([string]$query, [string]$db = "postgres") {
    $out = & $psql.FullName -h localhost -p 5432 -U postgres -d $db -v ON_ERROR_STOP=1 -tAc $query 2>&1
    if ($LASTEXITCODE -ne 0) { throw ($out | Out-String).Trim() }
    return ($out | Out-String).Trim()
}
try { $null = Sql "select 1" } catch { Remove-Item Env:PGPASSWORD; Fail "Не удалось войти в PostgreSQL как postgres: $_" }

# Только этот компьютер: сервер и сайт ходят в базу по localhost, наружу базу не показываем.
$listen = Sql "show listen_addresses"
if ($listen -ne "localhost") {
    Write-Host "Сейчас PostgreSQL слушает «$listen» — ограничиваю localhost."
    $null = Sql "ALTER SYSTEM SET listen_addresses = 'localhost'"
    $svc = Get-Service -Name "postgresql*" | Select-Object -First 1
    if ($svc) { Restart-Service $svc.Name -Force; Start-Sleep -Seconds 5 }
}

# ── 2. База и пользователь ───────────────────────────────────────────────────
Step "База clinichub"
$dbPassword = RandomSecret 32
if ((Sql "select count(*) from pg_roles where rolname = 'clinichub'") -eq "1") {
    $null = Sql "ALTER ROLE clinichub WITH LOGIN PASSWORD '$dbPassword'"
    Write-Host "Пользователь clinichub есть — выдал ему новый пароль."
} else {
    $null = Sql "CREATE ROLE clinichub WITH LOGIN PASSWORD '$dbPassword'"
    Write-Host "Создан пользователь clinichub."
}
if ((Sql "select count(*) from pg_database where datname = 'clinichub'") -eq "1") {
    Write-Host "База clinichub уже есть — данные не трогаю."
} else {
    $null = Sql "CREATE DATABASE clinichub OWNER clinichub ENCODING 'UTF8' TEMPLATE template0"
    Write-Host "Создана база clinichub."
}
Remove-Item Env:PGPASSWORD
$superPassword = $null
$connectionString = "Host=localhost;Port=5432;Database=clinichub;Username=clinichub;Password=$dbPassword"

# ── 3. Бэкап ─────────────────────────────────────────────────────────────────
Step "Ночной бэкап базы"
$dbDir = "C:\ClinicHub\db"
$backupDir = "C:\ClinicHub\Backups"
New-Item -ItemType Directory -Force -Path $dbDir, $backupDir | Out-Null
foreach ($dir in $dbDir, $backupDir) {
    # Только SYSTEM и администраторы: там пароль базы и копии персональных данных.
    & icacls.exe $dir /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" /C /Q | Out-Null
}
$pgpass = Join-Path $dbDir "pgpass.conf"
[IO.File]::WriteAllText($pgpass, "localhost:5432:clinichub:clinichub:$dbPassword`n", (New-Object Text.UTF8Encoding($false)))
$backupScript = Join-Path $dbDir "backup.ps1"
@"
# Ночной бэкап базы ClinicHub (создан install-clinic.ps1). Хранит 14 последних копий.
`$env:PGPASSFILE = '$pgpass'
`$file = Join-Path '$backupDir' ("clinichub-" + (Get-Date -Format "yyyy-MM-dd_HHmm") + ".dump")
& '$pgDump' -h localhost -p 5432 -U clinichub -d clinichub -Fc -f `$file
if (`$LASTEXITCODE -ne 0) { Write-EventLog -LogName Application -Source "ClinicHub.Api" -EntryType Error -EventId 4001 -Message "Бэкап базы ClinicHub не удался (pg_dump `$LASTEXITCODE)" -ErrorAction SilentlyContinue; exit 1 }
Get-ChildItem '$backupDir' -Filter "clinichub-*.dump" | Sort-Object LastWriteTime -Descending | Select-Object -Skip 14 | Remove-Item -Force
"@ | Set-Content -Path $backupScript -Encoding UTF8
$action = New-ScheduledTaskAction -Execute "powershell.exe" -Argument "-NoProfile -ExecutionPolicy Bypass -File `"$backupScript`""
$trigger = New-ScheduledTaskTrigger -Daily -At 3:30am
$principal = New-ScheduledTaskPrincipal -UserId "SYSTEM" -LogonType ServiceAccount -RunLevel Highest
$settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -ExecutionTimeLimit (New-TimeSpan -Hours 2)
Register-ScheduledTask -TaskName "ClinicHub backup" -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null
Write-Host "Задача «ClinicHub backup»: каждую ночь в 3:30, копии в $backupDir."

# ── 4. Сервер и сайт ─────────────────────────────────────────────────────────
Step "Сервер ClinicHub"
& powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot "api\install.ps1") -ConnectionString $connectionString
if ($LASTEXITCODE -ne 0) { Fail "Установка сервера не удалась (код $LASTEXITCODE). База и бэкап уже настроены — запустите install-clinic.cmd ещё раз." }

Step "Сайт ClinicHub"
& powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot "web\install.ps1") -Unattended
if ($LASTEXITCODE -ne 0) { Fail "Установка сайта не удалась (код $LASTEXITCODE)." }
# Папка config сайта уже закрыта установщиком (служба и администраторы). Сайт зашифрует файл при запуске и удалит его.
$webConfig = "C:\ClinicHub\Web\config"
New-Item -ItemType Directory -Force -Path $webConfig | Out-Null
[IO.File]::WriteAllText((Join-Path $webConfig "db-connection.txt"), $connectionString, (New-Object Text.UTF8Encoding($false)))
Remove-Item (Join-Path $webConfig "db-connection.dat") -ErrorAction SilentlyContinue
Restart-Service -Name "ClinicHub Web" -Force -ErrorAction SilentlyContinue
$dbPassword = $null; $connectionString = $null

# ── Проверка ─────────────────────────────────────────────────────────────────
Step "Проверка"
Start-Sleep -Seconds 15
$ok = $true
try {
    $health = Invoke-RestMethod -Uri "http://localhost:5112/api/health" -TimeoutSec 30
    Write-Host "Сервер: $($health.status), база: $($health.database)"
} catch { Write-Host "Сервер пока не ответил на http://localhost:5112/api/health" -ForegroundColor Yellow; $ok = $false }
try {
    $null = Invoke-WebRequest -Uri "http://localhost:8080/" -UseBasicParsing -TimeoutSec 60
    Write-Host "Сайт: открывается"
} catch { Write-Host "Сайт пока не открылся на http://localhost:8080" -ForegroundColor Yellow; $ok = $false }

if ($ok) {
    Done "Готово. Админка: http://localhost:8080/admin. Бэкапы: $backupDir." Green
} else {
    Done "Установлено, но проверка не прошла — подождите минуту и откройте http://localhost:8080. Журналы: C:\ClinicHub\Api\logs, C:\ClinicHub\Web\logs." Yellow
}

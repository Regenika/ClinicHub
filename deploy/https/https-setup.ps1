# HTTPS для сайта ClinicHub на компьютере клиники: бесплатный сертификат Let's Encrypt на свой домен (например, regenika.valsot.ru).
#
# Включить (один раз, от имени администратора):
#   powershell -ExecutionPolicy Bypass -File https-setup.ps1 -Domain regenika.valsot.ru [-HttpsPort 8443] [-AllowExternalAdmin]
# Перед этим: A-запись домена → внешний IP клиники; в reg.ru включён API (альтернативный пароль, разрешённый IP);
# на роутере внешний порт → этот компьютер, порт 8443.
# Выключить HTTPS (сайт останется на http://*:8080):
#   powershell -ExecutionPolicy Bypass -File C:\ClinicHub\Certs\https-setup.ps1 -Remove
#
# Как работает:
#   - сертификат выдаёт Let's Encrypt через проверку DNS (Posh-ACME, плагин Regru): TXT-запись ставится через API reg.ru,
#     открывать порты не нужно. Окно один раз спросит логин и альтернативный пароль API reg.ru;
#   - сайт слушает http://*:8080 (сеть клиники) и https://*:8443 (наружу через проброс на роутере);
#     настройки — переменные окружения службы «ClinicHub Web», их не трогают ни установщик, ни автообновление;
#   - задача Планировщика «ClinicHub HTTPS Renew» от SYSTEM каждую ночь в 4:15 и при запуске компьютера
#     продлевает сертификат, когда до конца срока остаётся меньше 30 дней, и перезапускает сайт (около 10 секунд).
# Журнал: C:\ClinicHub\Certs\logs.

param(
    [string]$Domain,
    [int]$HttpsPort = 8443,
    [int]$HttpPort = 8080,
    [switch]$AllowExternalAdmin,
    [switch]$Renew,
    [switch]$Remove
)

$ErrorActionPreference = "Stop"
$Root = "C:\ClinicHub\Certs"
$AcmeHome = Join-Path $Root "acme"
$Pfx = Join-Path $Root "site.pfx"
$LogDir = Join-Path $Root "logs"
$DomainFile = Join-Path $Root "domain.txt"
$ServiceName = "ClinicHub Web"
$ServiceKey = "HKLM:\SYSTEM\CurrentControlSet\Services\ClinicHub Web"
$TaskName = "ClinicHub HTTPS Renew"
$FirewallRule = "ClinicHub Web HTTPS"
$AcmeFirewallRule = "ClinicHub HTTPS ACME (порт 80)"
$LocalServiceSid = "*S-1-5-19"
$OurVars = "Kestrel__Endpoints__Http__Url", "Kestrel__Endpoints__Https__Url", "Kestrel__Endpoints__Https__Certificate__Path", "Admin__AllowExternal"

[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
$env:POSHACME_HOME = $AcmeHome

New-Item -ItemType Directory -Force -Path $LogDir | Out-Null
$log = Join-Path $LogDir ("https-{0:yyyy-MM}.log" -f (Get-Date))
function Log($text) {
    $line = "{0:yyyy-MM-dd HH:mm:ss} {1}" -f (Get-Date), $text
    Add-Content -Path $log -Value $line -Encoding UTF8
    Write-Host $text
}
# Любая необработанная ошибка — в журнал, а не только на экран.
trap { Log "ОШИБКА: $($_.Exception.Message)"; break }

function Get-ServiceEnv {
    $v = (Get-ItemProperty $ServiceKey -Name Environment -ErrorAction SilentlyContinue).Environment
    if ($v) { @($v) } else { @() }
}
function Set-ServiceEnv([hashtable]$values) {
    # Чужие переменные службы сохраняем, свои — заменяем.
    $keep = Get-ServiceEnv | Where-Object { ($_ -split "=", 2)[0] -notin $OurVars }
    $new = @($keep) + @($values.GetEnumerator() | Sort-Object Name | ForEach-Object { "$($_.Name)=$($_.Value)" })
    if ($new.Count -eq 0) { Remove-ItemProperty $ServiceKey -Name Environment -ErrorAction SilentlyContinue }
    else { New-ItemProperty -Path $ServiceKey -Name Environment -PropertyType MultiString -Value $new -Force | Out-Null }
}

# Сертификат из Posh-ACME → site.pfx без пароля (пароль в переменных службы прочитал бы любой пользователь),
# зато файл читают только SYSTEM, администраторы и служба сайта (LOCAL SERVICE).
function Export-SiteCert($paCert) {
    $flags = [Security.Cryptography.X509Certificates.X509KeyStorageFlags]::Exportable -bor
             [Security.Cryptography.X509Certificates.X509KeyStorageFlags]::EphemeralKeySet
    $col = New-Object Security.Cryptography.X509Certificates.X509Certificate2Collection
    $col.Import($paCert.PfxFullChain, $paCert.PfxPass, $flags)
    $bytes = $col.Export([Security.Cryptography.X509Certificates.X509ContentType]::Pfx)
    $tmp = "$Pfx.new"
    [IO.File]::WriteAllBytes($tmp, $bytes)
    & icacls.exe $tmp /inheritance:r /grant:r "*S-1-5-18:F" "*S-1-5-32-544:F" "${LocalServiceSid}:R" /C /Q | Out-Null
    Move-Item $tmp $Pfx -Force
    & icacls.exe $Pfx /inheritance:r /grant:r "*S-1-5-18:F" "*S-1-5-32-544:F" "${LocalServiceSid}:R" /C /Q | Out-Null
}

function Restart-Site {
    Restart-Service $ServiceName
    Start-Sleep -Seconds 10
    $ok = $true
    try { $null = Invoke-WebRequest "http://localhost:$HttpPort/" -UseBasicParsing -TimeoutSec 30 } catch { $ok = $false; Log "ВНИМАНИЕ: http://localhost:$HttpPort/ не ответил: $($_.Exception.Message)" }
    return $ok
}

# ── Ночное продление (запускает задача от SYSTEM) ────────────────────────────
if ($Renew) {
    try {
        Import-Module Posh-ACME
        $cert = Submit-Renewal -WarningAction SilentlyContinue   # ничего не делает, пока до продления далеко
        if ($cert) {
            Export-SiteCert $cert
            Log "Сертификат продлён до $($cert.NotAfter.ToString('yyyy-MM-dd')), перезапускаю сайт"
            $null = Restart-Site
        }
        Get-ChildItem $LogDir -Filter "https-*.log" | Where-Object LastWriteTime -lt (Get-Date).AddMonths(-6) | Remove-Item -Force
    } catch {
        Log "ОШИБКА продления: $($_.Exception.Message)"
        exit 1
    }
    return
}

$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
    [Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) { throw "Запустите от имени администратора." }
if (-not (Get-Service $ServiceName -ErrorAction SilentlyContinue)) { throw "Служба «$ServiceName» не установлена." }

# ── Выключение ───────────────────────────────────────────────────────────────
if ($Remove) {
    if (Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue) { Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false }
    Get-NetFirewallRule -DisplayName $FirewallRule, $AcmeFirewallRule -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    Set-ServiceEnv @{}
    $null = Restart-Site
    Log "HTTPS выключен, сайт снова только на http://*:$HttpPort. Сертификат и учётная запись Let's Encrypt остались в $Root."
    return
}

if (-not $Domain) { throw "Укажите домен: -Domain regenika.valsot.ru" }
$Domain = $Domain.Trim().ToLowerInvariant()
if ($Domain -notmatch '^([a-z0-9-]+\.)+[a-z]{2,}$') { throw "Не похоже на домен: $Domain" }

New-Item -ItemType Directory -Force -Path $Root, $AcmeHome | Out-Null
# В папке — ключи сертификата и учётной записи: только SYSTEM и администраторы (site.pfx отдельно читает служба).
& icacls.exe $Root /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" /C /Q | Out-Null
$self = Join-Path $Root "https-setup.ps1"
if ($PSCommandPath -ne $self) { Copy-Item $PSCommandPath $self -Force }

# 1. Posh-ACME для всех пользователей (задача продления работает от SYSTEM).
if (-not (Get-Module -ListAvailable Posh-ACME)) {
    Log "Ставлю модуль Posh-ACME из PowerShell Gallery"
    if (-not (Get-PackageProvider -ListAvailable -Name NuGet -ErrorAction SilentlyContinue | Where-Object Version -ge "2.8.5.201")) {
        Install-PackageProvider -Name NuGet -MinimumVersion 2.8.5.201 -Force -Scope AllUsers | Out-Null
    }
    Install-Module Posh-ACME -Scope AllUsers -Force -AllowClobber
}
Import-Module Posh-ACME

# 2. Сертификат.
$ip = (Resolve-DnsName $Domain -Type A -Server 1.1.1.1 -ErrorAction SilentlyContinue | Where-Object Type -eq "A" | Select-Object -First 1).IPAddress
Log "Домен $Domain указывает на $(if ($ip) { $ip } else { '(адрес не найден)' })"
Set-PAServer LE_PROD
# Проверка через DNS: Posh-ACME ставит TXT-запись _acme-challenge в DNS reg.ru через их API.
# В reg.ru: Настройки API → альтернативный пароль и разрешённый IP — тот, с которого этот компьютер выходит в интернет.
Get-NetFirewallRule -DisplayName $AcmeFirewallRule -ErrorAction SilentlyContinue | Remove-NetFirewallRule
$credFile = Join-Path $Root "regru.cred"
# На чистой установке учётной записи ACME ещё нет, и Get-PACertificate тогда бросает ошибку.
$cert = $null
if (Get-PAAccount) { $cert = Get-PACertificate $Domain -ErrorAction SilentlyContinue }
if (-not $cert) {
    $login = Read-Host "Логин reg.ru"
    $pass = Read-Host "Альтернативный пароль API reg.ru (не пароль от кабинета)" -AsSecureString
    if (-not $login -or $pass.Length -eq 0) { throw "Логин или пароль reg.ru не введены." }
    $cred = New-Object System.Management.Automation.PSCredential ($login.Trim(), $pass)
    Log "Запрашиваю сертификат Let's Encrypt для $Domain (проверка через DNS reg.ru, 2–5 минут)"
    # Posh-ACME сохраняет данные плагина зашифрованными в своей папке — их и использует ночное продление.
    $cert = New-PACertificate $Domain -AcceptTOS -Plugin Regru -PluginArgs @{ RegRuCredential = $cred } -DnsSleep 180 -Force
    if (-not $cert) { throw "Let's Encrypt не выдал сертификат (подробности выше). Проверьте настройки API в reg.ru." }
} else {
    Log "Сертификат уже есть, до $($cert.NotAfter.ToString('yyyy-MM-dd'))"
}
Export-SiteCert $cert
Set-Content $DomainFile $Domain -Encoding ASCII

# 3. Порт: закрепить за сайтом (иначе Hyper-V/WSL могут занять после перезагрузки) и открыть в брандмауэре.
$reserved = $false
foreach ($line in (& netsh.exe int ipv4 show excludedportrange protocol=tcp)) {
    if ($line -match '^\s*(\d+)\s+(\d+)') { if ($HttpsPort -ge [int]$Matches[1] -and $HttpsPort -le [int]$Matches[2]) { $reserved = $true } }
}
if (-not $reserved) {
    foreach ($f in "ipv4", "ipv6") { & netsh.exe int $f add excludedportrange protocol=tcp startport=$HttpsPort numberofports=1 store=persistent 2>&1 | Out-Null }
}
Get-NetFirewallRule -DisplayName $FirewallRule -ErrorAction SilentlyContinue | Remove-NetFirewallRule
# Наружу через проброс на роутере: адрес источника — любой интернет-адрес.
New-NetFirewallRule -DisplayName $FirewallRule -Direction Inbound -Protocol TCP -LocalPort $HttpsPort `
    -Action Allow -Profile Private, Domain -RemoteAddress Any | Out-Null
$profile = (Get-NetConnectionProfile | Select-Object -First 1).NetworkCategory
if ($profile -eq "Public") { Log "ВНИМАНИЕ: сеть Windows отмечена как общественная — брандмауэр не пустит снаружи. Отметьте её как частную." }

# 4. Сайт: HTTP для сети клиники + HTTPS с сертификатом.
$vars = @{
    "Kestrel__Endpoints__Http__Url" = "http://*:$HttpPort"
    "Kestrel__Endpoints__Https__Url" = "https://*:$HttpsPort"
    "Kestrel__Endpoints__Https__Certificate__Path" = $Pfx
}
if ($AllowExternalAdmin) { $vars["Admin__AllowExternal"] = "true" }
else {
    $prev = Get-ServiceEnv | Where-Object { $_ -eq "Admin__AllowExternal=true" }
    if ($prev) { $vars["Admin__AllowExternal"] = "true" }
}
Set-ServiceEnv $vars
Log "Перезапускаю сайт"
$httpOk = Restart-Site
$httpsOk = $true
try {
    # Здесь проверяем только, что сайт отвечает по HTTPS: имя в сертификате — домен, а не localhost.
    [Net.ServicePointManager]::ServerCertificateValidationCallback = { $true }
    $req = [Net.HttpWebRequest]::Create("https://localhost:$HttpsPort/")
    $req.Timeout = 30000
    $null = $req.GetResponse()
} catch [Net.WebException] {
    if (-not $_.Exception.Response) { $httpsOk = $false; Log "ВНИМАНИЕ: https на порту $HttpsPort не ответил: $($_.Exception.Message)" }
}
if (-not ($httpOk -and $httpsOk)) {
    Log "Сайт не поднялся с HTTPS — возвращаю прежние настройки."
    Set-ServiceEnv @{}
    if ($AllowExternalAdmin -or $prev) { Set-ServiceEnv @{ "Admin__AllowExternal" = "true" } }
    $null = Restart-Site
    throw "HTTPS не включён. Журнал сайта: C:\ClinicHub\Web\logs."
}

# 5. Ночное продление.
$action = New-ScheduledTaskAction -Execute "powershell.exe" `
    -Argument "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File `"$self`" -Renew -HttpPort $HttpPort"
$nightly = New-ScheduledTaskTrigger -Daily -At "04:15"
$atStartup = New-ScheduledTaskTrigger -AtStartup
$atStartup.Delay = "PT5M"
$settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -ExecutionTimeLimit (New-TimeSpan -Minutes 30) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
$principal = New-ScheduledTaskPrincipal -UserId "SYSTEM" -LogonType ServiceAccount -RunLevel Highest
Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $nightly, $atStartup -Settings $settings -Principal $principal `
    -Description "Продление сертификата HTTPS сайта ClinicHub ($Domain)" -Force | Out-Null
# Задача от SYSTEM должна видеть ту же папку Posh-ACME.
[Environment]::SetEnvironmentVariable("POSHACME_HOME", $AcmeHome, "Machine")

Log "Готово: https://${Domain}:<внешний порт>/ → этот компьютер, порт $HttpsPort. Сертификат до $($cert.NotAfter.ToString('yyyy-MM-dd')), продление — каждую ночь."

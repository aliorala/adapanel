param(
    [string]$ExecutablePath = "C:\Program Files\AdaPanel\AdaPanel.Api.exe",
    [string]$ServiceName = "AdaPanel",
    [string]$Urls = "",
    [int]$PreferredHttpsPort = 0,
    # Yalniz testler icin: fonksiyonlari tanimlar, servise DOKUNMAZ.
    [switch]$DefineFunctionsOnly
)

$ErrorActionPreference = "Stop"

# SERVIS KOMUT SATIRI: yukseltmede yoneticinin degistirdigi adres/argumanlar KORUNUR (madde 71).
#
# ESKI HAL: guncelleme yolu ImagePath'i her seferinde yalniz `--urls https://0.0.0.0:<port>` ve
# `--Panel:PreferredHttpsPort` ile YENIDEN YAZIYORDU. Yonetici servisi http'ye ya da yalniz yerel adrese
# aldiysa, ek bir `--Panel:*` argumani ya da ikinci bir adres eklediyse her yukseltmede sessizce kayboluyordu
# (canlida 8890 + https bu yuzden bozulabilirdi). Simdi mevcut argumanlarin TAMAMI aynen tutulur; yalnizca
# EKSIK olan iki gerekli arguman (`--urls`, `PreferredHttpsPort`) kurulumun verdigi degerle tamamlanir.
function Get-ExistingServiceArguments {
    param([string]$ImagePath)
    if ([string]::IsNullOrWhiteSpace($ImagePath)) { return "" }
    $text = $ImagePath.Trim()
    if ($text.StartsWith('"')) {
        $close = $text.IndexOf('"', 1)
        if ($close -lt 0) { return "" }
        return $text.Substring($close + 1).Trim()
    }
    # Tirnaksiz yol (bosluk iceren "Program Files" dahil): arguman, ilk ".exe" ifadesinden sonra baslar.
    $exe = $text.IndexOf(".exe", [System.StringComparison]::OrdinalIgnoreCase)
    if ($exe -lt 0) { return "" }
    return $text.Substring($exe + 4).Trim()
}

function Get-PanelServiceBinaryPath {
    param(
        [string]$ResolvedExecutable,
        [string]$Urls,
        [int]$PreferredHttpsPort,
        [string]$ExistingImagePath = ""
    )
    $existingArguments = Get-ExistingServiceArguments -ImagePath $ExistingImagePath
    $parts = New-Object System.Collections.Generic.List[string]
    if (-not [string]::IsNullOrWhiteSpace($Urls) -and $existingArguments -notmatch '(^|\s)--urls([\s=]|$)') {
        $parts.Add(('--urls "{0}"' -f $Urls.Trim()))
    }
    if (-not [string]::IsNullOrWhiteSpace($existingArguments)) {
        $parts.Add($existingArguments)
    }
    if ($PreferredHttpsPort -gt 0 -and $existingArguments -notmatch '(^|\s)--Panel:PreferredHttpsPort([\s=]|$)') {
        $parts.Add(('--Panel:PreferredHttpsPort "{0}"' -f $PreferredHttpsPort))
    }
    return ('"{0}" {1}' -f $ResolvedExecutable, ($parts -join " ")).Trim()
}

if ($DefineFunctionsOnly) { return }

$resolvedExecutable = (Resolve-Path -Path $ExecutablePath -ErrorAction Stop).Path

$existing = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($existing) {
    # GUNCELLEME YOLU: servisi SILME. 'sc delete' acik bir handle varsa servisi "silinmek uzere
    # isaretli" durumda birakir -> New-Service basarisiz olur -> kurulum servis BASLATILMADAN yarim
    # kalir (panel olu kalir). Yerinde yeniden yapilandirmak (ImagePath guncelle) bu tuzagi tamamen
    # ortadan kaldirir; Plesk/ISPConfig de guncellemede reconfigure eder.
    Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
    for ($wait = 0; $wait -lt 30; $wait++) {
        $existing.Refresh()
        if ($existing.Status -eq "Stopped") { break }
        Start-Sleep -Milliseconds 500
    }

    $existingImagePath = (Get-ItemProperty -Path "HKLM:\SYSTEM\CurrentControlSet\Services\$ServiceName" -Name ImagePath -ErrorAction Stop).ImagePath
    $binaryPath = Get-PanelServiceBinaryPath -ResolvedExecutable $resolvedExecutable -Urls $Urls -PreferredHttpsPort $PreferredHttpsPort -ExistingImagePath $existingImagePath
    Set-ItemProperty -Path "HKLM:\SYSTEM\CurrentControlSet\Services\$ServiceName" -Name ImagePath -Value $binaryPath
    Set-Service -Name $ServiceName -StartupType Automatic
} else {
    $binaryPath = Get-PanelServiceBinaryPath -ResolvedExecutable $resolvedExecutable -Urls $Urls -PreferredHttpsPort $PreferredHttpsPort
    New-Service -Name $ServiceName -BinaryPathName $binaryPath -DisplayName $ServiceName -StartupType Automatic -ErrorAction Stop | Out-Null
}

# Cokme durumunda Windows servisi kendisi yeniden baslatsin (5sn/10sn/30sn) -> panel olu kalmasin.
& sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/10000/restart/30000 | Out-Null

# BASLATMA: eski surec portu (8890) veya dosya kilidini hemen birakmamis olabilir -> tekrar dene.
for ($attempt = 1; $attempt -le 6; $attempt++) {
    try {
        Start-Service -Name $ServiceName -ErrorAction Stop
        break
    } catch {
        if ($attempt -eq 6) {
            throw "Service '$ServiceName' could not be started after $attempt attempts: $($_.Exception.Message)"
        }
        Start-Sleep -Seconds 5
    }
}

Write-Host "Service '$ServiceName' configured and started."

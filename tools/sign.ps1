# sign.ps1 — подпись Authenticode файлов лаунчера и установщика.
#
# Использование (CI или локально):
#   powershell -File tools/sign.ps1 -CertFile cert.pfx -CertPassword '***' `
#     -Files 'bin\...\publish\KVANTLauncher.exe','Installer\KVANT_Launcher_Setup.exe'
#
# Пароль можно не передавать: берётся из переменной окружения SIGN_CERT_PASSWORD.
# Если -CertFile не указан — подпись берётся из хранилища CurrentUser\My по -CertSubject
# (так работает тестовый самоподписанный сертификат; настоящий pfx из GitHub Secrets).
#
# После подписи каждый файл ОБЯЗАТЕЛЬНО проверяется signtool verify —
# упавшая проверка = неподписанный релиз = exit 1.

param(
    [string]$CertFile,
    [string]$CertPassword = $env:SIGN_CERT_PASSWORD,
    [string]$CertSubject = 'CN=KVANT Launcher',
    [string]$TimestampUrl = 'http://timestamp.digicert.com',
    [Parameter(Mandatory = $true)][string[]]$Files,
    [string]$Description = 'KVANT Launcher'
)

$ErrorActionPreference = 'Stop'

function Find-SignTool {
    # 1. Локально добытый из NuGet Microsoft.Windows.SDK.BuildTools (см. комментарий ниже)
    $local = Join-Path $env:LOCALAPPDATA 'KVANTLauncher\tools\signtool.exe'
    if (Test-Path $local) { return $local }
    # 2. Windows SDK (на GitHub windows-latest всегда установлен)
    $kits = Get-ChildItem @(
        "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\signtool.exe",
        "$env:ProgramFiles\Windows Kits\10\bin\*\x64\signtool.exe"
    ) -ErrorAction SilentlyContinue | Sort-Object FullName -Descending
    if ($kits) { return $kits[0].FullName }
    # 3. PATH
    $cmd = Get-Command signtool.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    throw 'signtool.exe not found (Windows SDK not installed?)'
}

$signtool = Find-SignTool
Write-Host "signtool: $signtool"

foreach ($file in $Files) {
    if (-not (Test-Path $file)) { throw "file not found: $file" }

    $signArgs = @('sign', '/fd', 'SHA256', '/tr', $TimestampUrl, '/td', 'SHA256', '/d', $Description)
    if ($CertFile) {
        if (-not (Test-Path $CertFile)) { throw "cert file not found: $CertFile" }
        if (-not $CertPassword) { throw 'cert password not set (-CertPassword or SIGN_CERT_PASSWORD)' }
        $signArgs += @('/f', $CertFile, '/p', $CertPassword)
    } else {
        $signArgs += @('/n', $CertSubject)
    }
    $signArgs += $file

    Write-Host "signing: $file"
    & $signtool @signArgs
    if ($LASTEXITCODE -ne 0) { throw "signtool sign failed for $file (code $LASTEXITCODE)" }

    # Проверка подписи: /pa = Authenticode policy (цепочка до доверенного корня).
    Write-Host "verifying: $file"
    & $signtool verify /pa $file
    if ($LASTEXITCODE -ne 0) { throw "signtool verify FAILED for $file (code $LASTEXITCODE)" }
}

Write-Host "OK: signed and verified $($Files.Count) file(s)"

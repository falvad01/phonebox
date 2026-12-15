param(
    [switch]$RemoveConfig
)

$ErrorActionPreference = "Continue"
Set-Location $env:TEMP

$InstallRoot = Join-Path $env:LOCALAPPDATA "PhoneBox"
$ConfigRoot = Join-Path $env:APPDATA "PhoneBox"
$StartupDir = [Environment]::GetFolderPath("Startup")
$ProgramsDir = [Environment]::GetFolderPath("Programs")

Write-Host "Deteniendo procesos de PhoneBox..." -ForegroundColor Cyan

# Stop PhoneBoxAgent and adb
Get-Process PhoneBoxAgent, adb -ErrorAction SilentlyContinue | ForEach-Object {
    $_ | Stop-Process -Force -ErrorAction SilentlyContinue
    $_ | Wait-Process -Timeout 5 -ErrorAction SilentlyContinue
}

# Stop USB Display bridge (python / pythonw)
Get-CimInstance Win32_Process -Filter "Name='pythonw.exe' OR Name='python.exe'" -ErrorAction SilentlyContinue |
    Where-Object { $_.CommandLine -match 'usb-display[\\/]bridge\.py' } |
    ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }

# Stop headless Edge instances spawned by PhoneBox USB Display
Get-CimInstance Win32_Process -Filter "Name='msedge.exe'" -ErrorAction SilentlyContinue |
    Where-Object { $_.CommandLine -match 'phonebox_usb_edge_' } |
    ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }

# Remove shortcuts
foreach ($lnk in @(
    (Join-Path $StartupDir "PhoneBox.lnk"),
    (Join-Path $StartupDir "PhoneBox-USB-Display.lnk"),
    (Join-Path $ProgramsDir "PhoneBox.lnk")
)) {
    if ($lnk -and (Test-Path $lnk)) {
        Remove-Item $lnk -Force -ErrorAction SilentlyContinue
        Write-Host "Acceso directo eliminado: $lnk"
    }
}

# Remove installation directory with retry (handles brief Defender/Explorer locks)
if (Test-Path $InstallRoot) {
    $removed = $false
    for ($i = 0; $i -lt 5; $i++) {
        try {
            Remove-Item $InstallRoot -Recurse -Force -ErrorAction Stop
            $removed = $true
            break
        } catch {
            Start-Sleep -Seconds 1
        }
    }
    if ($removed) {
        Write-Host "Carpeta eliminada: $InstallRoot" -ForegroundColor Green
    } else {
        Write-Warning "No se pudo eliminar por completo $InstallRoot. Cierra cualquier ventana abierta en esa carpeta o reinicia e inténtalo de nuevo."
    }
} else {
    Write-Host "No existe $InstallRoot (ya estaba desinstalado)." -ForegroundColor Yellow
}

if ($RemoveConfig -and (Test-Path $ConfigRoot)) {
    Remove-Item $ConfigRoot -Recurse -Force -ErrorAction SilentlyContinue
    Write-Host "Configuración eliminada: $ConfigRoot" -ForegroundColor Yellow
} elseif (Test-Path $ConfigRoot) {
    Write-Host "Configuración conservada en $ConfigRoot (usa -RemoveConfig para borrarla también)."
}

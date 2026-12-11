param(
    [ValidateSet("panel", "monitor")]
    [string]$Mode = "",
    [string]$Port = "",
    [switch]$OpenControlUi
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$BridgeDir = Join-Path $RepoRoot "usb-display"

# Verify Python dependencies
python -c "import serial, PIL, numpy, mss" 2>$null
if ($LASTEXITCODE -ne 0) {
    Write-Host "Instalando dependencias de Python..." -ForegroundColor Cyan
    pip install -r (Join-Path $BridgeDir "requirements.txt")
}

# Check PhoneBox Agent
try {
    $null = Invoke-WebRequest -Uri "http://127.0.0.1:8765/panel/" -UseBasicParsing -TimeoutSec 2
    Write-Host "PhoneBox Agent detectado en http://127.0.0.1:8765" -ForegroundColor Green
} catch {
    Write-Host "Aviso: PhoneBox Agent no responde en http://127.0.0.1:8765." -ForegroundColor Yellow
    Write-Host "El modo 'panel' requiere PhoneBoxAgent ejecutándose; el modo 'monitor' funciona igualmente." -ForegroundColor Yellow
}

if ($OpenControlUi) {
    Start-Process "http://127.0.0.1:8766"
}

$ArgsList = @((Join-Path $BridgeDir "bridge.py"))
if ($Mode) { $ArgsList += @("--mode", $Mode) }
if ($Port) { $ArgsList += @("--port", $Port) }

python @ArgsList

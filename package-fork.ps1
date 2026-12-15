param(
    [switch]$SkipPublish
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$PubDir = Join-Path $RepoRoot "agent\PhoneBox.Agent\bin\publish-win-x64"
$DistDir = Join-Path $RepoRoot "dist\PhoneBox-USB-Fork-win-x64"
$ZipPath = Join-Path $RepoRoot "dist\PhoneBox-USB-Fork-win-x64.zip"

if (-not $SkipPublish -or -not (Test-Path (Join-Path $PubDir "PhoneBoxAgent.exe"))) {
    $dotnet = "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe"
    if (-not (Test-Path $dotnet)) { $dotnet = "dotnet" }
    Write-Host "Publicando PhoneBoxAgent.exe (win-x64)..." -ForegroundColor Cyan
    & $dotnet publish (Join-Path $RepoRoot "agent\PhoneBox.Agent\PhoneBox.Agent.csproj") `
        -f net10.0-windows10.0.19041.0 -c Release -r win-x64 `
        -p:PublishSingleFile=true --self-contained true -o $PubDir
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }
}

if (Test-Path $DistDir) { Remove-Item $DistDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path (Join-Path $DistDir "app"), (Join-Path $DistDir "usb-display") | Out-Null

# Copy compiled agent files
Get-ChildItem $PubDir -File | Where-Object { $_.Extension -ne ".pdb" } | ForEach-Object {
    Copy-Item $_.FullName -Destination (Join-Path $DistDir "app\$($_.Name)") -Force
}

# Copy usb-display bridge
Get-ChildItem (Join-Path $RepoRoot "usb-display") -File | Where-Object { $_.Name -ne "config.json" -and $_.Extension -ne ".pyc" } | ForEach-Object {
    Copy-Item $_.FullName -Destination (Join-Path $DistDir "usb-display\$($_.Name)") -Force
}
Copy-Item (Join-Path $RepoRoot "start-usb-display.ps1") -Destination (Join-Path $DistDir "start-usb-display.ps1") -Force
Copy-Item (Join-Path $RepoRoot "uninstall.ps1") -Destination (Join-Path $DistDir "uninstall.ps1") -Force

# Write target-PC installer script
$InstallScript = @'
param(
    [switch]$NoAutostart,
    [switch]$SkipUsbDisplay
)

$ErrorActionPreference = "Stop"
$BundleRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$InstallRoot = Join-Path $env:LOCALAPPDATA "PhoneBox"
$AppDir = Join-Path $InstallRoot "app"
$UsbDir = Join-Path $InstallRoot "usb-display"

Write-Host "Instalando PhoneBox (fork USB + Docker remoto) en $InstallRoot..." -ForegroundColor Cyan

Get-Process PhoneBoxAgent -ErrorAction SilentlyContinue | Stop-Process -Force
Get-CimInstance Win32_Process -Filter "Name='pythonw.exe' OR Name='python.exe'" -ErrorAction SilentlyContinue |
    Where-Object { $_.CommandLine -match 'usb-display[\\/]bridge\.py' } |
    ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
Start-Sleep -Milliseconds 600

New-Item -ItemType Directory -Force -Path $AppDir, $UsbDir | Out-Null
Copy-Item (Join-Path $BundleRoot "app\*") -Destination $AppDir -Recurse -Force
Copy-Item (Join-Path $BundleRoot "usb-display\*") -Destination $UsbDir -Recurse -Force
Copy-Item (Join-Path $BundleRoot "start-usb-display.ps1") -Destination (Join-Path $InstallRoot "start-usb-display.ps1") -Force

$AgentExe = Join-Path $AppDir "PhoneBoxAgent.exe"
$StartupDir = [Environment]::GetFolderPath("Startup")
$Wsh = New-Object -ComObject WScript.Shell

if (-not $NoAutostart) {
    $scAgent = $Wsh.CreateShortcut((Join-Path $StartupDir "PhoneBox.lnk"))
    $scAgent.TargetPath = $AgentExe
    $scAgent.WorkingDirectory = $AppDir
    $scAgent.Description = "PhoneBox Agent"
    $scAgent.Save()
}

$null = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{
    CommandLine = "`"$AgentExe`""
    CurrentDirectory = $AppDir
}
Write-Host "PhoneBoxAgent iniciado (http://127.0.0.1:8765)" -ForegroundColor Green

if (-not $SkipUsbDisplay) {
    $python = $null
    $candidates = @()
    $cmdPy = Get-Command python -ErrorAction SilentlyContinue
    if ($cmdPy -and $cmdPy.Source -notlike "*\WindowsApps\*") { $candidates += $cmdPy.Source }
    $candidates += Get-ChildItem "$env:LOCALAPPDATA\Programs\Python\Python*\python.exe", "C:\Python*\python.exe" -ErrorAction SilentlyContinue |
        Sort-Object FullName -Descending | Select-Object -ExpandProperty FullName
    $python = $candidates | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1

    if (-not $python) {
        Write-Warning "Python 3 no está instalado en este PC. Instálalo (winget install Python.Python.3.14) y vuelve a ejecutar install.ps1 para activar la pantalla USB."
        exit 0
    }

    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    & $python -c "import serial, PIL, numpy, mss" 2>$null
    $depsExit = $LASTEXITCODE
    $ErrorActionPreference = $prevEap

    if ($depsExit -ne 0) {
        Write-Host "Instalando dependencias Python de usb-display..." -ForegroundColor Cyan
        & $python -m pip install -r (Join-Path $UsbDir "requirements.txt")
        if ($LASTEXITCODE -ne 0) { throw "Error instalando dependencias Python (pip exit $LASTEXITCODE)" }
    }
    $pythonw = Join-Path (Split-Path -Parent $python) "pythonw.exe"
    if (-not (Test-Path $pythonw)) { $pythonw = $python }

    if (-not $NoAutostart) {
        $scUsb = $Wsh.CreateShortcut((Join-Path $StartupDir "PhoneBox-USB-Display.lnk"))
        $scUsb.TargetPath = $pythonw
        $scUsb.Arguments = "`"$UsbDir\bridge.py`""
        $scUsb.WorkingDirectory = $UsbDir
        $scUsb.Description = "PhoneBox USB Display Bridge"
        $scUsb.Save()
    }

    $null = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{
        CommandLine = "`"$pythonw`" `"$UsbDir\bridge.py`""
        CurrentDirectory = $UsbDir
    }
    Start-Sleep -Seconds 2
    try {
        $null = Invoke-WebRequest -Uri "http://127.0.0.1:8766/api/status" -UseBasicParsing -TimeoutSec 3
        Write-Host "PhoneBox USB Display iniciado (http://127.0.0.1:8766)" -ForegroundColor Green
    } catch {
        Write-Warning "El puente USB no respondió en http://127.0.0.1:8766. Revisa $UsbDir\bridge.log"
    }
}
'@
Set-Content -Path (Join-Path $DistDir "install.ps1") -Value $InstallScript -Encoding UTF8

if (Test-Path $ZipPath) { Remove-Item $ZipPath -Force }
Compress-Archive -Path "$DistDir\*" -DestinationPath $ZipPath -Force
Write-Host "Paquete creado: $ZipPath" -ForegroundColor Green

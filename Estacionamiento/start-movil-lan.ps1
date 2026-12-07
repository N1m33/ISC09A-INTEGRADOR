# ==============================================================================
# AeroPark · Pruebas en el celular con el backend en la laptop (misma red Wi-Fi)
# Uso:  cd Estacionamiento ; .\start-movil-lan.ps1
# ==============================================================================

# IP de la laptop en la red local (Wi-Fi o Ethernet)
$ip = (Get-NetIPAddress -AddressFamily IPv4 |
    Where-Object { $_.InterfaceAlias -match 'Wi-Fi|Wireless|Ethernet' -and $_.IPAddress -notlike '169.*' -and $_.PrefixOrigin -ne 'WellKnown' } |
    Select-Object -First 1).IPAddress
if (-not $ip) { throw "No se encontró la IP local. Revisa que estés conectado a la red." }

$apiUrl = "http://${ip}:5000/api"
Write-Host "IP de la laptop: $ip" -ForegroundColor Cyan
Write-Host "La app usará:   $apiUrl" -ForegroundColor Cyan
Write-Host "Si el celular no conecta, abre el puerto 5000 en el firewall (PowerShell como administrador):" -ForegroundColor Yellow
Write-Host "  New-NetFirewallRule -DisplayName 'AeroPark API 5000' -Direction Inbound -Protocol TCP -LocalPort 5000 -Action Allow" -ForegroundColor Yellow

# Backend escuchando en todas las interfaces (no solo localhost)
Start-Process powershell -ArgumentList "-NoExit", "-Command", "cd Backend\EstacionamientoInteligente.API; dotnet run --urls 'http://0.0.0.0:5000'"

# App con la URL de la laptop (abre la app de desarrollo AeroPark en el celular y escanea el QR)
Start-Process powershell -ArgumentList "-NoExit", "-Command", "cd Frontend\mobile; `$env:EXPO_PUBLIC_API_URL='$apiUrl'; `$env:ALLOW_HTTP='true'; npx expo start --dev-client --lan -c"

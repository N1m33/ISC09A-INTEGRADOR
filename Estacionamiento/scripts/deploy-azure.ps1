<#
.SYNOPSIS
  Publica el backend AeroPark (.NET 10) en Azure App Service (Linux) con HTTPS.

.DESCRIPTION
  1. Crea (si no existen) el grupo de recursos, el plan B1 Linux y la Web App.
  2. Sube las variables de Backend\.env como "Configuración de la aplicación"
     (las claves nunca se escriben en el repo ni en appsettings.json).
  3. Compila, empaqueta y despliega el backend.
  4. Prueba /health y /api/v1/azure/status.

  Requisitos: Azure CLI (az) y .NET 10 SDK. Antes: az login

.EXAMPLE
  cd Estacionamiento
  .\scripts\deploy-azure.ps1 -AppName aeropark-isc09
  # Solo redesplegar código (sin tocar la configuración):
  .\scripts\deploy-azure.ps1 -AppName aeropark-isc09 -SoloCodigo
#>
param(
    [string]$AppName = "aeropark-isc09",
    [string]$ResourceGroup = "rg-aeropark",
    [string]$Location = "centralus",
    [string]$Plan = "plan-aeropark",
    [string]$Sku = "B1",
    [switch]$SoloCodigo
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot          # ...\Estacionamiento
$apiDir = Join-Path $root "Backend\EstacionamientoInteligente.API"
$envFile = Join-Path $root "Backend\.env"
$publishDir = Join-Path $env:TEMP "aeropark-publish"
$zipPath = Join-Path $env:TEMP "aeropark-api.zip"

function Paso($t) { Write-Host "`n==> $t" -ForegroundColor Cyan }

if (-not (Get-Command az -ErrorAction SilentlyContinue)) {
    throw "No se encontró Azure CLI. Instálalo con: winget install -e --id Microsoft.AzureCLI"
}
az account show --query name -o tsv | Out-Null
if ($LASTEXITCODE -ne 0) { throw "Primero ejecuta: az login" }

if (-not $SoloCodigo) {
    Paso "Grupo de recursos $ResourceGroup ($Location)"
    az group create -n $ResourceGroup -l $Location -o none

    Paso "Plan de App Service $Plan ($Sku, Linux)"
    $planExiste = az appservice plan list -g $ResourceGroup --query "[?name=='$Plan'] | length(@)" -o tsv
    if ($planExiste -eq "0") {
        az appservice plan create -g $ResourceGroup -n $Plan --is-linux --sku $Sku -o none
    }

    Paso "Web App $AppName (.NET 10)"
    $appExiste = az webapp list -g $ResourceGroup --query "[?name=='$AppName'] | length(@)" -o tsv
    if ($appExiste -eq "0") {
        az webapp create -g $ResourceGroup -p $Plan -n $AppName --runtime "DOTNETCORE:10.0" -o none
        if ($LASTEXITCODE -ne 0) {
            throw "No se pudo crear la Web App. Si el nombre está ocupado usa otro -AppName. Runtimes disponibles: az webapp list-runtimes --os linux"
        }
    }

    Paso "Ajustes: solo HTTPS, Always On, health check"
    az webapp update -g $ResourceGroup -n $AppName --https-only true -o none
    az webapp config set -g $ResourceGroup -n $AppName --always-on true --http20-enabled true `
        --min-tls-version 1.2 --generic-configurations '{\"healthCheckPath\": \"/health\"}' -o none

    Paso "Variables de configuración (desde Backend\.env)"
    $settings = [ordered]@{}
    if (Test-Path $envFile) {
        foreach ($line in Get-Content $envFile) {
            $l = $line.Trim()
            if ($l -eq "" -or $l.StartsWith("#") -or -not $l.Contains("=")) { continue }
            $i = $l.IndexOf("=")
            $k = $l.Substring(0, $i).Trim()
            $v = $l.Substring($i + 1).Trim().Trim('"').Trim("'")
            if ($v -ne "") { $settings[$k] = $v }
        }
    } else {
        Write-Host "No existe Backend\.env: solo se configuran Jwt y Edge (copia Backend\.env.example)." -ForegroundColor Yellow
    }

    # Claves de seguridad: si no vienen en .env y no existen ya en Azure, se generan al azar.
    $actuales = az webapp config appsettings list -g $ResourceGroup -n $AppName --query "[].name" -o tsv
    foreach ($k in @("Jwt__Key", "Edge__DeviceKey")) {
        if (-not $settings.Contains($k) -and -not ($actuales -contains $k)) {
            $bytes = New-Object byte[] 36
            [System.Security.Cryptography.RandomNumberGenerator]::Fill($bytes)
            $settings[$k] = [Convert]::ToBase64String($bytes)
            if ($k -eq "Edge__DeviceKey") {
                Write-Host "Se generó Edge__DeviceKey. Para verla y copiarla a la Raspberry:" -ForegroundColor Yellow
                Write-Host "  az webapp config appsettings list -g $ResourceGroup -n $AppName --query `"[?name=='Edge__DeviceKey'].value`" -o tsv" -ForegroundColor Yellow
            }
        }
    }
    $settings["ASPNETCORE_ENVIRONMENT"] = "Production"

    # Se pasan por archivo JSON temporal para no exponer valores en la línea de comandos.
    $tmpJson = Join-Path $env:TEMP "aeropark-settings.json"
    ($settings.GetEnumerator() | ForEach-Object { @{ name = $_.Key; value = $_.Value; slotSetting = $false } }) |
        ConvertTo-Json -AsArray | Set-Content -Path $tmpJson -Encoding utf8
    az webapp config appsettings set -g $ResourceGroup -n $AppName --settings "@$tmpJson" -o none
    Remove-Item $tmpJson -Force
    Write-Host ("Variables configuradas: " + (($settings.Keys) -join ", "))
}

Paso "Compilando backend (Release)"
if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
dotnet publish $apiDir -c Release -o $publishDir
if ($LASTEXITCODE -ne 0) { throw "Falló dotnet publish" }
# Nunca subir archivos locales con secretos
Get-ChildItem $publishDir -Include ".env", "appsettings.Local.json", "appsettings.*.local.json" -Recurse -Force |
    Remove-Item -Force -ErrorAction SilentlyContinue

Paso "Empaquetando y desplegando"
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
Compress-Archive -Path (Join-Path $publishDir "*") -DestinationPath $zipPath
az webapp deploy -g $ResourceGroup -n $AppName --src-path $zipPath --type zip -o none
if ($LASTEXITCODE -ne 0) { throw "Falló el despliegue" }

$url = "https://$AppName.azurewebsites.net"
Paso "Probando $url (el primer arranque puede tardar ~1 min)"
$ok = $false
for ($i = 1; $i -le 12; $i++) {
    try {
        $r = Invoke-RestMethod "$url/health" -TimeoutSec 15
        if ($r.status -eq "ok") { $ok = $true; break }
    } catch { Start-Sleep -Seconds 10 }
}
if ($ok) {
    Write-Host "OK /health" -ForegroundColor Green
    try { Invoke-RestMethod "$url/api/v1/azure/status" -TimeoutSec 30 | ConvertTo-Json -Depth 5 } catch { Write-Host "azure/status: $($_.Exception.Message)" -ForegroundColor Yellow }
} else {
    Write-Host "No respondió /health. Revisa logs: az webapp log tail -g $ResourceGroup -n $AppName" -ForegroundColor Red
}

Write-Host "`nListo. URL para la app:       $url/api" -ForegroundColor Green
Write-Host "URL para la Raspberry:          $url/api/v1" -ForegroundColor Green

# Imagen del backend AeroPark para Azure Container Apps.
# Contexto de build: la carpeta Estacionamiento/  (docker build -f Backend/Dockerfile .)
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY Backend/ Backend/
COPY database/azure-sql/ database/azure-sql/
RUN dotnet publish Backend/EstacionamientoInteligente.API/EstacionamientoInteligente.API.csproj \
    -c Release -o /app --nologo \
 && rm -f /app/.env /app/appsettings.Local.json

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_CLI_TELEMETRY_OPTOUT=1
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "EstacionamientoInteligente.API.dll"]

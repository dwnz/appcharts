# 1. Build the Vue app into src/AppCharts.Web/wwwroot
FROM node:22-bookworm-slim AS web
WORKDIR /src/src/AppCharts.Web/ClientApp
COPY src/AppCharts.Web/ClientApp/package.json src/AppCharts.Web/ClientApp/package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY src/AppCharts.Web/ClientApp/ ./
RUN npm run build

# 2. Publish the API with the built front end in wwwroot
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/AppCharts.Model/AppCharts.Model.csproj src/AppCharts.Model/
COPY src/AppCharts.Services/AppCharts.Services.csproj src/AppCharts.Services/
COPY src/AppCharts.Web/AppCharts.Web.csproj src/AppCharts.Web/
RUN dotnet restore src/AppCharts.Web/AppCharts.Web.csproj
COPY src/ src/
COPY --from=web /src/src/AppCharts.Web/wwwroot src/AppCharts.Web/wwwroot
RUN dotnet publish src/AppCharts.Web/AppCharts.Web.csproj -c Release -o /app /p:UseAppHost=false

# 3. Runtime
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
# Time zone data for each app's time zone; libgssapi for Npgsql (unused, but it logs an error at startup without it)
RUN apt-get update && apt-get install -y --no-install-recommends tzdata libgssapi-krb5-2 && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /data/keys && chown -R app:app /data
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_URLS=http://+:8080 \
    ASPNETCORE_ENVIRONMENT=Production \
    DataProtection__KeysPath=/data/keys
USER app
EXPOSE 8080
VOLUME ["/data/keys"]
HEALTHCHECK --interval=60s --timeout=5s --start-period=30s CMD ["dotnet", "AppCharts.Web.dll", "--healthcheck"]
ENTRYPOINT ["dotnet", "AppCharts.Web.dll"]

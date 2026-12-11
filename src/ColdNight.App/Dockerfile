# Build context is the repo root (azure.yaml: docker.context ../..).
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY global.json Directory.Build.props ./
COPY src/ColdNight.Core/ColdNight.Core.csproj src/ColdNight.Core/
COPY src/ColdNight.Data/ColdNight.Data.csproj src/ColdNight.Data/
COPY src/ColdNight.App/ColdNight.App.csproj src/ColdNight.App/
RUN dotnet restore src/ColdNight.App/ColdNight.App.csproj
COPY src/ src/
RUN dotnet publish src/ColdNight.App/ColdNight.App.csproj -c Release -o /out --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /out .
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
USER app
ENTRYPOINT ["dotnet", "ColdNight.App.dll"]

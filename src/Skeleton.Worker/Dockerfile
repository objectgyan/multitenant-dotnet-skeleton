# The worker image: the tenant jobs, and the export-link command. Build from the repo root:
#   docker build -f src/Skeleton.Worker/Dockerfile .

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json nuget.config Directory.Build.props Directory.Packages.props ./
COPY src/ src/
RUN dotnet publish src/Skeleton.Worker -c Release -o /app -p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/runtime:10.0
WORKDIR /app
COPY --from=build /app ./
# The image's non-root user.
USER $APP_UID
ENTRYPOINT ["dotnet", "Skeleton.Worker.dll"]

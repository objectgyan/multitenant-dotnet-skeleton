# The API image. Also runs the migrate job ("migrate" argument). Build from the repo root:
#   docker build -f src/Skeleton.Api/Dockerfile .

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY global.json nuget.config Directory.Build.props Directory.Packages.props ./
COPY src/ src/
RUN dotnet publish src/Skeleton.Api -c Release -o /app -p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app ./
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
# The image's non-root user.
USER $APP_UID
ENTRYPOINT ["dotnet", "Skeleton.Api.dll"]

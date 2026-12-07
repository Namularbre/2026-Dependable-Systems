FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS base
USER $APP_UID
WORKDIR /app
EXPOSE 8080

# The SDK runs on the machine that builds ($BUILDPLATFORM), even for an arm64 image: the app is published as portable
# IL (UseAppHost=false), so no emulation is needed, and the runtime image above (aspnet) is multi-arch. Both at once:
#   docker buildx build --platform linux/amd64,linux/arm64 -f src/MyShop.Web/Dockerfile -t <registry>/myshop-web --push .
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0 AS build
ARG BUILD_CONFIGURATION=Release
WORKDIR /src
# Restore first, from project files only, so the layer is cached until dependencies change.
COPY ["Directory.Build.props", "Directory.Packages.props", "./"]
COPY ["src/MyShop.Domain/MyShop.Domain.csproj", "src/MyShop.Domain/"]
COPY ["src/MyShop.Application/MyShop.Application.csproj", "src/MyShop.Application/"]
COPY ["src/MyShop.Infrastructure.Persistence/MyShop.Infrastructure.Persistence.csproj", "src/MyShop.Infrastructure.Persistence/"]
COPY ["src/MyShop.Web/MyShop.Web.csproj", "src/MyShop.Web/"]
COPY ["src/MerkleLog.Logging/MerkleLog.Logging.csproj", "src/MerkleLog.Logging/"]
RUN dotnet restore "src/MyShop.Web/MyShop.Web.csproj"
COPY src/ src/
RUN dotnet publish "src/MyShop.Web/MyShop.Web.csproj" -c $BUILD_CONFIGURATION -o /app/publish --no-restore /p:UseAppHost=false

FROM base AS final
# Disk buffer of the Merkle log provider. Owned by the app user, so a named volume mounted here inherits it.
USER root
RUN mkdir -p /var/lib/merkle-log && chown $APP_UID /var/lib/merkle-log
USER $APP_UID
WORKDIR /app
COPY --from=build /app/publish .
ENTRYPOINT ["dotnet", "MyShop.Web.dll"]

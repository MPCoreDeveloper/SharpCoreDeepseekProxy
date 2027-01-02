FROM mcr.microsoft.com/dotnet/sdk:11.0-alpine AS build
WORKDIR /src
COPY SharpCoreDeepseekProxy.csproj ./
RUN dotnet restore SharpCoreDeepseekProxy.csproj
COPY . .
RUN dotnet publish SharpCoreDeepseekProxy.csproj --configuration Release --output /app/publish --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:11.0-alpine
LABEL org.opencontainers.image.title="SharpCoreDeepseekProxy" \
      org.opencontainers.image.description="Local DeepSeek reasoning-replay proxy backed by encrypted SharpCoreDB storage" \
      org.opencontainers.image.licenses="MIT"
WORKDIR /app
COPY --from=build /app/publish ./
RUN mkdir -p /data /logs && chown $APP_UID:$APP_UID /data /logs
ENV ASPNETCORE_URLS=http://+:8787
EXPOSE 8787
USER $APP_UID
ENTRYPOINT ["dotnet", "SharpCoreDeepseekProxy.dll"]

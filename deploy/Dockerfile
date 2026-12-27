FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/PlatformTools.Core/PlatformTools.Core.csproj src/PlatformTools.Core/
COPY src/PlatformTools.Server/PlatformTools.Server.csproj src/PlatformTools.Server/
RUN dotnet restore src/PlatformTools.Server/PlatformTools.Server.csproj
COPY src/PlatformTools.Core/ src/PlatformTools.Core/
COPY src/PlatformTools.Server/ src/PlatformTools.Server/
RUN dotnet publish src/PlatformTools.Server/PlatformTools.Server.csproj \
    -c Release --no-self-contained -p:PublishSingleFile=false -o /app/publish

FROM mcr.microsoft.com/dotnet/aspnet:10.0-alpine AS runtime
WORKDIR /app
COPY --from=build /app/publish ./
ENV PT_SERVER_HOST=0.0.0.0 \
    PT_SERVER_PORT=9090 \
    PT_STUN_PORT=3478
EXPOSE 9090/tcp
EXPOSE 3478/udp
ENTRYPOINT ["dotnet", "/app/PlatformTools.Server.dll"]

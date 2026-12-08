FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish src/AIPlatform.Emulator/AIPlatform.Emulator.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
LABEL org.opencontainers.image.source="https://github.com/pksorensen/Agentics.Extensions.Aspire"
LABEL org.opencontainers.image.description="ai-platform/1 emulator for Agentics.Extensions.Aspire.AI"
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_URLS=http://+:8080
ENV AIP_DATA_DIR=/data
VOLUME /data
EXPOSE 8080
ENTRYPOINT ["dotnet", "AIPlatform.Emulator.dll"]

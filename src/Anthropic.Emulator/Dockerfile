FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish src/Anthropic.Emulator/Anthropic.Emulator.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
LABEL org.opencontainers.image.source="https://github.com/pksorensen/Agentics.Extensions.Aspire"
LABEL org.opencontainers.image.description="Anthropic API emulator for Agentics.Extensions.Aspire.Anthropic"
WORKDIR /app
COPY --from=build /app .
# One origin, as api.anthropic.com: the Messages API, user profiles and the Admin API on one port.
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "Anthropic.Emulator.dll"]

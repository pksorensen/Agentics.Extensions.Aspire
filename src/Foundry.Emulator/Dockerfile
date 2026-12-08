FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish src/Foundry.Emulator/Foundry.Emulator.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
LABEL org.opencontainers.image.source="https://github.com/pksorensen/Agentics.Extensions.Aspire"
LABEL org.opencontainers.image.description="Foundry / Azure OpenAI emulator for Agentics.Extensions.Aspire.Foundry"
# show_pipeline (the portal MCP server) reads a project's commits with git.
RUN apt-get update && apt-get install -y --no-install-recommends git ca-certificates && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "Foundry.Emulator.dll"]

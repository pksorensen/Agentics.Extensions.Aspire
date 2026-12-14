FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish src/VercelAIGateway.Emulator/VercelAIGateway.Emulator.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
LABEL org.opencontainers.image.source="https://github.com/pksorensen/Agentics.Extensions.Aspire"
LABEL org.opencontainers.image.description="Vercel AI Gateway emulator for Agentics.Extensions.Aspire.VercelAIGateway"
WORKDIR /app
COPY --from=build /app .
# One root, as the real gateway: /v1 inference, catalogue, credits and report on 8080.
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "VercelAIGateway.Emulator.dll"]

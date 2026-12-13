FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish src/Hetzner.Emulator/Hetzner.Emulator.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
LABEL org.opencontainers.image.source="https://github.com/pksorensen/Agentics.Extensions.Aspire"
LABEL org.opencontainers.image.description="Hetzner Inference API emulator for Agentics.Extensions.Aspire.Hetzner"
WORKDIR /app
COPY --from=build /app .
# Inference on 8080, management on 8081: each port answers only its own surface.
ENV ASPNETCORE_URLS=http://+:8080;http://+:8081
ENV HETZNER_INFERENCE_PORT=8080
ENV HETZNER_MANAGEMENT_PORT=8081
EXPOSE 8080 8081
ENTRYPOINT ["dotnet", "Hetzner.Emulator.dll"]

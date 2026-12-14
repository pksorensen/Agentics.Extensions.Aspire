FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish src/Scaleway.Emulator/Scaleway.Emulator.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
LABEL org.opencontainers.image.source="https://github.com/pksorensen/Agentics.Extensions.Aspire"
LABEL org.opencontainers.image.description="Scaleway Generative APIs emulator for Agentics.Extensions.Aspire.Scaleway"
WORKDIR /app
COPY --from=build /app .
# One root, as the real service: /v1 and /{project_id}/v1 on 8080.
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "Scaleway.Emulator.dll"]

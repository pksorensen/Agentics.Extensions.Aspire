FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish src/OpenAIOrganization.Emulator/OpenAIOrganization.Emulator.csproj -c Release -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0
LABEL org.opencontainers.image.source="https://github.com/pksorensen/Agentics.Extensions.Aspire"
LABEL org.opencontainers.image.description="OpenAI organisation emulator (data plane + Admin API) for Agentics.Extensions.Aspire.OpenAIOrganization"
WORKDIR /app
COPY --from=build /app .
# One port, as the real API: the data plane and the Admin API both sit under /v1.
ENV ASPNETCORE_URLS=http://+:8080
ENV OPENAI_DATA_DIR=/data
EXPOSE 8080
VOLUME /data
ENTRYPOINT ["dotnet", "OpenAIOrganization.Emulator.dll"]

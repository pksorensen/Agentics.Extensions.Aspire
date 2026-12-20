using System.Text.Json;

namespace Agentics.Plans;

internal static class CodexTelemetry
{
    internal static string Toml(string origin, string? caPath = null) => $$"""
        [otel]
        metrics_exporter = "none"
        [otel.exporter.otlp-http]
        endpoint = {{JsonSerializer.Serialize(origin.TrimEnd('/') + "/plans/telemetry/v1/logs")}}
        protocol = "binary"
        headers = { Authorization = "Bearer ${AIP_TELEMETRY_TOKEN}" }
        """ + (caPath is null ? "" : $"\ntls = {{ ca-certificate = {JsonSerializer.Serialize(caPath)} }}") + "\n";
}

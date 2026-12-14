# Agentics.Extensions.Aspire.AI.Azure

The publish-mode counterpart of `RunAsEmulator` for an AI platform from
[`Agentics.Extensions.Aspire.AI`](../Aspire.Hosting.AI/). Under `aspire start` nothing changes: the platform runs
locally as the emulator. Under `aspire publish` / `aspire deploy`, `PublishAsAzureApiManagement` deploys the same
platform to Azure:

- a **Microsoft Foundry** account with the model deployments you name;
- **Azure API Management** as the platform's public origin: API `aip-openai` on `/openai` to Foundry with the
  gateway's managed identity, API `aip-platform` on the empty path to the control plane, the global policy, the
  `aip-registration-gate` and `aip-request-fields` fragments (the request member rules of `Aspire.Hosting.AI`'s
  "What a caller may not ask for"), and bearer subscription keys on `aip-openai`;
- the **control plane** (the same emulator) on Azure Container Apps with a volume for its state. It signs in to
  Resource Manager with its managed identity, which gets API Management Service Contributor on the service, so it
  creates a product per registration and a subscription per key at runtime (provider `azure-apim`, keys `caller`).

```csharp
var ai = builder.AddAIGateway("ai")
    .RunAsEmulator(e => e /* models, sign-in, … as for local use */);

ai.PublishAsAzureApiManagement(o =>
{
    o.PublisherEmail = "platform@tangkraft.test";   // API Management requires one; use an address you own
    // The deployment name is what the platform's models route to. Capacity is in thousands of tokens per minute.
    o.Deployment("gpt-5-mini", FoundryModel.OpenAI.Gpt5Mini, "DataZoneStandard", capacity: 50);
    o.Models(m => m
        .Model("chat-eu", "gpt-5-mini", "gpt-5-mini", ["EU"])
        .Default("chat", "chat-eu"));
    o.Tags["purpose"] = "demo";
});
```

`RunAsEmulator` must be called first: the published control plane is the same emulator, with its configuration.

## Options

| Option | Default | Meaning |
| --- | --- | --- |
| `PublisherEmail` | none (required by API Management) | The service's publisher address. |
| `PublisherName` | the emulator's operator | The service's publisher name. |
| `Sku`, `Capacity` | Basic v2, 1 | Basic v2 is the smallest tier with `llm-token-limit` and backends with circuit breakers. |
| `ApplicationInsights` | on | Gateway diagnostics to a new Application Insights component. |
| `Tags` | empty | Written on every Azure resource of the app model that takes tags. |
| `Deployment(name, model, sku, capacity)` | | A model deployment in the Foundry account. |
| `Models(...)` | | The published platform's catalogue, routed to the deployments by name. |
| `Configure(...)` | | Changes the generated resources further (another policy, a custom domain, a network). |

The API Management and Foundry hosting integrations are previews in Aspire 17, so a consuming AppHost may need
`ASPIREAZURE001`–`003`, `ASPIRECOMPUTE001` and `ASPIREPIPELINES001` in `NoWarn`.

The policies deployed are embedded in the package; they are the ones the platform's `azure-apim` provider and its
tests are written against.

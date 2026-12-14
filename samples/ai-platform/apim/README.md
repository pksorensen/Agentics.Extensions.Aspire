# Azure API Management as the platform origin

Policy files for running ai-platform/1 with Azure API Management in front of Azure AI Foundry, and our code only
on the control plane. The design, the requirement-by-requirement table and the open questions are in
[`docs/specs/ai-platform-foundry-apim.md`](../../../docs/specs/ai-platform-foundry-apim.md).

**NOT RUN.** These files are well-formed XML written from Microsoft Learn. No API Management instance has loaded
them. Start with the "verify first" list in the design note.

## What to create in the service

| Entity | Settings |
| --- | --- |
| API `aip-openai` | path `openai`, HTTPS only, backend `https://{resource}.openai.azure.com/openai`, subscription required, key header `api-key`, key query parameter `subscription-key` (the default), bearer enabled (`subscriptionKeyParameterNames.bearer`), operations `POST /*` and `GET /*` |
| API `aip-anthropic` | path `anthropic`, HTTPS only, backend `https://{resource}.services.ai.azure.com/anthropic`, subscription required, key header `x-api-key`, key query parameter `subscription-key`, bearer enabled, operations `POST /*` and `GET /*` |
| API `aip-platform` | empty path, HTTPS only, backend = the control plane, subscription **not** required, operations for every method on `/*` |
| Managed identity of the service | role *Cognitive Services User* (or *Cognitive Services OpenAI User*) on the Foundry resource |
| Diagnostic settings | gateway logs and LLM logs to a Log Analytics workspace, if the platform is to report usage |
| Identity of the control plane | may write products, product policies and subscriptions in the service; may query the workspace |

## Policies

| File | Where |
| --- | --- |
| `policies/global.policy.xml` | All APIs |
| `policies/fragment-aip-registration-gate.xml` | Policy fragment named `aip-registration-gate` |
| `policies/fragment-aip-request-fields.xml` | Policy fragment named `aip-request-fields` (request member rules and body edits) |
| `policies/api-inference.policy.xml` | API `aip-openai` and API `aip-anthropic` (the same document) |
| `policies/api-platform.policy.xml` | API `aip-platform` |
| `policies/product-registration.sample.xml` | Nowhere. An example of what the platform writes per registration |

Deploy each with format `xml`: they are well-formed documents with escaped expressions, not the portal's raw form.

To change an expression, edit it in `policies/generate.py` and run `python3 generate.py .` there; the script
escapes it and writes the five static files. The test suite (`AzureApimProviderTests`) checks that the files are
well-formed, that brackets and quotes balance and that the names shared with the generated product policy agree.
It does not compile those expressions; only API Management can.

The request-fields interpreter is the exception: it lives in `policies/expressions/RequestFieldsExpression.cs`,
which the test suite compiles as C# 7.3 against Newtonsoft.Json and runs next to the platform's own check
(`ApimRequestFieldsTests`). Its rules come from `policies/request-fields.baseline.json`, which the tests write from
the platform's C# (`AIP_WRITE_SAMPLES=1`). After changing either, run `python3 generate.py .`. The fragment is about
45 KB, above the 32 KB API Management recommends and well below its 512 KB limit. An instance that already runs an
older version needs this fragment before the control plane writes product policies that include it.

Both inference APIs must keep the default query-parameter name for the key (`subscription-key`): the API policy
deletes that parameter so a key sent in the URL does not reach the model service.

## The platform side

```json
{ "id": "apim", "kind": "openai-compatible", "dataPlane": "passthrough",
  "baseUrl": "https://ai.tangkraft.test/openai/v1", "anthropicBaseUrl": "https://ai.tangkraft.test/anthropic",
  "native": { "kind": "azure-apim", "keys": "caller", "adminKeyVariable": "AIP_ARM_SECRET",
    "settings": { "subscriptionId": "…", "resourceGroup": "rg-ai", "service": "apim-tangkraft",
                  "auth": "client-secret", "tenantId": "…", "clientId": "…" } } }
```

or, from an AppHost, `ai.WithAzureApiManagement("apim", gatewayUrl, platformKey, armSecret, o => { … }, models)`.

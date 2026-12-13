using System.Text.Json.Nodes;
using Aspire.Hosting.AI;

namespace Aspire.Hosting.AI.Tests;

public sealed class AzureApimHostingTests
{
    [Fact]
    public void The_verb_declares_a_passthrough_upstream_with_azure_apim_keys()
    {
        var builder = DistributedApplication.CreateBuilder();
        var ai = builder.AddAIGateway("ai");
        var key = builder.AddParameter("apim-key", secret: true);
        var secret = builder.AddParameter("arm-secret", secret: true);
        ai.WithAzureApiManagement("apim", "https://apim-tangkraft.test/", key, secret, o =>
        {
            o.SubscriptionId = "00000000-0000-0000-0000-000000000001";
            o.ResourceGroup = "rg-ai";
            o.Service = "apim-tangkraft";
            o.TenantId = "tangkraft.test";
            o.ClientId = "aip-control-plane";
            o.LogAnalyticsWorkspace = "ws-1";
            o.Keys = AINativeKeys.Caller;
        }, m => m.Model("gpt-5-mini", "gpt-5-mini", "gpt", ["SE"]));

        var upstream = ai.Resource.Catalog.Upstreams.Single(u => u.Id == "apim");
        Assert.Equal(("https://apim-tangkraft.test/openai/v1", "https://apim-tangkraft.test/anthropic", AIDataPlaneModes.Passthrough),
            (upstream.BaseUrl, upstream.AnthropicBaseUrl, upstream.DataPlane));
        var native = upstream.Native!;
        Assert.Equal(("azure-apim", AINativeKeyModes.Caller, "arm-secret", null), (native.Kind, native.Keys, native.AdminKeyParameter, native.AdminUrl));
        Assert.Equal(("rg-ai", "apim-tangkraft", "client-secret", "tangkraft.test", "ws-1"),
            (native.Settings!["resourceGroup"], native.Settings["service"], native.Settings["auth"], native.Settings["tenantId"], native.Settings["logAnalyticsWorkspace"]));
        Assert.False(native.Settings.ContainsKey("apis"));
    }

    [Fact]
    public void What_resource_manager_would_refuse_is_refused_when_the_AppHost_is_built()
    {
        var builder = DistributedApplication.CreateBuilder();
        var ai = builder.AddAIGateway("ai");
        var key = builder.AddParameter("apim-key", secret: true);
        void Models(AIModelCatalogBuilder m) => m.Model("gpt-5-mini", "gpt-5-mini", "gpt", ["SE"]);

        Assert.Contains("SubscriptionId", Assert.Throws<DistributedApplicationException>(() =>
            ai.WithAzureApiManagement("a", "https://apim.test", key, null, o => o.Auth = "managed-identity", Models)).Message);
        Assert.Contains("client secret", Assert.Throws<DistributedApplicationException>(() =>
            ai.WithAzureApiManagement("b", "https://apim.test", key, null, o =>
            {
                o.SubscriptionId = "s"; o.ResourceGroup = "rg"; o.Service = "svc"; o.TenantId = "t"; o.ClientId = "c";
            }, Models)).Message);
        Assert.Contains("not one of", Assert.Throws<DistributedApplicationException>(() =>
            ai.WithAzureApiManagement("c", "https://apim.test", key, null, o =>
            {
                o.SubscriptionId = "s"; o.ResourceGroup = "rg"; o.Service = "svc"; o.Auth = "password";
            }, Models)).Message);

        // Managed identity needs no credential at all.
        ai.WithAzureApiManagement("d", "https://apim.test", key, null, o =>
        {
            o.SubscriptionId = "s"; o.ResourceGroup = "rg"; o.Service = "svc"; o.Auth = "managed-identity";
        }, Models);
        var native = ai.Resource.Catalog.Upstreams.Single(u => u.Id == "d").Native!;
        Assert.Equal(("managed-identity", AINativeKeyModes.Mirrored, null), (native.Settings!["auth"], native.Keys, native.AdminKeyParameter));
    }
}

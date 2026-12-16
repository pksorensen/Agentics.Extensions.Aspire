using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Fabric.Emulator.Tests;

/// <summary>Fabric apps without a tenant: a zipped build is deployed, served, survives a restart, and the emulated SDK is served.</summary>
public sealed class AppsTests : IDisposable
{
    private readonly string _data = Path.Combine(AppContext.BaseDirectory, ".local", "fabric-apps", Guid.NewGuid().ToString("n"));

    public void Dispose()
    {
        try { Directory.Delete(_data, recursive: true); } catch (IOException) { }
    }

    private WebApplicationFactory<Program> Start() => new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.UseSetting("FABRIC_EMULATOR_DATA_DIR", _data));

    private static byte[] Zip(Dictionary<string, string> files)
    {
        using var m = new MemoryStream();
        using (var zip = new ZipArchive(m, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (path, text) in files)
            {
                using var s = zip.CreateEntry(path).Open();
                s.Write(Encoding.UTF8.GetBytes(text));
            }
        return m.ToArray();
    }

    [Fact]
    public async Task A_zipped_build_is_served_at_apps_and_survives_a_restart()
    {
        string appId, wsId;
        await using (var fabric = Start())
        {
            var client = fabric.CreateClient();
            var ws = await client.PostAsJsonAsync("/v1/workspaces", new { displayName = "Dashboard-dev" });
            wsId = (string)JsonNode.Parse(await ws.Content.ReadAsStringAsync())!["id"]!;
            var item = await client.PostAsJsonAsync($"/v1/workspaces/{wsId}/items", new { displayName = "Dashboard", type = "AppBackend" });
            appId = (string)JsonNode.Parse(await item.Content.ReadAsStringAsync())!["id"]!;

            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/apps/{appId}/")).StatusCode);   // not deployed yet

            // A zipped dist/ folder: the single top folder is taken off.
            var zip = new ByteArrayContent(Zip(new() { ["dist/index.html"] = "<h1>v1</h1>", ["dist/assets/a.css"] = "h1{}" }));
            zip.Headers.ContentType = new("application/zip");
            var put = await client.PutAsync($"/v1/workspaces/{wsId}/items/{appId}/content?stage=dev&commit=1111111", zip);
            Assert.Equal(HttpStatusCode.OK, put.StatusCode);
            Assert.Equal("<h1>v1</h1>", await client.GetStringAsync($"/apps/{appId}/"));
            Assert.Equal("text/css", (await client.GetAsync($"/apps/{appId}/assets/a.css")).Content.Headers.ContentType?.MediaType);
            var redirect = await fabric.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }).GetAsync($"/apps/{appId}");
            Assert.Equal($"/apps/{appId}/", redirect.Headers.Location?.ToString());

            // A redeploy replaces the whole app; the emulator's control route does the same.
            var json = await client.PostAsJsonAsync($"/_emulator/apps/{appId}/content", new { files = new Dictionary<string, string> { ["index.html"] = "<h1>v2</h1>" }, commit = "2222222" });
            Assert.Equal(HttpStatusCode.OK, json.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/apps/{appId}/assets/a.css")).StatusCode);

            // Paths outside the app are refused.
            var evil = await client.PutAsJsonAsync($"/v1/workspaces/{wsId}/items/{appId}/content", new { files = new Dictionary<string, string> { ["../x.html"] = "no", ["index.html"] = "x" } });
            Assert.Equal(HttpStatusCode.BadRequest, evil.StatusCode);

            var sdk = await client.GetAsync("/apps/_sdk/rayfin-emulated.js");
            Assert.Equal("text/javascript", sdk.Content.Headers.ContentType?.MediaType);
            Assert.Contains("createClient", await sdk.Content.ReadAsStringAsync());
        }

        await using (var again = Start())
        {
            var client = again.CreateClient();
            Assert.Equal("<h1>v2</h1>", await client.GetStringAsync($"/apps/{appId}/"));
            var props = (await client.GetFromJsonAsync<JsonObject>($"/v1/workspaces/{wsId}/items/{appId}"))!["properties"]!;
            Assert.Equal("2222222", (string?)props["commit"]);
            Assert.Equal("dev", (string?)props["stage"]);
            Assert.Equal(2, props["deployments"]!.AsArray().Count);

            Assert.Equal(HttpStatusCode.OK, (await client.DeleteAsync($"/v1/workspaces/{wsId}/items/{appId}")).StatusCode);
            Assert.False(Directory.Exists(Path.Combine(_data, "apps", appId)));
        }
    }
}

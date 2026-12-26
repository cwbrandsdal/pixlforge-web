using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Mtn.Access;
using Xunit;

public sealed class AdmissionTests
{
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Missing_configuration_leaves_only_public_endpoints_available(bool workOs, bool admission)
    {
        using var app = new TestApp(workOs, admission);
        using var client = app.Client();
        foreach (var path in new[] { "/api/health", "/api/auth/config", "/api/auth/debug" })
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(path)).StatusCode);
        var response = await client.GetAsync("/api/state");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.NotNull(response.Headers.RetryAfter);
        Assert.False(Directory.Exists(app.Root));
        Assert.Empty(app.Subjects);
    }

    [Fact]
    public async Task Requires_a_valid_subject_and_the_configured_client_before_admission()
    {
        using var app = new TestApp();
        using var anonymous = app.Client(null);
        using var missingSubject = app.Client("");
        using var otherApp = app.Client("user_A", "other");
        foreach (var client in new[] { anonymous, missingSubject, otherApp })
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/state")).StatusCode);
        Assert.Empty(app.Subjects);
        Assert.False(Directory.Exists(app.Root));
    }

    [Theory]
    [InlineData(AccessDecision.Denied, HttpStatusCode.Forbidden)]
    [InlineData(AccessDecision.Unavailable, HttpStatusCode.ServiceUnavailable)]
    public async Task Refusal_precedes_binding_provisioning_uploads_and_processing(AccessDecision decision, HttpStatusCode status)
    {
        using var app = new TestApp { Decision = decision };
        using var client = app.Client();
        var responses = new[]
        {
            await client.GetAsync("/api/me"),
            await client.GetAsync("/api/state?subject=user_other"),
            await client.PostAsJsonAsync("/api/projects", new { name = "A" }),
            await client.PostAsJsonAsync("/api/secrets/openai", new { apiKey = "fixture" }),
            await client.PostAsync("/api/references/default-project", Upload()),
            await client.PostAsync("/api/references/default-project", new StringContent("not multipart")),
            await client.PostAsJsonAsync("/api/generate", Generation("default-project")),
            await client.PostAsJsonAsync("/api/upscale", new { projectId = "default-project", generationIds = new[] { "draft" } }),
            await client.GetAsync("/api/assets/fixture")
        };
        Assert.All(responses, response => Assert.Equal(status, response.StatusCode));
        Assert.Equal(responses.Length, app.Subjects.Count);
        Assert.All(app.Subjects, subject => Assert.Equal("user_A", subject));
        Assert.False(Directory.Exists(app.Root));
        Assert.Empty(app.ProviderKeys);
    }

    [Theory]
    [InlineData("", "user-fixture")]
    [InlineData("service-fixture", "service-fixture")]
    public async Task Revocation_stops_paid_work_and_changes_without_invalidating_the_token(string serviceKey, string expected)
    {
        using var app = new TestApp(serviceKey: serviceKey);
        using var client = app.Client();
        (await client.PostAsJsonAsync("/api/secrets/openai", new { apiKey = "user-fixture" })).EnsureSuccessStatusCode();
        var created = (await client.PostAsJsonAsync("/api/generate", Generation("default-project"))).EnsureSuccessStatusCode();
        var draft = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("generations")[0];
        var asset = "/api/assets/" + draft.GetProperty("assetId").GetString();
        Assert.Equal("fixture", await client.GetStringAsync(asset));
        Assert.Equal(expected, Assert.Single(app.ProviderKeys));
        var before = await client.GetStringAsync("/api/state");
        app.Decision = AccessDecision.Denied;
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(asset)).StatusCode);
        var upscale = new { projectId = "default-project", generationIds = new[] { draft.GetProperty("id").GetString() } };
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/upscale", upscale)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/generate", Generation("default-project"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync("/api/references/default-project", Upload())).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/state")).StatusCode);
        Assert.Single(app.ProviderKeys);
        app.Decision = AccessDecision.Allowed;
        Assert.Equal(before, await client.GetStringAsync("/api/state"));
    }

    [Fact]
    public async Task Admitted_users_can_only_use_their_own_projects_and_assets()
    {
        using var app = new TestApp();
        using var owner = app.Client();
        using var other = app.Client("user_B");
        var created = await owner.PostAsJsonAsync("/api/projects", new { name = "Private" });
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("activeProjectId").GetString()!;
        var upload = await owner.PostAsync($"/api/references/{id}", Upload());
        var asset = (await upload.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("projects")[0]
            .GetProperty("references")[0].GetProperty("assetId").GetString();
        var path = $"/api/assets/{asset}";
        Assert.Equal("fixture", await owner.GetStringAsync(path));
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.DeleteAsync($"/api/projects/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsync($"/api/references/{id}", Upload())).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsJsonAsync("/api/generate", Generation(id))).StatusCode);
        Assert.Empty(app.ProviderKeys);
        app.Decision = AccessDecision.Denied;
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.GetAsync(path)).StatusCode);
    }

    private static MultipartFormDataContent Upload() => new() { { new StringContent("fixture"), "files", "note.txt" } };
    private static object Generation(string projectId) => new { projectId, prompt = "fixture", settings = new { count = 1 } };

    private sealed class TestApp(bool workOs = true, bool admission = true, string serviceKey = "") : WebApplicationFactory<Program>
    {
        private readonly SymmetricSecurityKey key = new(RandomNumberGenerator.GetBytes(32));
        public string Root { get; } = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"));
        public AccessDecision Decision { get; set; } = AccessDecision.Allowed;
        public List<string> Subjects { get; } = [];
        public List<string?> ProviderKeys { get; } = [];

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseSetting("WORKOS_CLIENT_ID", workOs ? "client_test" : "")
                .UseSetting("WORKOS_API_KEY", workOs ? "fixture" : "")
                .UseSetting("MtnAccess:BaseUrl", "https://access.test")
                .UseSetting("MtnAccess:ServiceKey", admission ? "fixture" : "");
            builder.ConfigureServices(services =>
            {
                services.AddSingleton(_ => new PixlForgeStore(Root, "", "", "", serviceKey));
                services.AddHttpClient("MtnAccess").ConfigurePrimaryHttpMessageHandler(() => new Admission(this));
                services.PostConfigure<JwtBearerOptions>("Bearer", options =>
                {
                    options.TokenValidationParameters.IssuerSigningKeyResolver = null;
                    options.TokenValidationParameters.IssuerSigningKey = key;
                });
                services.AddHttpClient("openai").ConfigurePrimaryHttpMessageHandler(() => new Provider(ProviderKeys));
            });
        }

        public HttpClient Client(string? subject = "user_A", string clientId = "client_test")
        {
            var client = CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
            if (subject is null) return client;
            var jwt = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = "https://api.workos.com/",
                Claims = new Dictionary<string, object> { ["sub"] = subject, ["client_id"] = clientId },
                SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.HmacSha256)
            });
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
            return client;
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
        }
    }

    private sealed class Admission(TestApp app) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal("https://access.test/api/access/v1/decision", request.RequestUri!.AbsoluteUri);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
            Assert.Equal("pixlforge", body.GetProperty("product").GetString());
            Assert.Equal("join", body.GetProperty("action").GetString());
            app.Subjects.Add(body.GetProperty("subject").GetString()!);
            if (app.Decision == AccessDecision.Unavailable) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { allowed = app.Decision == AccessDecision.Allowed })
            };
        }
    }

    private sealed class Provider(List<string?> keys) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            keys.Add(request.Headers.Authorization?.Parameter);
            var data = new[] { new { b64_json = Convert.ToBase64String("fixture"u8) } };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { data }) });
        }
    }
}

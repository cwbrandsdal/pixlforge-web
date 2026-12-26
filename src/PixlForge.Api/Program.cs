using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.IdentityModel.Tokens;
using Mtn.Access;
using SkiaSharp;

var builder = WebApplication.CreateBuilder(args);

var workOs = WorkOsOptions.FromConfiguration(builder.Configuration);
var persistence = PixlForgePersistenceOptions.FromConfiguration(builder.Configuration, builder.Environment);

builder.Services.AddOpenApi();
builder.Services.AddMtnAccess("pixlforge");
builder.Services.AddHttpClient("openai", client =>
{
    client.Timeout = TimeSpan.FromMinutes(8);
});
builder.Services.AddSingleton(_ => new PixlForgeStore(
    persistence.DataRoot,
    persistence.SqlConnectionString,
    persistence.AzureBlobConnectionString,
    persistence.AzureBlobContainer,
    Environment.GetEnvironmentVariable("OPENAI_API_KEY")));
builder.Services.AddCors(options =>
{
    options.AddPolicy("dev", policy =>
    {
        policy
            .WithOrigins("http://localhost:5173", "http://127.0.0.1:5173")
            .AllowAnyHeader()
            .AllowAnyMethod();
    });
});

if (workOs.IsConfigured)
{
    builder.Services
        .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
        .AddJwtBearer(options =>
        {
            options.MapInboundClaims = false;
            options.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuers = [
                    "https://api.workos.com/",
                    "https://api.workos.com",
                    $"https://api.workos.com/user_management/{workOs.ClientId}"
                ],
                ValidateAudience = false,
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,
                IssuerSigningKeyResolver = WorkOsJwksCache.ResolveSigningKeys(workOs.JwksUri)
            };
            options.Events = new JwtBearerEvents
            {
                OnTokenValidated = context =>
                {
                    if (context.Principal?.FindFirstValue("client_id") != workOs.ClientId ||
                        string.IsNullOrWhiteSpace(context.Principal.FindFirstValue("sub")))
                        context.Fail("Expected a PixlForge access token with a WorkOS subject.");
                    return Task.CompletedTask;
                },
                OnAuthenticationFailed = context =>
                {
                    var logger = context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("WorkOSJwt");
                    logger.LogWarning(context.Exception, "WorkOS JWT validation failed.");
                    return Task.CompletedTask;
                }
            };
        });

    builder.Services.AddAuthorization();
}

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.UseCors("dev");
}

app.UseDefaultFiles();
app.UseStaticFiles();
app.UseHttpsRedirection();

if (workOs.IsConfigured)
{
    app.UseAuthentication();
    app.UseAuthorization();
}

// Run before minimal API model binding can read or spool uploaded files.
app.Use(async (context, next) =>
{
    if (!context.Request.Path.StartsWithSegments("/api") ||
        context.GetEndpoint()?.Metadata.GetMetadata<IAllowAnonymous>() is not null)
    {
        await next(context);
        return;
    }

    context.Response.Headers.CacheControl = "no-store";
    var decision = AccessDecision.Unavailable;
    if (workOs.IsConfigured)
    {
        var subject = context.User.FindFirstValue("sub");
        if (context.User.Identity?.IsAuthenticated != true || string.IsNullOrWhiteSpace(subject))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        decision = await context.RequestServices.GetRequiredService<IMtnAccess>()
            .CheckAsync(subject, context.RequestAborted);
    }
    if (decision != AccessDecision.Allowed)
    {
        var denied = decision == AccessDecision.Denied;
        context.Response.ContentType = "text/plain; charset=utf-8";
        context.Response.StatusCode = denied ? StatusCodes.Status403Forbidden : StatusCodes.Status503ServiceUnavailable;
        if (!denied) context.Response.Headers.RetryAfter = "30";
        await context.Response.WriteAsync(denied
            ? "Your MTN ID needs an invitation to use PixlForge."
            : "PixlForge could not verify access. Please try again shortly.");
        return;
    }

    try { await next(context); }
    catch (ProjectNotFoundException) { context.Response.StatusCode = StatusCodes.Status404NotFound; }
});

var api = app.MapGroup("/api");
if (workOs.IsConfigured)
{
    api.RequireAuthorization();
}

app.MapGet("/api/auth/config", () => Results.Ok(new
{
    configured = workOs.IsConfigured,
    clientId = workOs.ClientId,
    apiHostname = workOs.ApiHostname
})).AllowAnonymous();

app.MapGet("/api/auth/debug", (HttpContext context) =>
{
    var header = context.Request.Headers.Authorization.ToString();
    var token = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header["Bearer ".Length..].Trim() : "";
    if (string.IsNullOrWhiteSpace(token)) return Results.Ok(new { hasBearer = false });

    var parts = token.Split('.');
    if (parts.Length < 2) return Results.Ok(new { hasBearer = true, jwtLike = false });

    var jwtHeader = DecodeJwtPart(parts[0]);
    var jwtPayload = DecodeJwtPart(parts[1]);
    return Results.Ok(new
    {
        hasBearer = true,
        jwtLike = true,
        header = PickJwtFields(jwtHeader, ["alg", "kid", "typ"]),
        claims = PickJwtFields(jwtPayload, ["iss", "aud", "azp", "sub", "sid", "org_id", "role", "exp", "iat"]),
        expectedIssuers = new[] { "https://api.workos.com/", "https://api.workos.com" },
        jwks = workOs.JwksUri
    });
}).AllowAnonymous();

app.MapGet("/api/health", () => Results.Ok(new
{
    app = "PixlForge",
    status = "ok",
    utc = DateTimeOffset.UtcNow
})).AllowAnonymous();

api.MapGet("/me", (ClaimsPrincipal user) => Results.Ok(UserProfile.From(user)));
api.MapGet("/state", async (ClaimsPrincipal user, PixlForgeStore store) => Results.Ok(await store.Load(UserKey(user))));
api.MapPost("/settings", async (ClaimsPrincipal user, PixlForgeStore store, PixlForgeSettings settings) =>
    Results.Ok(await store.UpdateSettings(UserKey(user), settings)));
api.MapPost("/projects", async (ClaimsPrincipal user, PixlForgeStore store, CreateProjectRequest request) =>
    Results.Ok(await store.CreateProject(UserKey(user), request.Name)));
api.MapPost("/projects/{projectId}/activate", async (ClaimsPrincipal user, PixlForgeStore store, string projectId) =>
    Results.Ok(await store.SetActiveProject(UserKey(user), projectId)));
api.MapDelete("/projects/{projectId}", async (ClaimsPrincipal user, PixlForgeStore store, string projectId) =>
    Results.Ok(await store.DeleteProject(UserKey(user), projectId)));
api.MapDelete("/references/{projectId}/{referenceId}", async (ClaimsPrincipal user, PixlForgeStore store, string projectId, string referenceId) =>
    Results.Ok(await store.RemoveReference(UserKey(user), projectId, referenceId)));
api.MapGet("/secrets/openai", async (ClaimsPrincipal user, PixlForgeStore store) =>
    Results.Ok(await store.GetSecretStatus(UserKey(user))));
api.MapPost("/secrets/openai", async (ClaimsPrincipal user, PixlForgeStore store, SaveOpenAiKeyRequest request) =>
    Results.Ok(await store.SaveOpenAiApiKey(UserKey(user), request.ApiKey)));
api.MapDelete("/secrets/openai", async (ClaimsPrincipal user, PixlForgeStore store) =>
    Results.Ok(await store.ClearOpenAiApiKey(UserKey(user))));

api.MapPost("/references/{projectId}", async (
    ClaimsPrincipal user,
    PixlForgeStore store,
    string projectId,
    [FromForm] IFormFileCollection files) =>
{
    var state = await store.AddReferenceFiles(UserKey(user), projectId, files);
    return Results.Ok(state);
}).DisableAntiforgery();

api.MapPost("/generate", async (
    ClaimsPrincipal user,
    PixlForgeStore store,
    IHttpClientFactory httpClientFactory,
    GenerateRequest request) =>
{
    var userKey = UserKey(user);
    var state = await store.SetActiveProject(userKey, request.ProjectId);
    var settings = await store.UpdateSettings(userKey, request.Settings);
    var project = state.Projects.First(project => project.Id == request.ProjectId);
    var apiKey = await store.GetOpenAiApiKey(userKey);
    if (string.IsNullOrWhiteSpace(apiKey))
    {
        throw new InvalidOperationException("Add an OpenAI API key before generating images.");
    }

    var prompt = await store.BuildPromptWithReferences(project, request.Prompt);
    var count = Math.Clamp(settings.Count, 1, 10);
    var model = string.IsNullOrWhiteSpace(settings.OpenAiModel) ? "gpt-image-1" : settings.OpenAiModel.Trim();
    var body = new Dictionary<string, object?>
    {
        ["model"] = model,
        ["prompt"] = prompt,
        ["n"] = count,
        ["size"] = NormalizeOpenAiSize(settings.OpenAiSize, settings.AspectRatio)
    };
    if (!string.IsNullOrWhiteSpace(settings.OpenAiQuality) && settings.OpenAiQuality != "auto") body["quality"] = settings.OpenAiQuality;
    if (!string.IsNullOrWhiteSpace(settings.OpenAiFormat) && settings.OpenAiFormat != "png") body["output_format"] = settings.OpenAiFormat;
    if (!string.IsNullOrWhiteSpace(settings.OpenAiModeration) && settings.OpenAiModeration != "auto") body["moderation"] = settings.OpenAiModeration;

    var client = httpClientFactory.CreateClient("openai");
    using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/images/generations");
    httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
    httpRequest.Content = new StringContent(JsonSerializer.Serialize(body, JsonDefaults.Options), Encoding.UTF8, "application/json");

    HttpResponseMessage response;
    try
    {
        response = await client.SendAsync(httpRequest);
    }
    catch (TaskCanceledException)
    {
        return Results.Problem(
            title: "OpenAI image generation timed out.",
            detail: "The image request took longer than 8 minutes. Try a lower image count, smaller size, or a faster model.",
            statusCode: StatusCodes.Status504GatewayTimeout);
    }
    catch (HttpRequestException error)
    {
        return Results.Problem(
            title: "OpenAI image generation request failed.",
            detail: error.Message,
            statusCode: StatusCodes.Status502BadGateway);
    }

    using (response)
    {
    var responseJson = await response.Content.ReadAsStringAsync();
    if (!response.IsSuccessStatusCode)
    {
        return Results.Problem(
            title: "OpenAI image generation failed.",
            detail: ReadOpenAiError(responseJson, response.StatusCode),
            statusCode: (int)response.StatusCode);
    }

    var openAiResponse = JsonSerializer.Deserialize<OpenAiImageResponse>(responseJson, JsonDefaults.Options)
        ?? new OpenAiImageResponse([]);
    var generations = await store.SaveOpenAiGenerations(userKey, project.Id, request.Prompt, settings, openAiResponse.Data);
    return Results.Ok(new GenerateResponse(generations));
    }
});

api.MapPost("/upscale", async (ClaimsPrincipal user, PixlForgeStore store, UpscaleRequest request) =>
{
    var generations = await store.Upscale(UserKey(user), request.ProjectId, request.GenerationIds);
    return Results.Ok(new GenerateResponse(generations));
});

api.MapDelete("/generations/{generationId}", async (ClaimsPrincipal user, PixlForgeStore store, string generationId) =>
    Results.Ok(await store.DeleteGeneration(UserKey(user), generationId)));

api.MapGet("/assets/{assetId}", async (ClaimsPrincipal user, PixlForgeStore store, string assetId) =>
{
    var asset = await store.ResolveAsset(UserKey(user), assetId);
    if (asset is null) return Results.NotFound();
    return Results.File(asset.Stream, asset.ContentType);
});

app.MapFallbackToFile("index.html");
app.Run();

static string UserKey(ClaimsPrincipal user)
{
    var id = user.FindFirstValue("sub") ?? throw new InvalidOperationException("Missing WorkOS subject.");
    return Convert.ToHexString(Encoding.UTF8.GetBytes(id)).ToLowerInvariant();
}

static Dictionary<string, object?> DecodeJwtPart(string value)
{
    try
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        padded = padded.PadRight(padded.Length + (4 - padded.Length % 4) % 4, '=');
        return JsonSerializer.Deserialize<Dictionary<string, object?>>(Encoding.UTF8.GetString(Convert.FromBase64String(padded)), JsonDefaults.Options) ?? [];
    }
    catch
    {
        return [];
    }
}

static Dictionary<string, object?> PickJwtFields(Dictionary<string, object?> source, string[] fields) =>
    fields.Where(source.ContainsKey).ToDictionary(field => field, field => source[field]);

static string NormalizeOpenAiSize(string size, string aspectRatio)
{
    if (new[] { "1024x1024", "1024x1536", "1536x1024", "auto" }.Contains(size)) return size;
    return aspectRatio switch
    {
        "16:9" or "4:3" => "1536x1024",
        "9:16" or "3:4" => "1024x1536",
        _ => "1024x1024"
    };
}

static string ReadOpenAiError(string json, System.Net.HttpStatusCode statusCode)
{
    try
    {
        var parsed = JsonSerializer.Deserialize<OpenAiErrorResponse>(json, JsonDefaults.Options);
        return parsed?.Error?.Message ?? $"OpenAI request failed with HTTP {(int)statusCode}.";
    }
    catch
    {
        return $"OpenAI request failed with HTTP {(int)statusCode}.";
    }
}

sealed class ProjectNotFoundException : Exception;

sealed class PixlForgeStore
{
    private readonly string dataRoot;
    private readonly SqlStateStore? sql;
    private readonly BlobContainerClient? blobContainer;
    private readonly string? serviceApiKey;

    public PixlForgeStore(string dataRoot, string sqlConnectionString, string azureBlobConnectionString, string azureBlobContainer, string? serviceApiKey)
    {
        this.dataRoot = dataRoot;
        this.serviceApiKey = serviceApiKey;
        Directory.CreateDirectory(dataRoot);
        sql = string.IsNullOrWhiteSpace(sqlConnectionString) ? null : new SqlStateStore(sqlConnectionString);
        if (!string.IsNullOrWhiteSpace(azureBlobConnectionString) && !string.IsNullOrWhiteSpace(azureBlobContainer))
        {
            blobContainer = new BlobContainerClient(azureBlobConnectionString, azureBlobContainer);
            blobContainer.CreateIfNotExists(PublicAccessType.None);
        }
    }

    public async Task<PixlForgeState> Load(string userKey)
    {
        var root = UserRoot(userKey);
        Directory.CreateDirectory(root);
        var statePath = StatePath(userKey);
        if (sql is not null)
        {
            var sqlState = await sql.LoadState(userKey);
            if (sqlState is not null) return NormalizeLoadedState(sqlState, userKey);

            if (File.Exists(statePath))
            {
                var migrated = await LoadFileState(userKey, statePath);
                await sql.SaveState(userKey, migrated);
                return migrated;
            }

            var created = DefaultState(userKey);
            await sql.SaveState(userKey, created);
            return created;
        }

        if (!File.Exists(statePath))
        {
            var state = DefaultState(userKey);
            await Save(userKey, state);
            return state;
        }

        return await LoadFileState(userKey, statePath);
    }

    private async Task<PixlForgeState> LoadFileState(string userKey, string statePath)
    {
        await using var stream = File.OpenRead(statePath);
        var loaded = await JsonSerializer.DeserializeAsync<PixlForgeState>(stream, JsonDefaults.Options) ?? DefaultState(userKey);
        return NormalizeLoadedState(loaded, userKey);
    }

    private PixlForgeState NormalizeLoadedState(PixlForgeState loaded, string userKey)
    {
        loaded.Settings = NormalizeSettings(loaded.Settings);
        if (loaded.Projects.Count == 0) loaded.Projects.Add(DefaultProject(userKey, loaded.Settings));
        if (!loaded.Projects.Any(project => project.Id == loaded.ActiveProjectId)) loaded.ActiveProjectId = loaded.Projects[0].Id;
        return loaded;
    }

    public async Task Save(string userKey, PixlForgeState state)
    {
        Directory.CreateDirectory(UserRoot(userKey));
        if (sql is not null)
        {
            await sql.SaveState(userKey, state);
            return;
        }

        await using var stream = File.Create(StatePath(userKey));
        await JsonSerializer.SerializeAsync(stream, state, JsonDefaults.Options);
    }

    public async Task<PixlForgeSettings> UpdateSettings(string userKey, PixlForgeSettings settings)
    {
        var state = await Load(userKey);
        state.Settings = NormalizeSettings(settings);
        await Save(userKey, state);
        return state.Settings;
    }

    public async Task<PixlForgeState> CreateProject(string userKey, string name)
    {
        var state = await Load(userKey);
        var projectName = string.IsNullOrWhiteSpace(name) ? "Untitled Project" : name.Trim();
        var project = new PixlForgeProject(
            Guid.NewGuid().ToString("n"),
            projectName,
            [],
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow);
        state.Projects.Insert(0, project);
        state.ActiveProjectId = project.Id;
        Directory.CreateDirectory(ProjectRoot(userKey, project.Id));
        await Save(userKey, state);
        return state;
    }

    private static PixlForgeProject RequireProject(PixlForgeState state, string projectId) =>
        state.Projects.FirstOrDefault(project => project.Id == projectId) ?? throw new ProjectNotFoundException();

    public async Task<PixlForgeState> SetActiveProject(string userKey, string projectId)
    {
        var state = await Load(userKey);
        RequireProject(state, projectId);
        state.ActiveProjectId = projectId;
        await Save(userKey, state);
        return state;
    }

    public async Task<PixlForgeState> DeleteProject(string userKey, string projectId)
    {
        var state = await Load(userKey);
        RequireProject(state, projectId);
        if (state.Projects.Count <= 1) throw new InvalidOperationException("At least one project is required.");
        state.Projects = state.Projects.Where(project => project.Id != projectId).ToList();
        state.Generations = state.Generations.Where(generation => generation.ProjectId != projectId).ToList();
        state.ActiveProjectId = state.Projects[0].Id;
        var root = ProjectRoot(userKey, projectId);
        if (Directory.Exists(root)) Directory.Delete(root, true);
        await Save(userKey, state);
        return state;
    }

    public async Task<PixlForgeState> AddReferenceFiles(string userKey, string projectId, IFormFileCollection files)
    {
        var state = await Load(userKey);
        var project = RequireProject(state, projectId);
        var referenceRoot = Path.Combine(ProjectRoot(userKey, projectId), "references");
        Directory.CreateDirectory(referenceRoot);

        foreach (var file in files)
        {
            if (file.Length <= 0) continue;
            var extension = Path.GetExtension(file.FileName).ToLowerInvariant();
            var id = Guid.NewGuid().ToString("n");
            var fileName = $"{PixlForgeHelpers.Slug(Path.GetFileNameWithoutExtension(file.FileName))}-{id[..8]}{extension}";
            var contentType = string.IsNullOrWhiteSpace(file.ContentType) ? PixlForgeHelpers.ContentType(fileName) : file.ContentType;
            string assetId;
            if (blobContainer is not null)
            {
                var blobName = BlobName(userKey, projectId, "uploads", id, fileName);
                await using var stream = file.OpenReadStream();
                assetId = await SaveBlobAsset(blobName, stream, contentType);
            }
            else
            {
                var target = Path.Combine(referenceRoot, fileName);
                await using (var stream = File.Create(target))
                {
                    await file.CopyToAsync(stream);
                }

                assetId = AssetId(target);
            }

            project.References.Insert(0, new ReferenceFile(
                id,
                Path.GetFileName(file.FileName),
                assetId,
                contentType,
                file.Length,
                DateTimeOffset.UtcNow));
        }

        project.UpdatedAt = DateTimeOffset.UtcNow;
        await Save(userKey, state);
        return state;
    }

    public async Task<PixlForgeState> RemoveReference(string userKey, string projectId, string referenceId)
    {
        var state = await Load(userKey);
        var project = RequireProject(state, projectId);
        var reference = project.References.FirstOrDefault(candidate => candidate.Id == referenceId);
        if (reference is not null)
        {
            await DeleteAsset(reference.AssetId);
        }
        project.References = project.References.Where(candidate => candidate.Id != referenceId).ToList();
        await Save(userKey, state);
        return state;
    }

    public async Task<string> BuildPromptWithReferences(PixlForgeProject project, string prompt)
    {
        var snippets = new List<string>();
        foreach (var reference in project.References.Take(12))
        {
            if (!reference.ContentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) &&
                !new[] { ".txt", ".md", ".json", ".csv", ".svg", ".html", ".xml", ".yaml", ".yml" }.Contains(Path.GetExtension(reference.Name).ToLowerInvariant()))
            {
                continue;
            }

            var text = await ReadAssetText(reference.AssetId);
            if (string.IsNullOrWhiteSpace(text)) continue;
            if (text.Length > 2500) text = text[..2500] + "\n[truncated]";
            snippets.Add($"{reference.Name}:\n{text}");
        }

        if (snippets.Count == 0) return prompt.Trim();
        return $"{prompt.Trim()}\n\nReference document excerpts:\n{string.Join("\n\n", snippets)}";
    }

    public async Task<List<ImageGeneration>> SaveOpenAiGenerations(string userKey, string projectId, string prompt, PixlForgeSettings settings, List<OpenAiImageData> images)
    {
        var state = await Load(userKey);
        RequireProject(state, projectId);
        var outputRoot = Path.Combine(ProjectRoot(userKey, projectId), "generations", DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss"));
        Directory.CreateDirectory(outputRoot);
        var batchId = Guid.NewGuid().ToString("n");
        var created = new List<ImageGeneration>();
        for (var index = 0; index < images.Count; index++)
        {
            var item = images[index];
            var bytes = !string.IsNullOrWhiteSpace(item.B64Json)
                ? Convert.FromBase64String(item.B64Json)
                : await DownloadImage(item.Url);
            var extension = settings.OpenAiFormat == "jpeg" ? ".jpg" : settings.OpenAiFormat == "webp" ? ".webp" : ".png";
            var fileName = $"{PixlForgeHelpers.Slug(prompt)}-{index + 1}{extension}";
            var contentType = PixlForgeHelpers.ContentType(fileName);
            var assetId = await SaveBytesAsset(userKey, projectId, "generations", batchId, fileName, bytes, contentType, outputRoot);
            created.Add(new ImageGeneration(
                Guid.NewGuid().ToString("n"),
                projectId,
                prompt,
                "openai",
                "draft",
                "",
                assetId,
                "completed",
                "",
                DateTimeOffset.UtcNow,
                settings.OpenAiModel,
                settings.OpenAiSize,
                batchId,
                index + 1));
        }

        state.Generations = created.Concat(state.Generations).Take(400).ToList();
        await Save(userKey, state);
        return created;
    }

    public async Task<List<ImageGeneration>> Upscale(string userKey, string projectId, List<string> generationIds)
    {
        var state = await Load(userKey);
        RequireProject(state, projectId);
        var selected = state.Generations
            .Where(generation => generation.ProjectId == projectId && generation.Kind != "final" && generationIds.Contains(generation.Id))
            .ToList();
        if (selected.Count == 0) throw new InvalidOperationException("Select at least one draft first.");
        var outputRoot = Path.Combine(ProjectRoot(userKey, projectId), "upscaled", DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss"));
        Directory.CreateDirectory(outputRoot);
        var batchId = Guid.NewGuid().ToString("n");
        var results = new List<ImageGeneration>();
        for (var index = 0; index < selected.Count; index++)
        {
            var source = selected[index];
            await using var sourceStream = await OpenAssetStream(source.AssetId);
            if (sourceStream is null) continue;
            using var image = SKBitmap.Decode(sourceStream);
            if (image is null) continue;
            var target = Get4kTarget(image.Width, image.Height);
            var fileName = $"{PixlForgeHelpers.Slug(source.Prompt)}-4k-{index + 1}.png";
            var outputPath = Path.Combine(outputRoot, fileName);
            using var scaled = image.Resize(new SKImageInfo(target.Width, target.Height), SKSamplingOptions.Default);
            if (scaled is null) continue;
            using var skImage = SKImage.FromBitmap(scaled);
            using var encoded = skImage.Encode(SKEncodedImageFormat.Png, 95);
            await using var memory = new MemoryStream();
            encoded.SaveTo(memory);
            var bytes = memory.ToArray();
            var assetId = await SaveBytesAsset(userKey, projectId, "upscaled", batchId, fileName, bytes, "image/png", outputRoot);
            results.Add(new ImageGeneration(
                Guid.NewGuid().ToString("n"),
                projectId,
                source.Prompt,
                "local",
                "final",
                source.Id,
                assetId,
                "completed",
                "",
                DateTimeOffset.UtcNow,
                "PixlForge local upscaler",
                $"{target.Width}x{target.Height}",
                batchId,
                index + 1));
        }

        state.Generations = results.Concat(state.Generations).Take(400).ToList();
        await Save(userKey, state);
        return results;
    }

    public async Task<PixlForgeState> DeleteGeneration(string userKey, string generationId)
    {
        var state = await Load(userKey);
        var generation = state.Generations.FirstOrDefault(candidate => candidate.Id == generationId);
        if (generation is not null)
        {
            await DeleteAsset(generation.AssetId);
        }
        state.Generations = state.Generations.Where(candidate => candidate.Id != generationId).ToList();
        await Save(userKey, state);
        return state;
    }

    public async Task<SecretStatus> GetSecretStatus(string userKey)
    {
        var envKey = !string.IsNullOrWhiteSpace(serviceApiKey);
        var saved = sql is not null
            ? !string.IsNullOrWhiteSpace(await sql.LoadSecret(userKey, "openai-api-key")) || File.Exists(OpenAiKeyPath(userKey))
            : File.Exists(OpenAiKeyPath(userKey));
        return new SecretStatus(saved, envKey);
    }

    public async Task<string> GetOpenAiApiKey(string userKey)
    {
        if (!string.IsNullOrWhiteSpace(serviceApiKey)) return serviceApiKey.Trim();
        if (sql is not null)
        {
            var saved = await sql.LoadSecret(userKey, "openai-api-key");
            if (!string.IsNullOrWhiteSpace(saved)) return saved.Trim();
        }

        var path = OpenAiKeyPath(userKey);
        var fileKey = File.Exists(path) ? (await File.ReadAllTextAsync(path)).Trim() : "";
        if (!string.IsNullOrWhiteSpace(fileKey) && sql is not null) await sql.SaveSecret(userKey, "openai-api-key", fileKey);
        return fileKey;
    }

    public async Task<SecretStatus> SaveOpenAiApiKey(string userKey, string apiKey)
    {
        Directory.CreateDirectory(UserRoot(userKey));
        if (string.IsNullOrWhiteSpace(apiKey)) return await ClearOpenAiApiKey(userKey);
        if (sql is not null)
        {
            await sql.SaveSecret(userKey, "openai-api-key", apiKey.Trim());
            var filePath = OpenAiKeyPath(userKey);
            if (File.Exists(filePath)) File.Delete(filePath);
            return await GetSecretStatus(userKey);
        }

        await File.WriteAllTextAsync(OpenAiKeyPath(userKey), apiKey.Trim());
        return await GetSecretStatus(userKey);
    }

    public async Task<SecretStatus> ClearOpenAiApiKey(string userKey)
    {
        if (sql is not null) await sql.DeleteSecret(userKey, "openai-api-key");
        var path = OpenAiKeyPath(userKey);
        if (File.Exists(path)) File.Delete(path);
        return await GetSecretStatus(userKey);
    }

    public async Task<ResolvedAsset?> ResolveAsset(string userKey, string assetId)
    {
        // Asset IDs identify storage locations. Only the owner's current project state grants access.
        var state = await Load(userKey);
        if (!state.Projects.Any(p => p.References.Any(r => r.AssetId == assetId)) &&
            !state.Generations.Any(g => g.AssetId == assetId)) return null;

        if (TryGetBlobName(assetId, out var blobName) && blobContainer is not null)
        {
            var blob = blobContainer.GetBlobClient(blobName);
            if (!await blob.ExistsAsync()) return null;
            var properties = await blob.GetPropertiesAsync();
            return new ResolvedAsset(await blob.OpenReadAsync(), properties.Value.ContentType);
        }

        var path = AssetPath(assetId);
        if (path is null || !Path.GetFullPath(path).StartsWith(Path.GetFullPath(dataRoot)) || !File.Exists(path)) return null;
        return new ResolvedAsset(File.OpenRead(path), PixlForgeHelpers.ContentType(path));
    }

    private PixlForgeState DefaultState(string userKey)
    {
        var settings = NormalizeSettings(null);
        return new PixlForgeState(settings, [DefaultProject(userKey, settings)], "default-project", []);
    }

    private PixlForgeProject DefaultProject(string userKey, PixlForgeSettings settings)
    {
        Directory.CreateDirectory(ProjectRoot(userKey, "default-project"));
        return new PixlForgeProject("default-project", "Default Project", [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
    }

    private static PixlForgeSettings NormalizeSettings(PixlForgeSettings? settings)
    {
        var merged = settings ?? new PixlForgeSettings();
        merged.OpenAiModel = string.IsNullOrWhiteSpace(merged.OpenAiModel) ? "gpt-image-1" : merged.OpenAiModel;
        merged.OpenAiSize = string.IsNullOrWhiteSpace(merged.OpenAiSize) ? "1024x1024" : merged.OpenAiSize;
        merged.OpenAiQuality = string.IsNullOrWhiteSpace(merged.OpenAiQuality) ? "auto" : merged.OpenAiQuality;
        merged.OpenAiFormat = string.IsNullOrWhiteSpace(merged.OpenAiFormat) ? "png" : merged.OpenAiFormat;
        merged.OpenAiModeration = string.IsNullOrWhiteSpace(merged.OpenAiModeration) ? "auto" : merged.OpenAiModeration;
        merged.AspectRatio = new[] { "1:1", "16:9", "9:16", "4:3", "3:4" }.Contains(merged.AspectRatio) ? merged.AspectRatio : "1:1";
        merged.Count = Math.Clamp(merged.Count <= 0 ? 3 : merged.Count, 1, 10);
        return merged;
    }

    private string UserRoot(string userKey) => Path.Combine(dataRoot, "users", userKey);
    private string StatePath(string userKey) => Path.Combine(UserRoot(userKey), "state.json");
    private string OpenAiKeyPath(string userKey) => Path.Combine(UserRoot(userKey), "openai.key");
    private string ProjectRoot(string userKey, string projectId) => Path.Combine(UserRoot(userKey), "projects", projectId);

    private string AssetId(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var id = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(fullPath))).ToLowerInvariant();
        Directory.CreateDirectory(dataRoot);
        File.WriteAllText(Path.Combine(dataRoot, $"{id}.asset"), fullPath);
        return id;
    }

    private string? AssetPath(string assetId)
    {
        var map = Path.Combine(dataRoot, $"{assetId}.asset");
        return File.Exists(map) ? File.ReadAllText(map) : null;
    }

    private async Task<string> SaveBytesAsset(string userKey, string projectId, string category, string groupId, string fileName, byte[] bytes, string contentType, string localRoot)
    {
        if (blobContainer is not null)
        {
            var blobName = BlobName(userKey, projectId, category, groupId, fileName);
            await using var stream = new MemoryStream(bytes);
            return await SaveBlobAsset(blobName, stream, contentType);
        }

        Directory.CreateDirectory(localRoot);
        var path = Path.Combine(localRoot, fileName);
        await File.WriteAllBytesAsync(path, bytes);
        return AssetId(path);
    }

    private async Task<string> SaveBlobAsset(string blobName, Stream stream, string contentType)
    {
        var blob = blobContainer!.GetBlobClient(blobName);
        await blob.UploadAsync(stream, new BlobUploadOptions
        {
            HttpHeaders = new BlobHttpHeaders { ContentType = contentType }
        });
        return BlobAssetId(blobName);
    }

    private async Task<string> ReadAssetText(string assetId)
    {
        await using var stream = await OpenAssetStream(assetId);
        if (stream is null) return "";
        using var reader = new StreamReader(stream, Encoding.UTF8, true);
        return await reader.ReadToEndAsync();
    }

    private async Task<Stream?> OpenAssetStream(string assetId)
    {
        if (TryGetBlobName(assetId, out var blobName) && blobContainer is not null)
        {
            var blob = blobContainer.GetBlobClient(blobName);
            return await blob.ExistsAsync() ? await blob.OpenReadAsync() : null;
        }

        var path = AssetPath(assetId);
        if (path is null || !Path.GetFullPath(path).StartsWith(Path.GetFullPath(dataRoot)) || !File.Exists(path)) return null;
        return File.OpenRead(path);
    }

    private async Task DeleteAsset(string assetId)
    {
        if (TryGetBlobName(assetId, out var blobName) && blobContainer is not null)
        {
            await blobContainer.DeleteBlobIfExistsAsync(blobName);
            return;
        }

        var path = AssetPath(assetId);
        if (path is not null && File.Exists(path)) File.Delete(path);
    }

    private static string BlobName(string userKey, string projectId, string category, string groupId, string fileName) =>
        string.Join('/', [
            "users",
            PixlForgeHelpers.Slug(userKey),
            "projects",
            PixlForgeHelpers.Slug(projectId),
            PixlForgeHelpers.Slug(category),
            PixlForgeHelpers.Slug(groupId),
            PixlForgeHelpers.Slug(Path.GetFileNameWithoutExtension(fileName)) + Path.GetExtension(fileName).ToLowerInvariant()
        ]);

    private static string BlobAssetId(string blobName) =>
        "az-" + Convert.ToBase64String(Encoding.UTF8.GetBytes(blobName)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static bool TryGetBlobName(string assetId, out string blobName)
    {
        blobName = "";
        if (!assetId.StartsWith("az-", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            var encoded = assetId[3..].Replace('-', '+').Replace('_', '/');
            encoded = encoded.PadRight(encoded.Length + (4 - encoded.Length % 4) % 4, '=');
            blobName = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
            return !string.IsNullOrWhiteSpace(blobName);
        }
        catch
        {
            return false;
        }
    }

    private static (int Width, int Height) Get4kTarget(int width, int height)
    {
        var longEdge = width == height ? 4096d : 3840d;
        var scale = Math.Max(1, longEdge / Math.Max(width, height));
        return (MakeEven((int)Math.Round(width * scale)), MakeEven((int)Math.Round(height * scale)));
    }

    private static int MakeEven(int value) => Math.Max(2, value % 2 == 0 ? value : value + 1);

    private static async Task<byte[]> DownloadImage(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) throw new InvalidOperationException("OpenAI did not return image data.");
        using var client = new HttpClient();
        return await client.GetByteArrayAsync(url);
    }
}

static class JsonDefaults
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
}

static class PixlForgeHelpers
{
    public static string Slug(string value)
    {
        var chars = value.ToLowerInvariant().Select(ch => char.IsLetterOrDigit(ch) ? ch : '-').ToArray();
        var slug = string.Join("-", new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
        return string.IsNullOrWhiteSpace(slug) ? "pixlforge" : slug[..Math.Min(slug.Length, 80)];
    }

    public static string ContentType(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".gif" => "image/gif",
        ".svg" => "image/svg+xml",
        ".txt" or ".md" => "text/plain",
        ".json" => "application/json",
        ".pdf" => "application/pdf",
        _ => "image/png"
    };
}

sealed record UserProfile(string? Subject, string? Email, string? OrganizationId, string? Role, string[] Permissions)
{
    public static UserProfile From(ClaimsPrincipal user) => new(
        user.FindFirstValue("sub"),
        user.FindFirstValue(ClaimTypes.Email) ?? user.FindFirstValue("email"),
        user.FindFirstValue("org_id"),
        user.FindFirstValue(ClaimTypes.Role) ?? user.FindFirstValue("role"),
        user.FindAll("permissions").Select(claim => claim.Value).ToArray());
}

sealed record WorkOsOptions(string ClientId, string ApiKey, string ApiHostname)
{
    public bool IsConfigured => !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(ApiKey);
    public string JwksUri => $"https://api.workos.com/sso/jwks/{ClientId}";

    public static WorkOsOptions FromConfiguration(IConfiguration configuration) =>
        new(
            configuration["WORKOS_CLIENT_ID"] ?? "",
            configuration["WORKOS_API_KEY"] ?? "",
            configuration["WORKOS_API_HOSTNAME"] ?? "api.workos.com");
}

sealed record PixlForgePersistenceOptions(string DataRoot, string SqlConnectionString, string AzureBlobConnectionString, string AzureBlobContainer)
{
    public static PixlForgePersistenceOptions FromConfiguration(IConfiguration configuration, IHostEnvironment environment)
    {
        var dataRoot = configuration["PIXLFORGE_DATA_ROOT"]
            ?? (environment.IsProduction()
                ? "/var/lib/pixlforge-web"
                : Path.Combine(environment.ContentRootPath, "App_Data"));

        return new PixlForgePersistenceOptions(
            dataRoot,
            configuration["PIXLFORGE_SQL_CONNECTION"] ?? "",
            configuration["PIXLFORGE_AZURE_BLOB_CONNECTION"] ?? "",
            configuration["PIXLFORGE_AZURE_BLOB_CONTAINER"] ?? "pixlforge");
    }
}

sealed class SqlStateStore(string connectionString)
{
    private readonly SemaphoreSlim schemaGate = new(1, 1);
    private bool schemaReady;

    public async Task<PixlForgeState?> LoadState(string userKey)
    {
        await EnsureSchema();
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "select StateJson from dbo.PixlForgeUserState where UserKey = @UserKey;";
        command.Parameters.AddWithValue("@UserKey", userKey);
        var value = await command.ExecuteScalarAsync();
        return value is string json
            ? JsonSerializer.Deserialize<PixlForgeState>(json, JsonDefaults.Options)
            : null;
    }

    public async Task SaveState(string userKey, PixlForgeState state)
    {
        await EnsureSchema();
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            set xact_abort on;
            begin transaction;
            update dbo.PixlForgeUserState
            set StateJson = @StateJson, UpdatedAt = sysdatetimeoffset()
            where UserKey = @UserKey;
            if @@rowcount = 0
                insert into dbo.PixlForgeUserState (UserKey, StateJson) values (@UserKey, @StateJson);
            commit transaction;
            """;
        command.Parameters.AddWithValue("@UserKey", userKey);
        command.Parameters.AddWithValue("@StateJson", JsonSerializer.Serialize(state, JsonDefaults.Options));
        await command.ExecuteNonQueryAsync();
    }

    public async Task<string> LoadSecret(string userKey, string secretName)
    {
        await EnsureSchema();
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            select SecretValue
            from dbo.PixlForgeSecrets
            where UserKey = @UserKey and SecretName = @SecretName;
            """;
        command.Parameters.AddWithValue("@UserKey", userKey);
        command.Parameters.AddWithValue("@SecretName", secretName);
        var value = await command.ExecuteScalarAsync();
        return value as string ?? "";
    }

    public async Task SaveSecret(string userKey, string secretName, string secretValue)
    {
        await EnsureSchema();
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            set xact_abort on;
            begin transaction;
            update dbo.PixlForgeSecrets
            set SecretValue = @SecretValue, UpdatedAt = sysdatetimeoffset()
            where UserKey = @UserKey and SecretName = @SecretName;
            if @@rowcount = 0
                insert into dbo.PixlForgeSecrets (UserKey, SecretName, SecretValue) values (@UserKey, @SecretName, @SecretValue);
            commit transaction;
            """;
        command.Parameters.AddWithValue("@UserKey", userKey);
        command.Parameters.AddWithValue("@SecretName", secretName);
        command.Parameters.AddWithValue("@SecretValue", secretValue);
        await command.ExecuteNonQueryAsync();
    }

    public async Task DeleteSecret(string userKey, string secretName)
    {
        await EnsureSchema();
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            delete from dbo.PixlForgeSecrets
            where UserKey = @UserKey and SecretName = @SecretName;
            """;
        command.Parameters.AddWithValue("@UserKey", userKey);
        command.Parameters.AddWithValue("@SecretName", secretName);
        await command.ExecuteNonQueryAsync();
    }

    private async Task EnsureSchema()
    {
        if (schemaReady) return;
        await schemaGate.WaitAsync();
        try
        {
            if (schemaReady) return;
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                if object_id(N'dbo.PixlForgeUserState', N'U') is null
                begin
                    create table dbo.PixlForgeUserState
                    (
                        UserKey nvarchar(256) not null constraint PK_PixlForgeUserState primary key,
                        StateJson nvarchar(max) not null,
                        UpdatedAt datetimeoffset not null constraint DF_PixlForgeUserState_UpdatedAt default sysdatetimeoffset()
                    );
                end;

                if object_id(N'dbo.PixlForgeSecrets', N'U') is null
                begin
                    create table dbo.PixlForgeSecrets
                    (
                        UserKey nvarchar(256) not null,
                        SecretName nvarchar(128) not null,
                        SecretValue nvarchar(max) not null,
                        UpdatedAt datetimeoffset not null constraint DF_PixlForgeSecrets_UpdatedAt default sysdatetimeoffset(),
                        constraint PK_PixlForgeSecrets primary key (UserKey, SecretName)
                    );
                end;
                """;
            await command.ExecuteNonQueryAsync();
            schemaReady = true;
        }
        finally
        {
            schemaGate.Release();
        }
    }
}

static class WorkOsJwksCache
{
    private static readonly HttpClient HttpClient = new();
    private static readonly object Gate = new();
    private static IReadOnlyCollection<SecurityKey> keys = [];
    private static DateTimeOffset expiresAt = DateTimeOffset.MinValue;

    public static IssuerSigningKeyResolver ResolveSigningKeys(string jwksUri) =>
        (_, _, _, _) =>
        {
            lock (Gate)
            {
                if (DateTimeOffset.UtcNow < expiresAt && keys.Count > 0) return keys;
                var jwks = HttpClient.GetStringAsync(jwksUri).GetAwaiter().GetResult();
                keys = new JsonWebKeySet(jwks).Keys.Cast<SecurityKey>().ToArray();
                expiresAt = DateTimeOffset.UtcNow.AddHours(6);
                return keys;
            }
        };
}

sealed class PixlForgeState(PixlForgeSettings settings, List<PixlForgeProject> projects, string activeProjectId, List<ImageGeneration> generations)
{
    public PixlForgeSettings Settings { get; set; } = settings;
    public List<PixlForgeProject> Projects { get; set; } = projects;
    public string ActiveProjectId { get; set; } = activeProjectId;
    public List<ImageGeneration> Generations { get; set; } = generations;
}
sealed class PixlForgeProject(string id, string name, List<ReferenceFile> references, DateTimeOffset createdAt, DateTimeOffset updatedAt)
{
    public string Id { get; set; } = id;
    public string Name { get; set; } = name;
    public List<ReferenceFile> References { get; set; } = references;
    public DateTimeOffset CreatedAt { get; set; } = createdAt;
    public DateTimeOffset UpdatedAt { get; set; } = updatedAt;
}
sealed record ReferenceFile(string Id, string Name, string AssetId, string ContentType, long Size, DateTimeOffset AddedAt);
sealed record ImageGeneration(string Id, string ProjectId, string Prompt, string Provider, string Kind, string ParentGenerationId, string AssetId, string Status, string Error, DateTimeOffset CreatedAt, string Model, string Size, string BatchId, int Index);
sealed class PixlForgeSettings
{
    public int Count { get; set; } = 3;
    public string AspectRatio { get; set; } = "1:1";
    public string OpenAiModel { get; set; } = "gpt-image-1";
    public string OpenAiSize { get; set; } = "1024x1024";
    public string OpenAiQuality { get; set; } = "auto";
    public string OpenAiFormat { get; set; } = "png";
    public string OpenAiModeration { get; set; } = "auto";
}
sealed record SecretStatus(bool OpenAiApiKeySaved, bool OpenAiApiKeyFromEnv);
sealed record CreateProjectRequest(string Name);
sealed record SaveOpenAiKeyRequest(string ApiKey);
sealed record GenerateRequest(string ProjectId, string Prompt, PixlForgeSettings Settings);
sealed record UpscaleRequest(string ProjectId, List<string> GenerationIds);
sealed record GenerateResponse(List<ImageGeneration> Generations);
sealed record ResolvedAsset(Stream Stream, string ContentType);
sealed record OpenAiImageResponse(List<OpenAiImageData> Data);
sealed record OpenAiImageData([property: JsonPropertyName("b64_json")] string? B64Json, string? Url);
sealed record OpenAiErrorResponse(OpenAiError? Error);
sealed record OpenAiError(string? Message);

# PixlForge Web

PixlForge Web is the ASP.NET Core and React version of PixlForge, secured with WorkOS AuthKit.

## User Access

PixlForge Web requires a current `pixlforge` grant in MTN Auth. Keep the product restricted
and grant approved WorkOS subjects before rollout. The API checks the signed token's `client_id`
and `sub` and asks MTN Auth on every protected request, including asset downloads. An invitation
refusal returns 403. Missing server configuration or an unavailable decision returns 503.
The app shell, health check and AuthKit configuration and diagnostics remain public.

Projects, references and images belong to their creator. The web client loads previews with a
bearer token, so direct asset URLs no longer work as public links. Release the client and API together.
The separate desktop application is unaffected.

## Structure

- `src/PixlForge.Api` - .NET backend, static host, JWT-protected API endpoints.
- `src/pixlforge.client` - React frontend using `@workos-inc/authkit-react`.
- `scripts` - local build, SecretStore, and Coruscant publish helpers.

## Secrets

The app expects runtime environment variables. On this Windows machine, use SecretStore names:

- `WorkOS.PixlForge.ClientId`
- `WorkOS.PixlForge.ApiKey`
- `WorkOS.PixlForge.ApiHostname` optional, defaults to `api.workos.com`
- `PixlForge.Sql.ConnectionString` optional, enables SQL Server persistence for user state and saved OpenAI API keys.
- `PixlForge.AzureBlob.ConnectionString` optional, enables Azure Blob Storage for uploaded prompt files, references, generated images, and upscaled outputs.
- `PixlForge.AzureBlob.Container` optional, defaults to `pixlforge`.

The local helper reads those names and sets process-only environment variables:

```powershell
.\scripts\Start-Dev.ps1
```

Supply `MtnAccess__BaseUrl` (the MTN Auth HTTPS origin) and `MtnAccess__ServiceKey` (the server-only
credential for `pixlforge`) separately through the runtime configuration. The helper does not provision
these settings. Keep service credentials out of the browser.

Generation keeps the existing funding order. If `OPENAI_API_KEY` is configured, the service key takes
precedence over a user's saved key. Leave it unset for user-funded generation. The workspace identifies
the active source. Admission does not set a spend or storage budget. The existing limit of 10 images
per request still applies.

## Development

```powershell
dotnet restore
Push-Location src\pixlforge.client
npm install
Pop-Location
.\scripts\Start-Dev.ps1
```

The frontend runs on `http://localhost:5173` and proxies API calls to the .NET backend.

Run `dotnet test PixlForge.Web.slnx` for local admission, ownership and provider tests.
They use synthetic tokens, fake access and generation responses, and isolated file storage.

## Publish Build

```powershell
.\scripts\Build-Publish.ps1
```

Output is written to `publish\pixlforge-web`. Deploying that output to Coruscant and writing GoDaddy DNS are guarded infrastructure operations.

## Persistence

PixlForge stores generated image/reference files under `PIXLFORGE_DATA_ROOT`. Production defaults to `/var/lib/pixlforge-web`, outside the deploy directory, so files survive app publishes.

When `PIXLFORGE_SQL_CONNECTION` is set, user settings, projects, generation history, and saved OpenAI API keys are persisted in SQL Server. File storage remains on `PIXLFORGE_DATA_ROOT` for image and reference binaries. If SQL is not configured, the app falls back to the local JSON file store under the data root.

When `PIXLFORGE_AZURE_BLOB_CONNECTION` is set, new uploaded prompt/reference files and generated images are stored in Azure Blob Storage instead of the local data root. SQL Server remains the metadata store. Existing local assets continue to resolve from `PIXLFORGE_DATA_ROOT`.

## Azure Blob Setup

Create these Azure resources:

- Resource group: any existing group is fine, or create `rg-pixlforge-prod`.
- Storage account: globally unique name, for example `pixlforgeprod`.
- Blob container: `pixlforge`.
- Public access: disabled/private container.
- Access tier: Hot for active generation work. Azure lifecycle rules can move old blobs to Cool or Archive later.
- Redundancy: LRS is acceptable for low-cost single-region use; choose ZRS/GRS if regional resilience matters more.

Store the storage connection string locally with:

```powershell
Set-Secret -Name PixlForge.AzureBlob.ConnectionString
Set-Secret -Name PixlForge.AzureBlob.Container -Secret pixlforge
```

For Coruscant, set `PIXLFORGE_AZURE_BLOB_CONNECTION` and `PIXLFORGE_AZURE_BLOB_CONTAINER` in `/etc/pixlforge-web/pixlforge-web.env`, without committing the connection string.

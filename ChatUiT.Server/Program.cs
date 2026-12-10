using Azure.Core;
using Azure.Identity;
using ChatUiT.Server;
using ChatUiT.Server.Errors;
using ChatUiT.Server.Hubs;
using ChatUiT.Server.Models;
using ChatUiT.Server.Services;
using ChatUiT.Server.Services.AiProviders;
using ChatUiT.Server.Services.AiProviders.Images;
using ChatUiT.Server.Services.AiProviders.Protocols;
using ChatUiT.Server.Services.TokenCounting;
using ChatUiT.Server.Services.Agents;
using ChatUiT.Server.Services.ApiCatalog;
using ChatUiT.Server.Services.ResponsesApi;
using ChatUiT.Server.Services.Directory;
using ChatUiT.Server.Services.Encryption;
using ChatUiT.Server.Services.Files;
using ChatUiT.Server.Services.Insights;
using ChatUiT.Server.Services.Knowledge;
using ChatUiT.Server.Services.MediaGenerations;
using ChatUiT.Server.Services.OfficeSignIn;
using ChatUiT.Server.Services.Tools;
using ChatUiT.Server.Services.Training;
using ChatUiT.Server.Telemetry;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Identity.Web;
using Microsoft.IdentityModel.Logging;

var builder = WebApplication.CreateBuilder(args);

builder.AddAppTelemetry();

DeploymentConfiguration.ThrowIfIncomplete(builder.Configuration);

if (builder.Environment.IsDevelopment())
{
    IdentityModelEventSource.ShowPII = false;
}

// The Responses API takes a request as a single JSON body including file content
// (base64-inflated), so the default 30 MB body limit is too small.
builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = 100 * 1024 * 1024;
});


// CORS
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowReactApp", policy =>
    {
        string[] allowedOrigins = builder.Configuration.GetSection("AllowedOrigins").Get<string[]>() ?? [];
        if (allowedOrigins.Length > 0)
        {
            policy.WithOrigins(allowedOrigins);
        }
        else
        {
            policy.SetIsOriginAllowed(origin => true);
        }
        policy.AllowAnyHeader()
            .AllowAnyMethod()
            .AllowCredentials()
            .WithExposedHeaders(ErrorReference.HeaderName);
    });
});

// Authentication and Authorization
builder.Services.AddAuthorization();
// EnableTokenAcquisitionToCallDownstreamApi turns on On-Behalf-Of: tools that need Microsoft
// Graph exchange the caller's token for a downstream one. It needs EntraId:ClientSecret (or
// ClientCertificates) in user secrets, and the Graph delegated permissions on the app
// registration. See README.md.
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddMicrosoftIdentityWebApi(builder.Configuration.GetSection("EntraId"))
    .EnableTokenAcquisitionToCallDownstreamApi()
    .AddInMemoryTokenCaches();

builder.Services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
{
    // Keep the validated token on the principal so On-Behalf-Of can use it as the user assertion
    // from a background task, where there is no HttpContext.
    options.TokenValidationParameters.SaveSigninToken = true;

    // Store the token for WebSockets to use after the initial HTTP handshake
    options.Events = new JwtBearerEvents
    {
        OnMessageReceived = context =>
        {
            // Extract token from the query string for SignalR and EventSource
            var accessToken = context.Request.Query["access_token"];

            if (!string.IsNullOrEmpty(accessToken))
            {
                var path = context.HttpContext.Request.Path;

                if (path.StartsWithSegments("/testHub") ||
                    path.StartsWithSegments("/testAuthHub") ||
                    path.StartsWithSegments("/apphub"))
                {
                    context.Token = accessToken;
                }

            }

            return Task.CompletedTask;
        }
    };
});


builder.Services.AddControllers(options => options.Filters.Add<RequireTrainingFilter>())
    .ConfigureApiBehaviorOptions(options =>
    {
        // Answers a request that fails model validation with the coded error body.
        options.InvalidModelStateResponseFactory = context => ApiErrors.BadRequest(ErrorCodes.RequestInvalid, fields: new
        {
            Errors = context.ModelState
                .Where(entry => entry.Value?.Errors.Count > 0)
                .ToDictionary(entry => entry.Key, entry => entry.Value!.Errors.Select(error => error.ErrorMessage).ToArray())
        });
    });
builder.Services.AddOpenApi();

builder.Services.AddSignalR(options =>
{
    options.AddFilter<TelemetryHubFilter>();
    options.AddFilter<RequireTrainingHubFilter>();
});

// Register services
// The app's Entra identity: the managed identity in Azure, the developer's az login locally.
builder.Services.AddSingleton<TokenCredential>(new CachingTokenCredential(new DefaultAzureCredential()));
builder.Services.AddScoped<UserService>();
builder.Services.AddSingleton<StreamingService>();
builder.Services.AddSingleton<IChatKeyService, ChatKeyService>();
// Chat and assistant files: originals and converted content in Blob Storage.
builder.Services.AddSingleton<IBlobStorage, AzureBlobStorage>();
builder.Services.AddSingleton<BlobFileStore>();
builder.Services.AddSingleton<FileConversionService>();
builder.Services.AddSingleton<FileService>();
builder.Services.AddSingleton<IDatabaseService, DatabaseService>();
builder.Services.AddSingleton<IModelService, ModelService>();
builder.Services.AddSingleton<ISettingsService, SettingsService>();
builder.Services.AddSingleton<IChatService, ChatService>();
builder.Services.AddSingleton<ChatExportService>();
builder.Services.AddHostedService<ChatRetentionService>();
builder.Services.AddSingleton<IAssistantService, AssistantService>();
// One IApiProtocol per wire protocol and one IAiProvider (host) per EndpointType. A host
// composes the URL for the model's protocol and hands off to that protocol's adapter; the
// two registries resolve by type, so adding either is a single registration here.
builder.Services.AddSingleton<IApiProtocol, OpenAiResponsesProtocol>();
builder.Services.AddSingleton<IApiProtocol, OpenAiChatCompletionsProtocol>();
builder.Services.AddSingleton<IApiProtocol, AnthropicMessagesProtocol>();
builder.Services.AddSingleton<IApiProtocolRegistry, ApiProtocolRegistry>();
builder.Services.AddSingleton<IAiProvider, AzureOpenAiProvider>();
builder.Services.AddSingleton<IAiProvider, MicrosoftFoundryProvider>();
builder.Services.AddSingleton<IAiProvider, AnthropicProvider>();
builder.Services.AddSingleton<IAiProviderRegistry, AiProviderRegistry>();
// One IImageApi per image API; hosts route an image model to it by the model's declared API.
builder.Services.AddSingleton<IImageApi, OpenAiImagesApi>();
builder.Services.AddSingleton<IImageApi, MaiImagesApi>();
builder.Services.AddSingleton<IImageApiRegistry, ImageApiRegistry>();
builder.Services.AddHttpClient(ImageApiHttp.ClientName, client => client.Timeout = Timeout.InfiniteTimeSpan);
builder.Services.AddSingleton<MediaGenerationService>();
builder.Services.AddSingleton<ImagePromptRefiner>();
builder.Services.AddSingleton<AiConversationRunner>();
builder.Services.AddTools(builder.Configuration);
builder.Services.AddInternalAgents();
builder.Services.AddKnowledgeSources();
// The Responses API (api/v1): the admin-managed catalog that exposes internal agents and raw
// models, and the sealing of items clients hand back. Sealed items only open with the same key
// ring, so the Data Protection keys must persist across restarts and be shared by instances.
builder.Services.AddDataProtection();
builder.Services.AddSingleton<IApiCatalogService, ApiCatalogService>();
builder.Services.AddResponsesApi();
builder.Services.AddScoped<IGroupDirectoryService, GroupDirectoryService>();
builder.Services.AddSingleton<ITokenCountingService, TokenCountingService>();
builder.Services.Configure<InsightsOptions>(builder.Configuration.GetSection(InsightsOptions.SectionName));
builder.Services.AddMemoryCache();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<IInsightsQueryRunner, LogsQueryRunner>();
builder.Services.AddSingleton<IInsightsService, InsightsService>();
builder.Services.AddSingleton<TrainingCourseCatalog>();
builder.Services.AddSingleton<TrainingService>();
builder.Services.AddSingleton<OfficeSignInRelay>();

var app = builder.Build();

// Built now so an invalid agent id or a duplicate id stops startup.
app.Services.GetRequiredService<IInternalAgentRegistry>();
app.Services.GetRequiredService<IKnowledgeSourceRegistry>();
app.Services.GetRequiredService<TrainingCourseCatalog>();
var telemetry = app.Services.GetRequiredService<AppTelemetry>();

app.UseMiddleware<ErrorReferenceMiddleware>();
app.UseExceptionHandler();

var redirectFromHost = app.Configuration["HostRedirect:FromHost"];
var redirectToOrigin = app.Configuration["HostRedirect:ToOrigin"]?.TrimEnd('/');
if (!string.IsNullOrWhiteSpace(redirectFromHost) && !string.IsNullOrWhiteSpace(redirectToOrigin))
{
    app.Use(async (context, next) =>
    {
        var request = context.Request;
        if (string.Equals(request.Host.Host, redirectFromHost, StringComparison.OrdinalIgnoreCase) &&
            !request.Path.StartsWithSegments("/office") &&
            !request.Path.StartsWithSegments("/api") &&
            !request.Path.StartsWithSegments("/apphub"))
        {
            context.Response.Redirect($"{redirectToOrigin}{request.PathBase}{request.Path}{request.QueryString}");
            return;
        }

        await next();
    });
}

// Marks the web app's hashed build files under /assets as cacheable for a year without revalidation.
// Only paths with a file extension: the index.html fallback serves extensionless paths.
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/assets") && Path.HasExtension(context.Request.Path.Value))
    {
        context.Response.OnStarting(() =>
        {
            if (context.Response.StatusCode is StatusCodes.Status200OK or StatusCodes.Status304NotModified)
            {
                context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
            }
            return Task.CompletedTask;
        });
    }

    await next();
});

app.UseDefaultFiles();
app.MapStaticAssets();

// Configure the HTTP request pipeline.
// Always apply CORS for SignalR to work properly
app.UseCors("AllowReactApp");

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.UseSwaggerUI(options =>
    {
        options.SwaggerEndpoint("/openapi/v1.json", "OpenAPI V1");
    });
}

//app.UseRouting();
app.UseHttpsRedirection();
app.UseAuthentication();
app.UseMiddleware<TelemetryContextMiddleware>();
app.UseAuthorization();

app.MapControllers();
app.MapHub<AppHub>("/apphub");
app.MapFallbackToFile("/index.html", new StaticFileOptions
{
    OnPrepareResponse = context =>
    {
        // index.html references hashed asset filenames that change on every deploy,
        // so it must be revalidated instead of cached
        context.Context.Response.Headers.CacheControl = "no-cache";
    }
});

// Starts the host before the startup work below.
await app.StartAsync();

// Builds the database service, which starts the Cosmos DB check.
app.Services.GetRequiredService<IDatabaseService>();

// The AzureOpenAI configuration is only used to seed an endpoint into the database on first
// run. Everything at request time reads endpoints from the database instead.
var seedEndpointUrl = app.Configuration["AzureOpenAI:Endpoint"];
var seedEndpointKey = app.Configuration["AzureOpenAI:ApiKey"];

if (!string.IsNullOrWhiteSpace(seedEndpointUrl) && !string.IsNullOrWhiteSpace(seedEndpointKey))
{
    try
    {
        var modelService = app.Services.GetRequiredService<IModelService>();
        var existingEndpoints = await modelService.GetAllEndpointsAsync();
        var alreadySeeded = existingEndpoints.Any(e =>
            string.Equals(e.Url.TrimEnd('/'), seedEndpointUrl.TrimEnd('/'), StringComparison.OrdinalIgnoreCase));

        if (!alreadySeeded)
        {
            await modelService.CreateEndpointAsync(new ModelEndpoint
            {
                Url = seedEndpointUrl,
                ApiKey = seedEndpointKey,
                EndpointType = EndpointType.AzureOpenAI
            });
            telemetry.EndpointSeeded(seedEndpointUrl);
        }
    }
    catch (Exception ex)
    {
        telemetry.EndpointSeedFailed(ex);
    }
}

AppSettings? startupSettings = null;
try
{
    startupSettings = await app.Services.GetRequiredService<ISettingsService>().GetAppSettingsAsync();
}
catch (Exception)
{
    // Settings stay null when the database cannot be read.
}

telemetry.SystemStarted(new SystemStartedInfo(
    app.Services.GetRequiredService<IToolRegistry>().ServerTools.Select(t => t.Id).ToList(),
    app.Services.GetRequiredService<IToolboxRegistry>().All.Select(t => t.Id).ToList(),
    app.Services.GetRequiredService<IInternalAgentRegistry>().Agents.Select(a => a.Id).ToList(),
    app.Services.GetRequiredService<IKnowledgeSourceRegistry>().Sources.Select(s => s.Id).ToList(),
    startupSettings?.DefaultModelId,
    startupSettings?.ChatNamingModelId,
    startupSettings?.DefaultAssistantId));

await app.WaitForShutdownAsync();

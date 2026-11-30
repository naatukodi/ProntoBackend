using System.Net.Http.Headers;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Microsoft.Azure.Cosmos;
using Microsoft.OpenApi.Models;
using Valuation.Api.Repositories;
using Valuation.Api.Services;
using Valuation.Api.Services.Interfaces;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;

var builder = WebApplication.CreateBuilder(args);

// --- 0) QuestPDF license & debugging ---
QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;
QuestPDF.Settings.EnableDebugging = true;

// --- 0.5) ✅ CORS CONFIGURATION (Define Policy)
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowAngular", policy =>
    {
        policy.WithOrigins(
            "http://localhost:4200",              // Angular dev server
            "http://localhost:3000",              // Alternative port
            "http://127.0.0.1:4200",              // Localhost alias
            "http://localhost:5500",              // Vehga report builder (local dev)
            "http://127.0.0.1:5500",
            "https://vehga-reports.netlify.app"   // Vehga report builder (deployed backup tool)
        )
        .AllowAnyMethod()
        .AllowAnyHeader()
        .AllowCredentials();
    });
});

// --- 1) Swagger/OpenAPI ---
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo { Title = "Valuation API", Version = "v1" });
});

// --- 2) Named HttpClients ---
builder.Services.AddHttpClient();
builder.Services.AddHttpClient("OpenAI", client =>
{
    client.BaseAddress = new Uri("https://api.openai.com/");
    // Valuations search listing sites, and a slow search can run past HttpClient's
    // 100-second default. The photo reads and Vehga Value set shorter limits per call.
    client.Timeout = TimeSpan.FromMinutes(3);
    client.DefaultRequestHeaders.Authorization =
        new AuthenticationHeaderValue("Bearer", builder.Configuration["OpenAI:ApiKey"]);
    client.DefaultRequestHeaders.Accept.Add(
        new MediaTypeWithQualityHeaderValue("application/json"));
});

// --- 3) Cosmos DB setup ---
var cosmosCfg  = builder.Configuration.GetSection("Cosmos");
var cosmosEndp = cosmosCfg["AccountEndpoint"];
var cosmosKey  = cosmosCfg["AccountKey"];
if (string.IsNullOrWhiteSpace(cosmosEndp) || string.IsNullOrWhiteSpace(cosmosKey))
    throw new InvalidOperationException("Missing Cosmos configuration.");

var cosmosClient = new CosmosClient(
    cosmosEndp,
    cosmosKey,
    new CosmosClientOptions { ConnectionMode = ConnectionMode.Direct });

var dbId   = cosmosCfg["DatabaseId"]  ?? "ValuationsDb";
var contId = cosmosCfg["ContainerId"] ?? "Valuations";

var dbRes = await cosmosClient.CreateDatabaseIfNotExistsAsync(dbId);
await dbRes.Database.CreateContainerIfNotExistsAsync(new ContainerProperties
{
    Id               = contId,
    PartitionKeyPath = "/CompositeKey"
});

builder.Services.AddSingleton(_ => cosmosClient);

// --- 4) Table Storage: Workflow (prontovalutions) + States (prontoblobs) tables ---
var workflowConn   = builder.Configuration.GetConnectionString("TableStorage")
                         ?? throw new InvalidOperationException("TableStorage connection missing.");
var workflowTable  = builder.Configuration["TableStorage:TableName"] ?? "Workflow";

var blobConn       = builder.Configuration["Blob:ConnectionString"]
                         ?? throw new InvalidOperationException("Missing Blob:ConnectionString");
var statesTable    = builder.Configuration.GetConnectionString("StatesTableName")
                         ?? throw new InvalidOperationException("StatesTableName missing.");

var workflowTableSvc = new TableServiceClient(workflowConn);
await workflowTableSvc.CreateTableIfNotExistsAsync(workflowTable);
builder.Services.AddSingleton(workflowTableSvc);
builder.Services.AddSingleton(sp =>
    sp.GetRequiredService<TableServiceClient>()
      .GetTableClient(workflowTable));

var statesTableSvc = new TableServiceClient(blobConn);
await statesTableSvc.CreateTableIfNotExistsAsync(statesTable);
builder.Services.AddSingleton(statesTableSvc);
builder.Services.AddScoped<IStateService>(sp =>
    new StatesService(
        sp.GetRequiredService<TableServiceClient>()
          .GetTableClient(statesTable)
    ));

// --- 5) Blob Storage clients ---
var blobContainer = builder.Configuration["Blob:ContainerName"]
                         ?? throw new InvalidOperationException("Missing Blob:ContainerName");

builder.Services.AddSingleton(_ => new BlobServiceClient(blobConn));
builder.Services.AddSingleton(_ => new BlobContainerClient(blobConn, blobContainer));

// --- 6) Other app services & repositories ---
// Which company the request belongs to. Scoped: it is derived per request.
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<IBrandContext, BrandContext>();

builder.Services.AddScoped<IStakeholderService, StakeholderService>();
builder.Services.AddScoped<IValuationService, ValuationService>();
builder.Services.AddScoped<IGetInspectionService, GetInspectionService>();
builder.Services.AddScoped<IQualityControlService, QualityControlService>();
builder.Services.AddScoped<IWorkflowService, WorkflowService>();
builder.Services.AddScoped<IWorkflowTableService, WorkflowTableService>();
builder.Services.AddScoped<IMisService, MisService>();

builder.Services.AddHttpClient(nameof(PincodeTableService));
builder.Services.AddSingleton<IPincodeTableService, PincodeTableService>();

builder.Services.AddTransient<IChatGptRepository, ChatGptRepository>();

// Case lookup by reference / vehicle / chassis / engine, across closed cases too.
builder.Services.AddScoped<ICaseSearchService, CaseSearchService>();

// Assigns the human-readable case reference (VG-######-X) at registration.
builder.Services.AddScoped<IReferenceNumberService, ReferenceNumberService>();

// Reads a case's inspection photos and turns them into QC checklist verdicts.
builder.Services.AddScoped<IQcVisionAuditService, QcVisionAuditService>();
builder.Services.AddTransient<IVehicleValuationService, VehicleValuationService>();
builder.Services.AddScoped<IVehiclePhotoService, VehiclePhotoService>();
// Phone uploads the portal announces (bell, pop-up, dashboard badge).
builder.Services.AddScoped<IMediaUploadLog, MediaUploadLog>();
// Clients whose cases need no photos or video (App Service setting, see ClientRules).
builder.Services.AddSingleton<IClientRules, ClientRules>();
builder.Services.AddScoped<IValuationResponseService, ValuationResponseService>();
builder.Services.AddScoped<IFinalReportPdfService, FinalReportPdfService>();

builder.Services.AddScoped<IRoleService, TableRoleService>();
builder.Services.AddScoped<TableRoleService>();
builder.Services.AddScoped<ICommonNoteService, CommonNoteService>();

// Staff-app push notifications (FCM). Off until the Fcm__ServiceAccountJson setting exists.
builder.Services.AddSingleton<FcmClient>();
builder.Services.AddScoped<IPushNotificationService, PushNotificationService>();

// claude.ai Surepass connector (SurepassMcpEndpoint): RC lookups for the report QC plugin.
// Off until the SurepassMcp__Secret setting exists. Singleton: it holds the same-day cache
// and the daily cap on billed lookups.
builder.Services.AddHttpClient(SurepassRcLookup.HttpClientName, client =>
    client.Timeout = TimeSpan.FromSeconds(60));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<SurepassRcLookup>();

// ✅ VIDEO UPLOAD CONFIGURATION
// Configure request size limit for file uploads (100MB max)
builder.Services.Configure<FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = 100 * 1024 * 1024; // 100MB
});

// Configure Kestrel server size limits
builder.Services.Configure<KestrelServerOptions>(options =>
{
    options.Limits.MaxRequestBodySize = 100 * 1024 * 1024; // 100MB
    options.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(2);
});

// --- 7) MVC Controllers ---
builder.Services.AddControllers();

var app = builder.Build();

// --- 8) Middleware pipeline ---

// 1. Routing (Must be FIRST for CORS to work correctly)
app.UseRouting();

// 2. ✅ CORS MIDDLEWARE (Must be AFTER UseRouting and BEFORE UseAuthorization)
app.UseCors("AllowAngular");

// 3. Swagger
app.UseSwagger();
app.UseSwaggerUI(c =>
{
    c.SwaggerEndpoint("/swagger/v1/swagger.json", "Valuation API V1");
    c.RoutePrefix = string.Empty;
});

// 4. Auth
app.UseAuthentication();
app.UseAuthorization();

// 5. Custom Video Upload Middleware (Increases limit for specific path)
app.UseWhen(
    context => context.Request.Path.StartsWithSegments("/api/valuations") &&
               context.Request.Path.Value.Contains("/photos"),
    appBuilder =>
    {
        appBuilder.Use(async (context, next) =>
        {
            var feature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (feature != null)
            {
                feature.MaxRequestBodySize = 100 * 1024 * 1024; // 100MB
            }
            await next.Invoke();
        });
    });

// 6. Map Controllers
app.MapControllers();

// 7. claude.ai Surepass connector at /mcp/<secret> (nothing is mapped without the secret)
app.MapSurepassMcp();

app.Run();
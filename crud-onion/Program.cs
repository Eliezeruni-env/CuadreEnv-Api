using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using Onion.BussinesLogic.Configurations.DependencyInjection;
using Onion.Common.Services;
using Onion.Controllers.Middleware;
using Onion.DataAccess.Configurations.DependencyInjection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Caching.Memory;
using crud_onion.Middleware;
using crud_onion.Hubs;
using crud_onion.Services;

var builder = WebApplication.CreateBuilder(args);
var herokuPort = Environment.GetEnvironmentVariable("PORT");
if (!string.IsNullOrEmpty(herokuPort))
{
    builder.WebHost.UseUrls($"http://0.0.0.0:{herokuPort}");
}

var connectionString = builder.Configuration.GetConnectionString("OnionCrud");
if (string.IsNullOrWhiteSpace(connectionString) && builder.Environment.IsProduction())
    throw new InvalidOperationException("ConnectionStrings:OnionCrud must be configured before starting in Production.");

builder.Services.AddSingleton<Onion.Common.Services.IGlobalizationService, Onion.Common.Services.GlobalizationService>();
builder.Services.AddControllers(options =>
    {
        // Prepend global API version prefix to all controller routes
        options.Conventions.Insert(0, new Onion.Common.Mvc.RoutePrefixConvention("v1"));
        // Return consistent ApiResponse on model validation failures to simplify frontend handling
        options.Filters.Add(new Onion.Controllers.Filters.ValidateModelAttribute());
        options.Filters.Add<Onion.Filters.AuditDeletionApprovalFilter>();
        options.Conventions.Add(new crud_onion.Authorization.ModuleAuthorizationConvention());
    })
    .AddJsonOptions(opts =>
    {
        // Prevent self-referencing loop serialization when EF entities include navigation properties
        opts.JsonSerializerOptions.ReferenceHandler = ReferenceHandler.IgnoreCycles;
        // Don't emit nulls to reduce payloads
        opts.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
        opts.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
    });
builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    options.Providers.Add<BrotliCompressionProvider>();
    options.Providers.Add<GzipCompressionProvider>();
});
builder.Services.AddSignalR();
builder.Services.AddScoped<Onion.Common.Services.ISecurityAlertPublisher, SignalRSecurityAlertPublisher>();
builder.Services.AddScoped<Onion.Common.Services.IAgendaNotificationPublisher, SignalRAgendaNotificationPublisher>();
builder.Services.AddHttpClient("Dgii", client =>
{
    var baseUrl = builder.Configuration["Dgii:BaseUrl"];
    if (!string.IsNullOrWhiteSpace(baseUrl)) client.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(builder.Configuration.GetValue("Dgii:TimeoutSeconds", 15));
});
builder.Services.AddSingleton<Onion.BussinesLogic.Services.Abstract.IFiscalSubmissionProvider>(sp =>
    sp.GetRequiredService<IConfiguration>().GetValue<bool>("Dgii:Enabled")
        ? ActivatorUtilities.CreateInstance<Onion.BussinesLogic.Services.Concrete.DgiiFiscalSubmissionProvider>(sp)
        : ActivatorUtilities.CreateInstance<Onion.BussinesLogic.Services.Concrete.MockFiscalSubmissionProvider>(sp));

builder.Services.AddSingleton<Onion.BussinesLogic.Services.Concrete.ILicenseStartupValidator, Onion.BussinesLogic.Services.Concrete.LicenseStartupValidator>();

// Swagger configuration including Internal API key definition for /internal endpoints
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "CuadreEnv API",
        Version = "v1",
        Description = "API de CuadreEnv SaaS"
    });

    // Avoid schema name collisions when DTOs share the same class name
    // across different namespaces or nested controller types.
    c.CustomSchemaIds(type => type.FullName!.Replace('+', '.'));
    c.ResolveConflictingActions(apiDescriptions => apiDescriptions.First());

    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Name = "Authorization",
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        In = ParameterLocation.Header,
     Description = "Pegue un JWT local. Swagger agregarÃ¡ automÃ¡ticamente el prefijo Bearer."
    });

    c.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference
                {
                    Type = ReferenceType.SecurityScheme,
                    Id = "Bearer"
                },

            },
            Array.Empty<string>()
        }
    });

    // Define API key security scheme for internal endpoints
    c.AddSecurityDefinition("InternalApiKey", new OpenApiSecurityScheme
    {
        Description = "Internal API Key required for calls to /internal endpoints. Provide in X-Internal-ApiKey header.",
        Name = "X-Internal-ApiKey",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.ApiKey,
        Scheme = "apiKey"
    });

    // Apply the custom operation filters for internal endpoints
    c.OperationFilter<Onion.Controllers.Swagger.InternalOperationFilter>();
    c.OperationFilter<Onion.Controllers.Swagger.InternalExamplesOperationFilter>();
});

// ----------------------------------------------------------

builder.Services.AddRepositories(builder.Configuration);
builder.Services.AddScoped<Onion.DataAccess.Tenant.ITenantMembershipValidator, Onion.DataAccess.Tenant.TenantMembershipValidator>();
// Register Caja module
builder.Services.AddCajaModule();
builder.Services.AddHealthChecks()
    .AddCheck<crud_onion.Health.DatabaseHealthCheck>("database");
builder.Services.AddServices();
builder.Services.AddDomainServices();
builder.Services.AddValidators();
// HttpClient factory used by UM proxy example
builder.Services.AddHttpClient();
builder.Services.AddHttpClient("ProductLookup", client =>
{
    client.Timeout = TimeSpan.FromSeconds(builder.Configuration.GetValue("ProductLookup:TimeoutSeconds", 8));
    client.DefaultRequestHeaders.UserAgent.ParseAdd("CuadreEnv-Api/1.0");
});
builder.Services.AddMemoryCache();
builder.Services.AddHttpClient("Usm", client =>
{
    var baseUrl = builder.Configuration["Usm:BaseUrl"];
    if (!string.IsNullOrWhiteSpace(baseUrl)) client.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(builder.Configuration.GetValue("Usm:TimeoutSeconds", 5));
});
// CompanyEntitlementService uses the scoped OnionDbContext for local USM reads.
// IMemoryCache remains singleton, so entitlement data is still shared across requests.
builder.Services.AddScoped<Onion.Common.Services.ICompanyEntitlementService, Onion.BussinesLogic.Services.Concrete.CompanyEntitlementService>();
builder.Services.AddScoped<Onion.BussinesLogic.Services.Abstract.IAccountStatusService, Onion.BussinesLogic.Services.Concrete.AccountStatusService>();
// Critical fiscal work is persisted in the FiscalDocuments outbox and processed by FiscalOutboxWorker.
builder.Services.AddHostedService<Onion.BussinesLogic.Background.FiscalOutboxWorker>();
builder.Services.AddScoped<Onion.BussinesLogic.Services.Abstract.ICajaService, Onion.BussinesLogic.Services.Concrete.CajaService>();
// Register HttpContextAccessor and local JWT tenant provider for CompanyId extraction
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<Onion.DataAccess.ITenantProvider, Onion.DataAccess.Tenant.JwtTenantProvider>();
if (builder.Environment.IsProduction() && string.IsNullOrWhiteSpace(builder.Configuration["Internal:ApiKey"]))
    throw new InvalidOperationException("Internal:ApiKey must be configured in Production.");

var jwtKey = builder.Configuration["Jwt:Key"];
if (string.IsNullOrWhiteSpace(jwtKey))
{
    throw new InvalidOperationException("Jwt:Key must be configured before starting the API.");
}
else if (builder.Environment.IsProduction() && jwtKey.Length < 32)
{
    throw new InvalidOperationException("Jwt:Key must contain at least 32 characters in Production.");
}
var internalApiKey = builder.Configuration["Internal:ApiKey"];
if (builder.Environment.IsProduction() && internalApiKey!.Length < 32)
    throw new InvalidOperationException("Internal:ApiKey must contain at least 32 characters in Production.");
builder.Services.AddAuthentication(options =>
{
    options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
    options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
})
    .AddJwtBearer(options =>
    {
        options.SaveToken = true;
        options.MapInboundClaims = false;
         options.Events = new JwtBearerEvents
         {
             OnMessageReceived = context =>
             {
                 var accessToken = context.Request.Query["access_token"];
                 var requestPath = context.HttpContext.Request.Path;

                 if (!string.IsNullOrEmpty(accessToken) &&
                     requestPath.StartsWithSegments("/hubs"))
                 {
                     context.Token = accessToken;
                 }

                 return Task.CompletedTask;
             }
         };
         var jwtIssuer = builder.Configuration["Jwt:Issuer"];
         var jwtAudience = builder.Configuration["Jwt:Audience"];
         options.TokenValidationParameters = new TokenValidationParameters
         {
             ValidateIssuerSigningKey = true,
                IssuerSigningKey = new SymmetricSecurityKey(System.Text.Encoding.UTF8.GetBytes(jwtKey ?? string.Empty)),
             ValidateIssuer = true, ValidIssuer = jwtIssuer,
             ValidateAudience = !string.IsNullOrWhiteSpace(jwtAudience), ValidAudience = jwtAudience,
             ValidateLifetime = true, ClockSkew = TimeSpan.FromMinutes(1),
             NameClaimType = System.Security.Claims.ClaimTypes.NameIdentifier, RoleClaimType = "role"
         };
    });

// Register ambient tenant provider for background jobs and CurrentUserService for web requests
builder.Services.AddSingleton<Onion.DataAccess.Tenant.AmbientTenantProvider>();

// Hosted service to mark overdue credits daily
builder.Services.AddHostedService<Onion.BussinesLogic.HostedServices.CreditOverdueHostedService>();

builder.Services.AddAuthorization(options =>
{
    options.FallbackPolicy = new Microsoft.AspNetCore.Authorization.AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .Build();

    options.AddPolicy("LocalCompanyAdmin", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.RequireRole("Admin", "SuperAdmin", "SysAdmin");
    });
});
// Central authorization service (role/permission checks)
builder.Services.AddSingleton<Onion.Common.Authorization.IAuthorizationService, Onion.Common.Authorization.AuthorizationService>();
builder.Services.AddScoped<Onion.BussinesLogic.Services.Abstract.IRoleService, Onion.BussinesLogic.Services.Concrete.RoleService>();
builder.Services.AddScoped<Onion.BussinesLogic.Services.Abstract.IPermissionService, Onion.BussinesLogic.Services.Concrete.PermissionService>();
builder.Services.AddScoped<Onion.BussinesLogic.Services.Abstract.IDeletionApprovalService, Onion.BussinesLogic.Services.Concrete.DeletionApprovalService>();
builder.Services.AddScoped<Onion.BussinesLogic.Services.Abstract.IQuotationService, Onion.BussinesLogic.Services.Concrete.QuotationService>();
builder.Services.AddScoped<Onion.BussinesLogic.Services.Abstract.IDistributionRouteService, Onion.BussinesLogic.Services.Concrete.DistributionRouteService>();
builder.Services.AddScoped<Onion.BussinesLogic.Services.Abstract.IFraudGuardianService, Onion.BussinesLogic.Services.Concrete.FraudGuardianService>();
builder.Services.AddScoped<Onion.BussinesLogic.Services.Abstract.IBankReconciliationService, Onion.BussinesLogic.Services.Concrete.BankReconciliationService>();
// Appointments and Agenda module
builder.Services.AddScoped<Onion.BussinesLogic.Services.Abstract.IAvailabilityEngine, Onion.BussinesLogic.Services.Concrete.AvailabilityEngine>();
builder.Services.AddScoped<Onion.BussinesLogic.Services.Abstract.IAppointmentAgendaService, Onion.BussinesLogic.Services.Concrete.AppointmentAgendaService>();
builder.Services.AddScoped<Onion.BussinesLogic.Services.Abstract.IAgendaAdminService, Onion.BussinesLogic.Services.Concrete.AgendaAdminService>();
builder.Services.AddScoped<Onion.BussinesLogic.Services.Abstract.IAppointmentService, Onion.BussinesLogic.Services.Concrete.AppointmentService>();
// Register email service (production default). Tests may replace this registration in WebApplicationFactory.
builder.Services.AddTransient<IEmailService, SmtpEmailService>();
// Rate limiting for sensitive endpoints (login / refresh)
builder.Services.AddRateLimiter(options =>
{
    options.AddPolicy("LoginPolicy", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            httpContext.Connection.RemoteIpAddress?.ToString() ?? "anon",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 6,
                Window = TimeSpan.FromMinutes(1),
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 0
            }));

    options.AddPolicy("SearchPolicy", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            httpContext.Connection.RemoteIpAddress?.ToString() ?? "anon",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 120,
                Window = TimeSpan.FromMinutes(1),
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
                QueueLimit = 0
            }));

    options.OnRejected = async (context, token) =>
    {
        context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        context.HttpContext.Response.ContentType = "application/json";
        var resp = Onion.Common.Models.ApiResponse<object>.Fail("Too many requests", new[] { "RATE_LIMIT" });
        await context.HttpContext.Response.WriteAsync(JsonSerializer.Serialize(resp), token);
    };
});

var corsOriginsSection = builder.Configuration.GetSection("Cors:AllowedOrigins");
var configuredCorsOrigins = corsOriginsSection
    .GetChildren()
    .Select(section => section.Value)
    .Where(value => !string.IsNullOrWhiteSpace(value))
    .Cast<string>()
    .ToArray();
if (configuredCorsOrigins.Length == 0 && !string.IsNullOrWhiteSpace(corsOriginsSection.Value))
    configuredCorsOrigins = corsOriginsSection.Value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
if (builder.Environment.IsProduction() && configuredCorsOrigins.Length == 0)
    throw new InvalidOperationException("Cors:AllowedOrigins must be configured in Production.");

var corsOrigins = configuredCorsOrigins.Length > 0
    ? configuredCorsOrigins
    : new[] { "http://localhost:4200", "http://localhost:3000", "http://localhost:5173", "http://localhost:8080", "http://localhost:5160", "https://localhost:44324", "https://localhost:7060" };

builder.Services.AddCors(options =>
{
    options.AddPolicy("DefaultCors", policy =>
    {
        policy.WithOrigins(corsOrigins)
              .AllowAnyMethod()
              .AllowAnyHeader()
              .WithExposedHeaders("ETag")
              .AllowCredentials();
    });
});


var app = builder.Build();
app.UseCors("DefaultCors");
app.UseResponseCompression();

app.UseMiddleware<crud_onion.Middleware.CorrelationIdMiddleware>();
// Capture exceptions from every downstream middleware and endpoint in one consistent format.
app.UseMiddleware<ApiExceptionMiddleware>();

// Production fails closed if USM cannot verify the license. A grace mode requires
// a signed-cache contract and is intentionally not enabled by this application.
await app.Services.GetRequiredService<Onion.BussinesLogic.Services.Concrete.ILicenseStartupValidator>()
    .ValidateAsync(app.Lifetime.ApplicationStopping);

app.UseStaticFiles();

// Configure Swagger UI in a single place so the endpoint is predictable.
// Serve Swagger UI at /swagger and keep authorization persisted across refreshes.

app.MapHealthChecks("/hc").AllowAnonymous();
app.MapGet("/", () => Results.Ok(new { service = "Onion API", status = "ok" })).AllowAnonymous();
app.MapGet("/v1", () => Results.Ok(new { service = "Onion API", version = "v1", status = "ok" })).AllowAnonymous();

// Swagger is public only when explicitly enabled. In production it should be
// protected or disabled through configuration.
if (builder.Configuration.GetValue("Swagger:Enabled", app.Environment.IsDevelopment()))
{
    app.UseSwagger();
    app.UseSwaggerUI(c =>
    {
        c.SwaggerEndpoint("/swagger/v1/swagger.json", "CuadreEnv API v1");
        c.RoutePrefix = "swagger";
        c.EnablePersistAuthorization();
    });
}

app.MapHub<SecurityAlertsHub>("/hubs/security-alerts");

// Force HTTPS only in non-development environments
if (!app.Environment.IsDevelopment())
{
    app.UseHttpsRedirection();
}

// Global exception handler -> standardized API responses
app.UseAuthentication();
app.UseMiddleware<Onion.Middleware.ActiveAccountMiddleware>();
// Apply rate limiting middleware (policies defined in DI)
app.UseRateLimiter();
// Internal API authentication (API key or SuperAdmin role)
app.UseMiddleware<InternalApiAuthMiddleware>();
// Validate tenant claim presence for authenticated requests
app.UseMiddleware<Onion.Controllers.Middleware.TenantMiddleware>();
app.UseMiddleware<Onion.Middleware.SubscriptionEnforcementMiddleware>();
app.UseAuthorization();

app.MapControllers();

// Optionally apply EF migrations on startup when configured. This is disabled by default
// to avoid accidental schema changes in production. Tests or dev may enable via configuration.
if ((app.Environment.IsEnvironment("IntegrationTesting") || app.Environment.IsDevelopment()) &&
    builder.Configuration.GetValue<bool>("ApplyMigrationsOnStartup"))
{
    var migrationConnection = builder.Configuration.GetConnectionString("OnionCrud");
    if (string.IsNullOrWhiteSpace(migrationConnection))
    {
        throw new InvalidOperationException("Integration migrations require a database connection string.");
    }

    var migrationDatabase = new Npgsql.NpgsqlConnectionStringBuilder(migrationConnection).Database;
    if (app.Environment.IsEnvironment("IntegrationTesting") &&
        (string.IsNullOrWhiteSpace(migrationDatabase) ||
         !migrationDatabase.StartsWith("OnionTest_", StringComparison.OrdinalIgnoreCase)))
    {
        throw new InvalidOperationException("Integration migrations require an isolated database named OnionTest_*.");
    }

    try
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Onion.DataAccess.OnionDbContext>();
        db.Database.Migrate();
    }
    catch (Exception ex)
    {
        var logger = app.Services.GetRequiredService<ILogger<Program>>();
        logger.LogError(ex, "Failed to apply EF migrations at startup for database {Database}.", migrationDatabase);
        if (app.Environment.IsEnvironment("IntegrationTesting"))
            throw;

        logger.LogWarning("Startup continues without applying migrations because this is not the isolated integration environment.");
    }
}

// Legacy runtime DDL is opt-in only. Normal schema changes must use reviewed EF migrations.
if (builder.Configuration.GetValue<bool>("Database:ApplyRuntimeSchemaCompatibility"))
{
    try
    {
        using var startupScope = app.Services.CreateScope();
        var db = startupScope.ServiceProvider.GetRequiredService<Onion.DataAccess.OnionDbContext>();
        db.Database.ExecuteSqlRaw(@"
        ALTER TABLE IF EXISTS ""Warehouses"" ADD COLUMN IF NOT EXISTS ""Code"" text NOT NULL DEFAULT '';
        UPDATE ""Warehouses"" SET ""Code"" = 'WH-' || ""Id"" WHERE ""Code"" = '' OR ""Code"" IS NULL;
        CREATE UNIQUE INDEX IF NOT EXISTS ""IX_Warehouses_CompanyId_Code"" ON ""Warehouses"" (""CompanyId"", ""Code"");
        CREATE UNIQUE INDEX IF NOT EXISTS ""IX_Inventories_CompanyId_ProductId_WarehouseId"" ON ""Inventories"" (""CompanyId"", ""ProductId"", ""WarehouseId"");
        -- POS, Sales & Inventory Enhancements
        ALTER TABLE IF EXISTS ""Sales"" ADD COLUMN IF NOT EXISTS ""CreditNoteStatus"" text NULL;
        ALTER TABLE IF EXISTS ""Sales"" ADD COLUMN IF NOT EXISTS ""HasPartialCreditNote"" boolean NOT NULL DEFAULT false;
        ALTER TABLE IF EXISTS ""Sales"" ADD COLUMN IF NOT EXISTS ""IsDelivery"" boolean NOT NULL DEFAULT false;
        ALTER TABLE IF EXISTS ""Sales"" ADD COLUMN IF NOT EXISTS ""DeliveryAddress"" text NULL;
        ALTER TABLE IF EXISTS ""Sales"" ADD COLUMN IF NOT EXISTS ""DeliveryFee"" numeric NOT NULL DEFAULT 0;
        ALTER TABLE IF EXISTS ""SaleDetails"" ADD COLUMN IF NOT EXISTS ""CreditedQuantity"" numeric NOT NULL DEFAULT 0;
        ALTER TABLE IF EXISTS ""SaleDetails"" ADD COLUMN IF NOT EXISTS ""OriginalQuantity"" numeric NOT NULL DEFAULT 0;
        ALTER TABLE IF EXISTS ""Customers"" ADD COLUMN IF NOT EXISTS ""Rnc"" text NULL;
        ALTER TABLE IF EXISTS ""Customers"" ADD COLUMN IF NOT EXISTS ""CommercialRegister"" text NULL;
        ALTER TABLE IF EXISTS ""Customers"" ADD COLUMN IF NOT EXISTS ""ContactPerson"" text NULL;
        ALTER TABLE IF EXISTS ""Customers"" ADD COLUMN IF NOT EXISTS ""CorporateStatus"" text NULL;
        ALTER TABLE IF EXISTS ""Customers"" ADD COLUMN IF NOT EXISTS ""CreditDays"" integer NOT NULL DEFAULT 0;
        ALTER TABLE IF EXISTS ""Customers"" ADD COLUMN IF NOT EXISTS ""CreditLimit"" numeric NOT NULL DEFAULT 0;
        ALTER TABLE IF EXISTS ""Customers"" ADD COLUMN IF NOT EXISTS ""IsCorporate"" boolean NOT NULL DEFAULT false;
        ALTER TABLE IF EXISTS ""CreditNotes"" ADD COLUMN IF NOT EXISTS ""ReturnToStock"" boolean NOT NULL DEFAULT false;
        ALTER TABLE IF EXISTS ""AccountReceivables"" ADD COLUMN IF NOT EXISTS ""SettledDate"" timestamp with time zone NULL;
        ALTER TABLE IF EXISTS ""Movements"" ADD COLUMN IF NOT EXISTS ""MovementNumber"" character varying(100) NULL;
        ALTER TABLE IF EXISTS ""Movements"" ADD COLUMN IF NOT EXISTS ""TotalCost"" numeric NOT NULL DEFAULT 0;
        ALTER TABLE IF EXISTS ""Movements"" ADD COLUMN IF NOT EXISTS ""UnitCost"" numeric NOT NULL DEFAULT 0;

        ALTER TABLE IF EXISTS ""CreditNotes"" ADD COLUMN IF NOT EXISTS ""SaleId"" integer NULL;
        CREATE INDEX IF NOT EXISTS ""IX_CreditNotes"" ON ""CreditNotes"" (""CompanyId"", ""SaleId"");

        -- Data Exchange and Product Reference & Runtime Safety Columns
        ALTER TABLE IF EXISTS ""Products"" ADD COLUMN IF NOT EXISTS ""Reference"" text NULL;
        ALTER TABLE IF EXISTS ""Products"" ADD COLUMN IF NOT EXISTS ""Brand"" character varying(100) NULL;
        ALTER TABLE IF EXISTS ""Products"" ADD COLUMN IF NOT EXISTS ""IsService"" boolean NOT NULL DEFAULT false;
        ALTER TABLE IF EXISTS ""Products"" ADD COLUMN IF NOT EXISTS ""IsOrganic"" boolean NOT NULL DEFAULT false;
        ALTER TABLE IF EXISTS ""Products"" ADD COLUMN IF NOT EXISTS ""AllowFractional"" boolean NOT NULL DEFAULT false;
        ALTER TABLE IF EXISTS ""Products"" ADD COLUMN IF NOT EXISTS ""InvoiceWithoutStock"" boolean NOT NULL DEFAULT false;
        ALTER TABLE IF EXISTS ""Products"" ADD COLUMN IF NOT EXISTS ""ProfitMargin"" numeric NULL;
        ALTER TABLE IF EXISTS ""Products"" ADD COLUMN IF NOT EXISTS ""ReservedStock"" numeric NOT NULL DEFAULT 0;
        ALTER TABLE IF EXISTS ""Products"" ADD COLUMN IF NOT EXISTS ""ImageUrl"" text NULL;
        ALTER TABLE IF EXISTS ""Products"" ALTER COLUMN ""ImageUrl"" TYPE text;
        CREATE INDEX IF NOT EXISTS ""IX_Products_CompanyId_Reference"" ON ""Products"" (""CompanyId"", ""Reference"");

        CREATE TABLE IF NOT EXISTS ""ImportBatches"" (
            ""Id"" serial PRIMARY KEY,
            ""BatchId"" uuid NOT NULL,
            ""CompanyId"" integer NOT NULL,
            ""EntityType"" text NOT NULL,
            ""Mode"" integer NOT NULL DEFAULT 0,
            ""OriginalFileName"" text NOT NULL DEFAULT '',
            ""FileHashSha256"" text NOT NULL DEFAULT '',
            ""Status"" integer NOT NULL DEFAULT 0,
            ""TotalRows"" integer NOT NULL DEFAULT 0,
            ""RowsToInsert"" integer NOT NULL DEFAULT 0,
            ""RowsToUpdate"" integer NOT NULL DEFAULT 0,
            ""RowsUnchanged"" integer NOT NULL DEFAULT 0,
            ""RowsWithErrors"" integer NOT NULL DEFAULT 0,
            ""StoredRowsJson"" text NOT NULL DEFAULT '',
            ""ErrorsJson"" text NULL,
            ""PreviewedByUserId"" text NOT NULL DEFAULT '',
            ""ExpiresAt"" timestamp with time zone NOT NULL,
            ""AppliedByUserId"" text NULL,
            ""AppliedAt"" timestamp with time zone NULL,
            ""ExecutionResultJson"" text NULL,
            ""CreationDate"" timestamp with time zone NOT NULL DEFAULT (now() at time zone 'utc'),
            ""ModificationDate"" timestamp with time zone NULL,
            ""Active"" boolean NOT NULL DEFAULT true,
            ""IsDeleted"" boolean NOT NULL DEFAULT false,
            ""CreateBy"" text NOT NULL DEFAULT '',
            ""ModifiedBy"" text NOT NULL DEFAULT ''
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ""IX_ImportBatches_BatchId"" ON ""ImportBatches"" (""BatchId"");
        CREATE INDEX IF NOT EXISTS ""IX_ImportBatches_CompanyId_EntityType"" ON ""ImportBatches"" (""CompanyId"", ""EntityType"");

        CREATE TABLE IF NOT EXISTS ""DataExchangeLogs"" (
            ""Id"" serial PRIMARY KEY,
            ""CompanyId"" integer NOT NULL,
            ""UserId"" text NOT NULL DEFAULT '',
            ""UserEmail"" text NULL,
            ""Action"" text NOT NULL DEFAULT '',
            ""EntityType"" text NOT NULL DEFAULT '',
            ""Format"" text NOT NULL DEFAULT 'XLSX',
            ""BatchId"" uuid NULL,
            ""ProcessedCount"" integer NOT NULL DEFAULT 0,
            ""SuccessCount"" integer NOT NULL DEFAULT 0,
            ""ErrorCount"" integer NOT NULL DEFAULT 0,
            ""Details"" text NULL,
            ""CreationDate"" timestamp with time zone NOT NULL DEFAULT (now() at time zone 'utc'),
            ""ModificationDate"" timestamp with time zone NULL,
            ""Active"" boolean NOT NULL DEFAULT true,
            ""IsDeleted"" boolean NOT NULL DEFAULT false,
            ""CreateBy"" text NOT NULL DEFAULT '',
            ""ModifiedBy"" text NOT NULL DEFAULT ''
        );
        CREATE INDEX IF NOT EXISTS ""IX_DataExchangeLogs_CompanyId"" ON ""DataExchangeLogs"" (""CompanyId"");
        ");
    }
    catch (Exception ex)
    {
        var logger = app.Services.GetRequiredService<ILogger<Program>>();
        logger.LogError(ex, "Legacy runtime schema compatibility failed.");
        if (app.Environment.IsProduction())
            throw;
    }
}

app.Run();


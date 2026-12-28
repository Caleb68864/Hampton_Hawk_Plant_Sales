using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using FluentValidation;
using HamptonHawksPlantSales.Api.Configuration;
using HamptonHawksPlantSales.Api.Filters;
using HamptonHawksPlantSales.Api.Middleware;
using HamptonHawksPlantSales.Core.Interfaces;
using HamptonHawksPlantSales.Core.Validators;
using HamptonHawksPlantSales.Infrastructure.Data;
using HamptonHawksPlantSales.Infrastructure.Services;
using HamptonHawksPlantSales.Infrastructure.Services.ImportAdapters;
using HamptonHawksPlantSales.Infrastructure.Services.ImportReading;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Serilog;

var builder = WebApplication.CreateBuilder(args);

// Serilog
builder.Host.UseSerilog((context, config) =>
    config.ReadFrom.Configuration(context.Configuration)
        .WriteTo.Console());

// Database
var connectionString = builder.Configuration.GetConnectionString("Default")
    ?? throw new InvalidOperationException("ConnectionStrings__Default is not configured.");

builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseNpgsql(connectionString));

// CORS
var allowedCorsOrigins = CorsOriginParser.ParseAllowedOrigins(builder.Configuration);

builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        if (allowedCorsOrigins.Length == 0)
        {
            policy.SetIsOriginAllowed(_ => false);
            return;
        }

        policy.WithOrigins(allowedCorsOrigins)
            .AllowAnyHeader()
            .AllowAnyMethod()
            .AllowCredentials();
    });
});

// Authentication (cookie-based browser sessions)
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "HH.Session";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Strict;
        options.Cookie.SecurePolicy = SessionCookiePolicy.ResolveSecurePolicy(
            builder.Configuration, builder.Environment);
        options.ExpireTimeSpan = TimeSpan.FromHours(12);
        options.SlidingExpiration = true;
        options.Events.OnRedirectToLogin = ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        };
        options.Events.OnRedirectToAccessDenied = ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        };
        // Re-validate the user on every request so disabling an account or changing
        // roles takes effect now, not when the cookie expires.
        options.Events.OnValidatePrincipal = CookiePrincipalValidator.ValidateAsync;
    });

// Authorization with role policies
builder.Services.AddAuthorization(options =>
{
    // Deny by default: any endpoint without [AllowAnonymous] requires a signed-in
    // user, so a controller that forgets [Authorize] is not silently public.
    options.FallbackPolicy = new AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .Build();

    options.AddPolicy("AdminOnly", policy => policy.RequireRole("Admin"));
    options.AddPolicy("PickupCapable", policy => policy.RequireRole("Admin", "Pickup"));
    options.AddPolicy("LookupCapable", policy => policy.RequireRole("Admin", "LookupPrint", "Pickup"));
    options.AddPolicy("POSCapable", policy => policy.RequireRole("Admin", "POS"));
    options.AddPolicy("ReportsCapable", policy => policy.RequireRole("Admin", "Reports"));
});

// Rate limiting. Login is throttled per client address; admin PIN failures are
// counted by AdminPinActionFilter (only failures, so a correct PIN is never
// throttled). The address is the socket peer unless a trusted proxy is configured
// (see TrustedProxies), in which case UseForwardedHeaders has already replaced it
// with the client address that proxy reported.
builder.Services.AddMemoryCache();
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, cancellationToken) =>
    {
        context.HttpContext.Response.ContentType = "application/json";
        var payload = HamptonHawksPlantSales.Core.DTOs.ApiResponse<object>.Fail("Too many attempts. Try again in a minute.");
        var jsonOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        await context.HttpContext.Response.WriteAsync(JsonSerializer.Serialize(payload, jsonOptions), cancellationToken);
    };
    options.AddPolicy(RateLimitPolicies.Login, httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = RateLimitPolicies.LoginPermitLimit,
                Window = RateLimitPolicies.LoginWindow,
                QueueLimit = 0
            }));
});

// Health checks
builder.Services.AddHealthChecks()
    .AddNpgSql(connectionString);

// Swagger (dev only configured below)
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    var xmlFile = $"{typeof(Program).Assembly.GetName().Name}.xml";
    var xmlPath = Path.Combine(AppContext.BaseDirectory, xmlFile);
    if (File.Exists(xmlPath))
        options.IncludeXmlComments(xmlPath);
});

// FluentValidation
builder.Services.AddValidatorsFromAssemblyContaining<CreatePlantValidator>();

// Application services
builder.Services.AddScoped<IPlantService, PlantService>();
builder.Services.AddScoped<IInventoryService, InventoryService>();
builder.Services.AddScoped<ISellerService, SellerService>();
builder.Services.AddScoped<ICustomerService, CustomerService>();
builder.Services.AddScoped<IOrderService, OrderService>();
builder.Services.AddScoped<ISettingsService, SettingsService>();
builder.Services.AddScoped<IReportService, ReportService>();
builder.Services.AddSingleton<ExcelRowReader>();
builder.Services.AddSingleton<CsvRowReader>();
builder.Services.AddSingleton<IImportFormatAdapter, HamptonHawks2026OrdersAdapter>();
builder.Services.AddSingleton<IImportFormatAdapter, TemplateOrdersAdapter>();
builder.Services.AddSingleton<IImportFormatAdapter, HamptonHawksR1PlantsAdapter>();
builder.Services.AddSingleton<IImportFormatAdapter, HamptonHawksSbpInventoryAdapter>();
builder.Services.AddSingleton<IImportFormatAdapter, CanonicalOrdersAdapter>();
builder.Services.AddSingleton<IImportFormatAdapter, CanonicalPlantsAdapter>();
builder.Services.AddSingleton<IImportFormatAdapter, CanonicalInventoryAdapter>();
builder.Services.AddSingleton<FormatAdapterRegistry>();
builder.Services.AddScoped<IImportService, ImportService>();
builder.Services.AddScoped<IPasswordHasher, PasswordHasher>();
builder.Services.AddScoped<IUserService, UserService>();
builder.Services.AddScoped<IAdminService, AdminService>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentUser, HttpCurrentUser>();
builder.Services.AddScoped<IFulfillmentService, FulfillmentService>();
builder.Services.AddScoped<IInventoryProtectionService, InventoryProtectionService>();
builder.Services.AddScoped<IWalkUpService, WalkUpService>();
builder.Services.AddScoped<IWalkUpRegisterService, WalkUpRegisterService>();
builder.Services.AddScoped<IScanSessionService, ScanSessionService>();
builder.Services.AddHostedService<ScanSessionExpiryHostedService>();
builder.Services.AddHostedService<AuthBootstrapService>();
builder.Services.AddScoped<AdminPinActionFilter>();

// Controllers + JSON serialization
builder.Services.AddControllers(options =>
    {
        options.Filters.Add<AdminPinActionFilter>();
    })
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
        options.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
        options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
    });

var app = builder.Build();

// Throws on a malformed address, before anything starts listening.
var forwardedHeadersOptions = TrustedProxies.Resolve(app.Configuration);

// Say so, every single start, where `docker compose logs api` puts it at the top.
// A downgrade nobody can see is how a one-day LAN workaround becomes the
// permanent default.
if (SessionCookiePolicy.AllowInsecureOverHttp(app.Configuration) && !app.Environment.IsDevelopment())
{
    app.Logger.LogWarning(
        "SECURITY: {EnvVar} is ON. Session cookies are issued WITHOUT the Secure attribute on plain-http " +
        "requests, so anyone on this network can read a volunteer's session cookie off the wire and reuse it. " +
        "This exists so phones can stay logged in over http:// on a private LAN for a sale day. " +
        "Unset {EnvVar} to go back to Secure-always. (HttpOnly and SameSite=Strict are unaffected; " +
        "a request the app can see is https still gets a Secure cookie -- behind a reverse proxy that " +
        "means {ProxyEnvVar} must name the proxy, or the app cannot tell.)",
        SessionCookiePolicy.AllowInsecureOverHttpEnvVar,
        SessionCookiePolicy.AllowInsecureOverHttpEnvVar,
        TrustedProxies.KnownProxiesEnvVar);
}

if (forwardedHeadersOptions is not null)
{
    app.Logger.LogInformation(
        "Trusting X-Forwarded-For and X-Forwarded-Proto from {TrustedProxies}, one hop. The request " +
        "scheme and the client address used for logging and rate limiting come from that hop; " +
        "X-Forwarded-* from anyone else is ignored.",
        TrustedProxies.Describe(forwardedHeadersOptions));
}

// Run migrations at startup
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    if (db.Database.IsRelational())
        await db.Database.MigrateAsync();
}

// Middleware

// First, so everything after it -- request logging, the login rate limiter, the
// session cookie's Secure policy -- sees the client's scheme and address instead of
// the proxy's hop. Absent entirely when no proxy is trusted, which is the default:
// an options object with an empty trust list would honour X-Forwarded-* from anyone.
if (forwardedHeadersOptions is not null)
    app.UseForwardedHeaders(forwardedHeadersOptions);

// Tell the shared PIN-failure counter which client this request is from. After the
// forwarded-headers step, so behind a trusted proxy it is the real client address and
// otherwise the socket peer; X-Forwarded-For from an untrusted sender is never read.
app.Use(async (httpContext, next) =>
{
    HamptonHawksPlantSales.Infrastructure.Services.AdminPinGuard.ClientKey =
        HamptonHawksPlantSales.Infrastructure.Services.AdminPinFailures.KeyFor(httpContext.Connection.RemoteIpAddress);
    await next();
});

// Request logging wraps the exception handler, so it logs the status the client
// actually got. Inside it, every exception mapped to a 4xx passed through first and
// was logged as an Error "responded 500" with a stack trace.
app.UseSerilogRequestLogging();
app.UseMiddleware<ExceptionHandlerMiddleware>();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseCors();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
// Probes must stay reachable without a session despite the fallback policy.
app.MapHealthChecks("/health").AllowAnonymous();
// Same probe under /api so the web proxy (which only forwards /api) can reach it.
app.MapHealthChecks("/api/health").AllowAnonymous();
app.MapControllers();

app.MapFallback(async context =>
{
    context.Response.StatusCode = 404;
    context.Response.ContentType = "application/json";
    var response = HamptonHawksPlantSales.Core.DTOs.ApiResponse<object>.Fail("Not found");
    var options = new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase };
    await context.Response.WriteAsync(System.Text.Json.JsonSerializer.Serialize(response, options));
}).AllowAnonymous();

app.Run();

public partial class Program { }

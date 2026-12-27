using System.IO.Compression;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using HospitalManagementSystem.Models;
using HospitalManagementSystem.Services;
using HospitalManagementSystem.Services.Providers;

var builder = WebApplication.CreateBuilder(args);

// Respect cloud-injected PORT (Azure App Service, Container Apps, Render, Railway)
// when ASPNETCORE_URLS and ASPNETCORE_HTTP_PORTS are not explicitly configured.
var port = Environment.GetEnvironmentVariable("PORT");
if (!string.IsNullOrWhiteSpace(port)
    && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_URLS"))
    && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_HTTP_PORTS")))
{
    builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
}

// Add services to the container.
builder.Services.AddControllersWithViews();

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.LoginPath = "/Auth/Login";
        options.AccessDeniedPath = "/Auth/AccessDenied";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = builder.Environment.IsDevelopment()
            ? CookieSecurePolicy.SameAsRequest
            : CookieSecurePolicy.Always;
        options.ExpireTimeSpan = TimeSpan.FromMinutes(30);
        options.SlidingExpiration = true;
        options.Events.OnValidatePrincipal = async context =>
        {
            var userIdStr = context.Principal?.FindFirst("UserId")?.Value;
            var stampClaim = context.Principal?.FindFirst("SecurityStamp")?.Value;

            if (!int.TryParse(userIdStr, out var userId) || string.IsNullOrEmpty(stampClaim))
            {
                context.RejectPrincipal();
                await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                return;
            }

            var cache = context.HttpContext.RequestServices.GetRequiredService<IMemoryCache>();
            var cacheKey = $"user-stamp-{userId}";
            if (!cache.TryGetValue(cacheKey, out string? currentStamp))
            {
                var db = context.HttpContext.RequestServices.GetRequiredService<ApplicationDbContext>();
                currentStamp = await db.Users
                    .AsNoTracking()
                    .Where(u => u.Id == userId)
                    .Select(u => u.SecurityStamp)
                    .FirstOrDefaultAsync();

                cache.Set(cacheKey, currentStamp ?? string.Empty, TimeSpan.FromSeconds(30));
            }

            if (string.IsNullOrEmpty(currentStamp) || !string.Equals(currentStamp, stampClaim, StringComparison.Ordinal))
            {
                context.RejectPrincipal();
                await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            }
        };
    });

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;

    options.AddPolicy("auth-login", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));

    options.AddPolicy("verify-rx", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 30,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0
            }));
});

// Authorization is opt-in by default in ASP.NET Core: a controller with no [Authorize]
// attribute is anonymous. That silently left several controllers unprotected (Staff,
// Medicines, most of MedicalRecords). A fallback policy flips the default to opt-out
// instead - every endpoint requires an authenticated user unless explicitly marked
// [AllowAnonymous].
builder.Services.AddAuthorization(options =>
{
    options.FallbackPolicy = new AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .Build();
});

builder.Services.AddSignalR();
builder.Services.AddMemoryCache();
builder.Services.AddResponseCompression(options =>
{
    options.EnableForHttps = true;
    options.Providers.Add<BrotliCompressionProvider>();
    options.Providers.Add<GzipCompressionProvider>();
});
builder.Services.Configure<BrotliCompressionProviderOptions>(options =>
{
    options.Level = CompressionLevel.Fastest;
});
builder.Services.Configure<GzipCompressionProviderOptions>(options =>
{
    options.Level = CompressionLevel.Fastest;
});
builder.Services.AddHealthChecks();
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    // Cloud platforms (Azure App Service, Container Apps, Render, Railway) terminate TLS
    // at an edge reverse proxy outside loopback; clear defaults so X-Forwarded-Proto is honored.
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});

// ডাটাবেস কানেকশন সেটআপ (অবশ্যই builder.Build() এর আগে থাকতে হবে)
builder.Services.AddDbContextPool<ApplicationDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("DefaultConnection")), poolSize: 128);

// AI spine: a scrubber, an admin-managed provider chain (see AiProviderSetting /
// AiProviderResolver), and one service every AI feature calls through. Provider API
// keys are no longer read from config at request time - they live encrypted in the
// database and are resolved fresh on every call, so an admin updating a key from
// /AiProviderSettings takes effect immediately, no restart required. GeminiOptions/
// GroqOptions are only read once below, to seed the database from whatever was in
// user-secrets before this feature existed.
builder.Services.Configure<GeminiOptions>(builder.Configuration.GetSection("Gemini"));
builder.Services.Configure<GroqOptions>(builder.Configuration.GetSection("Groq"));
builder.Services.Configure<BkashSettings>(builder.Configuration.GetSection("Bkash"));
builder.Services.AddDataProtection()
    .PersistKeysToDbContext<ApplicationDbContext>()
    .SetApplicationName("HospitalManagementSystem");
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<IHospitalClock, SystemHospitalClock>();
builder.Services.AddSingleton<ApiKeyProtector>();
builder.Services.AddScoped<PhiScrubber>();
builder.Services.AddScoped<AiProviderResolver>();
builder.Services.AddScoped<IClinicalAiService, ClinicalAiService>();
builder.Services.AddScoped<IAppointmentBookingService, DoctorScheduleService>();
builder.Services.AddScoped<DemoDataSeeder>();
builder.Services.AddScoped<ILedgerIntegrityService, LedgerIntegrityService>();
builder.Services.AddScoped<IBillingService, BillingService>();
builder.Services.AddScoped<IPharmacyDispenseService, PharmacyDispenseService>();
builder.Services.AddScoped<IAdmissionService, AdmissionService>();
builder.Services.AddScoped<IOperationSchedulingService, OperationSchedulingService>();
builder.Services.AddScoped<IClinicalAccessService, ClinicalAccessService>();
builder.Services.AddSingleton<IPrescriptionSecurityService, PrescriptionSecurityService>();
builder.Services.AddScoped<IAcuityQueueService, AcuityQueueService>();
builder.Services.AddScoped<IConsultationService, ConsultationService>();
builder.Services.AddScoped<ILookupCacheService, LookupCacheService>();
builder.Services.AddSingleton<IArrivalSummaryQueue, ArrivalSummaryQueue>();
builder.Services.AddHostedService<ArrivalSummaryWorker>();

builder.Services.AddHttpClient<GroqClient>();
builder.Services.AddHttpClient<IBkashPaymentService, BkashPaymentService>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(25);
});
builder.Services.AddScoped<IAiTextProvider, GeminiTextProvider>();
builder.Services.AddScoped<IAiTextProvider, GroqTextProvider>();
builder.Services.AddScoped<IAiTextProvider, AnthropicTextProvider>();

HospitalClock.Initialize(builder.Configuration["HospitalSettings:TimeZoneId"]);

var app = builder.Build();

// Fail fast if the prescription HMAC signing key is missing or too short (skipped for --seed-demo).
if (!args.Contains("--seed-demo"))
{
    _ = app.Services.GetRequiredService<IPrescriptionSecurityService>();
}

// Optional cloud-deployment startup hooks (off by default in appsettings.json).
// When enabled via environment variables (Database__AutoMigrate=true,
// Database__AutoSeedDemoIfEmpty=true), applies pending EF Core migrations and seeds
// demo data on first boot of an empty database (checked via Patients, since baseline
// migrations already seed default Roles/Users/Beds/Medicines).
if (!args.Contains("--seed-demo"))
{
    using var startupScope = app.Services.CreateScope();
    var startupLogger = startupScope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    var startupDb = startupScope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    var autoMigrate = app.Configuration.GetValue<bool>("Database:AutoMigrate");
    var autoSeedDemo = app.Configuration.GetValue<bool>("Database:AutoSeedDemoIfEmpty");

    if (autoMigrate && startupDb.Database.IsRelational())
    {
        startupLogger.LogInformation("Database:AutoMigrate is enabled; applying pending EF Core migrations.");
        await startupDb.Database.MigrateAsync();
    }

    if (autoSeedDemo && startupDb.Database.IsRelational() && !await startupDb.Patients.IgnoreQueryFilters().AnyAsync())
    {
        startupLogger.LogInformation("Database:AutoSeedDemoIfEmpty is enabled and Patients table is empty; seeding demo data.");
        var seeder = startupScope.ServiceProvider.GetRequiredService<DemoDataSeeder>();
        await seeder.SeedAsync();
    }
}

// One-time seed: if no provider has ever been configured through the admin UI, copy
// whatever Gemini/Groq keys already exist in config (user-secrets) into the database
// so upgrading to this feature doesn't silently break AI generation for keys the user
// already provided. Runs once per empty table, not on every startup.
using (var scope = app.Services.CreateScope())
{
    var logger = scope.ServiceProvider.GetRequiredService<ILogger<Program>>();
    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    try
    {
        if (db.Database.CanConnect() && !db.AiProviderSettings.Any())
        {
            var protector = scope.ServiceProvider.GetRequiredService<ApiKeyProtector>();
            var geminiOptions = scope.ServiceProvider.GetRequiredService<IOptions<GeminiOptions>>().Value;
            var groqOptions = scope.ServiceProvider.GetRequiredService<IOptions<GroqOptions>>().Value;
            var now = DateTime.UtcNow;
            var priority = 0;

            if (!string.IsNullOrWhiteSpace(geminiOptions.ApiKey))
            {
                db.AiProviderSettings.Add(new AiProviderSetting
                {
                    Provider = AiProviderType.Gemini,
                    EncryptedApiKey = protector.Protect(geminiOptions.ApiKey),
                    ModelId = geminiOptions.ReasoningModel,
                    IsEnabled = true,
                    Priority = priority++,
                    CreatedAt = now,
                    UpdatedAt = now
                });
            }
            if (!string.IsNullOrWhiteSpace(groqOptions.ApiKey))
            {
                db.AiProviderSettings.Add(new AiProviderSetting
                {
                    Provider = AiProviderType.Groq,
                    EncryptedApiKey = protector.Protect(groqOptions.ApiKey),
                    ModelId = groqOptions.Model,
                    IsEnabled = true,
                    Priority = priority++,
                    CreatedAt = now,
                    UpdatedAt = now
                });
            }
            db.SaveChanges();
        }
    }
    catch (Exception ex)
    {
        logger.LogWarning(ex, "Skipped one-time AI provider settings seed during startup.");
    }
}

// Demo data reset, run only via `dotnet run -- --seed-demo` - a CLI flag, not an HTTP
// endpoint, so it can never be triggered by a stray click during a live demo. Wipes and
// rebuilds patients/beds/admissions/appointments/prescriptions/bills/medical records into
// a known-good presentable state, then exits without starting the web server.
if (args.Contains("--seed-demo"))
{
    using var seedScope = app.Services.CreateScope();
    var seeder = seedScope.ServiceProvider.GetRequiredService<DemoDataSeeder>();
    await seeder.SeedAsync();
    return;
}

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}

app.UseForwardedHeaders();

// Baseline HTTP security headers (clickjacking, MIME sniffing, referrer leakage, safe CSP framing rules)
app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    context.Response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
    context.Response.Headers["Permissions-Policy"] = "geolocation=(), microphone=()";
    context.Response.Headers["Content-Security-Policy"] = "object-src 'none'; base-uri 'self'; frame-ancestors 'none'";
    await next();
});

app.UseHttpsRedirection();
app.UseResponseCompression();
app.UseRouting();
app.UseRateLimiter();

app.UseAuthentication();
app.UseAuthorization();
app.MapStaticAssets().AllowAnonymous();

app.MapHealthChecks("/health").AllowAnonymous();

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}")
    .WithStaticAssets();

app.MapHub<HospitalManagementSystem.Hubs.NotificationHub>("/notificationHub").RequireAuthorization();
app.MapHub<HospitalManagementSystem.Hubs.AiStreamHub>("/aiStreamHub").RequireAuthorization();

app.Run();

public partial class Program { }
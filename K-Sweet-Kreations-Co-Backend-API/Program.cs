
using K_Sweet_Kreations_Co_Backend_API.Data;
using K_Sweet_Kreations_Co_Backend_API.Middleware;
using K_Sweet_Kreations_Co_Backend_API.Models;
using K_Sweet_Kreations_Co_Backend_API.Observers;
using K_Sweet_Kreations_Co_Backend_API.Repositories;
using K_Sweet_Kreations_Co_Backend_API.Seeders;
using K_Sweet_Kreations_Co_Backend_API.Services;
using K_Sweet_Kreations_Co_Backend_API.Strategies;
using K_Sweet_Kreations_Co_Backend_API.Factories;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.Data.SqlClient.Extensions.Azure;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;
using System.Text;
using System.Security.Claims;
using System.IdentityModel.Tokens.Jwt;
using System.Threading.RateLimiting;
using K_Sweet_Kreations_Co_Backend_API.Controllers;
using Microsoft.AspNetCore.RateLimiting;
using System.Text.Json.Serialization;
using Microsoft.Extensions.FileProviders;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.DataProtection;

var builder = WebApplication.CreateBuilder(args);
// Migration credentials are only selected for the explicit deployment command.
if (args.Contains("--initialize-database") && builder.Configuration.GetConnectionString("MigrationConnection") is string migrationConnection)
    builder.Configuration["ConnectionStrings:DefaultConnection"] = migrationConnection;
if (builder.Configuration.GetValue<bool>("Hosting:BehindProxy"))
{
    // Opt in only behind the platform ingress. Trust one hop; do not forward Host.
    builder.Services.Configure<ForwardedHeadersOptions>(options => {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
        options.ForwardLimit = 1;
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();
    });
}



if (builder.Configuration.GetValue<bool>("LocalPreview:Enabled") && !builder.Environment.IsDevelopment())
    throw new InvalidOperationException("Local email previews are available only in Development.");
// Configure SQL Server database
if (string.Equals(builder.Configuration["Database:Provider"], "PostgreSQL", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddDbContext<PostgresDbContext>(options => options.UseNpgsql(builder.Configuration.GetConnectionString("DefaultConnection")));
    builder.Services.AddScoped<ApplicationDbContext>(services => services.GetRequiredService<PostgresDbContext>());
}
else
{
    builder.Services.AddDbContext<ApplicationDbContext>(options => {
        if (builder.Environment.IsEnvironment("Testing") || (builder.Environment.IsDevelopment() && builder.Configuration.GetValue<bool>("LocalPreview:Enabled") && builder.Configuration["Database:Provider"] == "SQLite")) options.UseSqlite(builder.Configuration.GetConnectionString("DefaultConnection"));
        else options.UseSqlServer(builder.Configuration.GetConnectionString("DefaultConnection"));
    });
}
// Configure API controllers
builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.ReferenceHandler =
            ReferenceHandler.IgnoreCycles;
    });

// Configure Swagger
builder.Services.AddEndpointsApiExplorer();

builder.Services.AddSwaggerGen(options =>
{
    options.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        Description = "Enter your JWT token."
    });

    options.AddSecurityRequirement(document =>
        new OpenApiSecurityRequirement
        {
            {
                new OpenApiSecuritySchemeReference("Bearer", document),
                new List<string>()
            }
        });
});
builder.Services.AddScoped<
    IPasswordHasher<UserAccount>,
    PasswordHasher<UserAccount>>();


var jwtKey = builder.Configuration["Jwt:Key"]
    ?? throw new InvalidOperationException(
        "JWT secret key is not configured.");

if (Encoding.UTF8.GetByteCount(jwtKey) < 32)
{
    throw new InvalidOperationException(
        "JWT secret key must be at least 32 bytes.");
}

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.Events = new JwtBearerEvents
        {
            OnChallenge = context =>
            {
                context.Response.Cookies.Delete("ksk_session", new CookieOptions { Path = "/api" });
                return Task.CompletedTask;
            },
            OnMessageReceived = context =>
            {
                if (context.Request.Cookies.TryGetValue("ksk_session", out var cookie)) context.Token = cookie;
                return Task.CompletedTask;
            },
            OnTokenValidated = async context =>
            {
                var db = context.HttpContext.RequestServices.GetRequiredService<ApplicationDbContext>();
                var principal = context.Principal!;
                var rawId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
                var jti = principal.FindFirstValue(JwtRegisteredClaimNames.Jti);
                if (!int.TryParse(rawId, out var id) || jti == null) { context.Fail("Invalid session."); return; }
                var hash = AuthController.HashSession(jti);
                var valid = await db.UserSessions.AnyAsync(s => s.UserId == id && s.RefreshTokenHash == hash &&
                    s.RevokedAt == null && s.ExpiresAt > DateTime.UtcNow && s.UserAccount.Active && s.UserAccount.Role == principal.FindFirstValue(ClaimTypes.Role));
                if (!valid) context.Fail("Session expired. Sign in again.");
            }
        };
        options.TokenValidationParameters =
            new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidateAudience = true,
                ValidateLifetime = true,
                ValidateIssuerSigningKey = true,

                ValidIssuer = builder.Configuration["Jwt:Issuer"],
                ValidAudience = builder.Configuration["Jwt:Audience"],

                IssuerSigningKey = new SymmetricSecurityKey(
                    Encoding.UTF8.GetBytes(jwtKey)),

                ClockSkew = TimeSpan.Zero
            };
    });

builder.Services.AddAuthorization();
builder.Services.AddScoped<WebsiteService>();
builder.Services.AddScoped<PrivateImageStore>();
builder.Services.AddSingleton<MediaStorage>();
var origins = builder.Configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [];
builder.Services.AddCors(options => options.AddDefaultPolicy(policy =>
{
    if (origins.Length > 0) policy.WithOrigins(origins).AllowAnyHeader().AllowAnyMethod().AllowCredentials();
}));
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = 429;
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
        RateLimitPartition.GetFixedWindowLimiter(context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = builder.Configuration.GetValue("RateLimits:RequestsPerMinute", 120), Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
    options.AddPolicy("identity", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = builder.Configuration.GetValue("RateLimits:IdentityPerMinute", 15), Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});


builder.Services.AddScoped<IOrderObserver, CustomerNotificationObserver>();

builder.Services.AddScoped<OrderSubject>();

builder.Services.AddScoped<IProductRepository, ProductRepository>();

builder.Services.AddScoped<ProductService>();

builder.Services.AddScoped<
    IOrderPricingStrategy,
    AcceptedQuotationPricingStrategy>();

builder.Services.AddScoped<OrderService>();

builder.Services.AddScoped<
    ICustomerOrderFactory,
    CustomerOrderFactory>();



builder.Services.AddHttpClient<StitchClient>(client => { client.BaseAddress = new Uri("https://express.stitch.money"); client.Timeout = TimeSpan.FromSeconds(12); });
builder.Services.AddScoped<StitchPayments>();
var protection = builder.Services.AddDataProtection();
if (builder.Configuration.GetValue<bool>("Hosting:PersistKeysToDatabase"))
    protection.SetApplicationName("KSweetKreations").PersistKeysToDbContext<ApplicationDbContext>();
else if (builder.Configuration["Hosting:DataProtectionPath"] is string keyPath && !string.IsNullOrWhiteSpace(keyPath))
{
    Directory.CreateDirectory(keyPath);
    protection.SetApplicationName("KSweetKreations").PersistKeysToFileSystem(new DirectoryInfo(keyPath));
}
builder.Services.AddScoped<CheckoutReturnStore>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<StitchReconciliationBatch>();
builder.Services.AddHostedService<StitchReconciliationWorker>();
if (builder.Configuration.GetValue<bool>("Brevo:Enabled"))
{
    if (string.IsNullOrWhiteSpace(builder.Configuration["Brevo:ApiKey"]) ||
        !EmailEvents.ValidAddress(builder.Configuration["Brevo:SenderEmail"]) ||
        !EmailEvents.ValidAddress(builder.Configuration["Brevo:BusinessEmail"]) ||
        !Uri.TryCreate(builder.Configuration["Brevo:WebsiteUrl"], UriKind.Absolute, out var emailWebsite) ||
        emailWebsite.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(emailWebsite.Query) ||
        !string.IsNullOrEmpty(emailWebsite.Fragment) || !string.IsNullOrEmpty(emailWebsite.UserInfo) ||
        (!builder.Environment.IsDevelopment() && !builder.Environment.IsEnvironment("Testing") && emailWebsite.Scheme != "https"))
        throw new InvalidOperationException("Brevo email is enabled but its sender, secret, business inbox or website URL is missing or invalid.");
}
builder.Services.AddHttpClient<BrevoEmailClient>(client => client.Timeout = TimeSpan.FromSeconds(15));
builder.Services.AddScoped<EmailDeliveryBatch>();
builder.Services.AddHostedService<EmailDeliveryWorker>();
var app = builder.Build();
if (builder.Configuration.GetValue<bool>("Hosting:BehindProxy")) app.UseForwardedHeaders();

app.Use(async (context, next) => {
    if (!app.Configuration.GetValue<bool>("LocalPreview:Enabled") && app.Configuration["Website:RedirectOrigin"] is string destination && Uri.TryCreate(destination, UriKind.Absolute, out var target) &&
        !string.Equals(context.Request.Host.Host, target.Host, StringComparison.OrdinalIgnoreCase))
    {
        if (context.Request.Method is "GET" or "HEAD") context.Response.Redirect(destination.TrimEnd('/') + context.Request.Path + context.Request.QueryString, permanent: true);
        else { context.Response.StatusCode = 409; await context.Response.WriteAsJsonAsync(new { message = "The bakery website has moved. Reload the page to continue at " + destination }); }
        return;
    }
    await next();
});

// Explicit deployment command; HTTP startup never applies schema changes.
if (args.Contains("--verify-railway"))
{
    Environment.ExitCode = await DeploymentVerification.Run(app.Services);
    return;
}
if (args.Contains("--verify-media-storage"))
{
    var storage = app.Services.GetRequiredService<MediaStorage>();
    await storage.MigrateLocalFiles();
    foreach (var kind in new[] { "products", "payment-proofs" })
    {
        var name = Guid.NewGuid().ToString("N") + (kind == "products" ? ".png" : ".pdf");
        var bytes = Encoding.ASCII.GetBytes(kind == "products" ? "storage roundtrip check" : "%PDF-1.4\nstorage roundtrip check");
        try {
            await storage.Save(kind, name, new MemoryStream(bytes));
            await using var input = await storage.Open(kind, name) ?? throw new InvalidOperationException("Stored file is missing.");
            using var output = new MemoryStream();
            await input.CopyToAsync(output);
            if (!bytes.SequenceEqual(output.ToArray())) throw new InvalidOperationException("Stored file contents do not match.");
        } finally { await storage.Delete(kind, name); }
    }
    Console.WriteLine("Media storage upload, download and deletion verified; no database records created.");
    return;
}
if (args.Contains("--initialize-database"))
{
    await DatabaseDeployment.InitializeAsync(app.Services);
    return;
}

app.UseMiddleware<GlobalExceptionMiddleware>();

// Enable Swagger during development
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}


if (!app.Environment.IsEnvironment("Testing") && !builder.Configuration.GetValue<bool>("LocalPreview:Enabled")) app.UseHttpsRedirection();

// Enable access to uploaded product images
app.UseDefaultFiles();
app.UseStaticFiles();
if (builder.Configuration["Storage:PublicRoot"] is string publicRoot && !string.IsNullOrWhiteSpace(publicRoot))
{
    Directory.CreateDirectory(publicRoot);
    app.UseStaticFiles(new StaticFileOptions {
        FileProvider = new PhysicalFileProvider(Path.GetFullPath(publicRoot)),
        RequestPath = "/uploads/products"
    });
}

app.UseCors();
app.UseRateLimiter();
app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    if (context.Request.Path.StartsWithSegments("/api"))
    {
        context.Response.Headers.CacheControl = "no-store";
        var origin = context.Request.Headers.Origin.ToString();
        if (context.Request.Method is not ("GET" or "HEAD" or "OPTIONS") && origin.Length > 0 &&
            origin != $"{context.Request.Scheme}://{context.Request.Host}" && !origins.Contains(origin, StringComparer.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = 403;
            await context.Response.WriteAsJsonAsync(new { message = "This website origin is not permitted." });
            return;
        }
    }
    await next();
});
app.UseAuthentication();

app.UseAuthorization();

app.MapControllers();
app.MapGet("/payment-return", () => Results.Redirect("/#payment-return")).AllowAnonymous();
app.MapGet("/api/health", async (ApplicationDbContext db) => {
    try {
        if (db.Database.IsNpgsql() && (await db.Database.GetPendingMigrationsAsync()).Any())
            return Results.Json(new { status = "migration-required" }, statusCode: 503);
        return await db.Database.CanConnectAsync()
            ? Results.Ok(new { status = "healthy" })
            : Results.Json(new { status = "unavailable" }, statusCode: 503);
    } catch {
        return Results.Json(new { status = "unavailable" }, statusCode: 503);
    }
}).AllowAnonymous();

if (app.Environment.IsEnvironment("Testing") || (app.Environment.IsDevelopment() && builder.Configuration.GetValue<bool>("LocalPreview:Enabled") && builder.Configuration["Database:Provider"] == "SQLite"))
{
    using var scope = app.Services.CreateScope();
    await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.EnsureCreatedAsync();
    if (builder.Configuration.GetValue<bool>("LocalPreview:Enabled")) scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>().CreateProtector("KSweet.LocalPreview.Warmup").Protect("ready");
}

if (builder.Configuration.GetValue<bool>("SeedAdmin:Enabled"))
    await AdminSeeder.SeedAdminAsync(app.Services);



await app.Services.GetRequiredService<MediaStorage>().MigrateLocalFiles();
app.MapGet("/uploads/products/{name}", async (string name, MediaStorage storage) => {
    if (!System.Text.RegularExpressions.Regex.IsMatch(name, @"^[a-f0-9]{32}\.(jpg|jpeg|png|webp)$")) return Results.NotFound();
    var stream = await storage.Open("products", name);
    return stream == null ? Results.NotFound() : Results.File(stream, PrivateImageStore.Mime(name));
}).AllowAnonymous();
app.Run();

public partial class Program { }

using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authorization;
using MediTrack.Api.Data;
using MediTrack.Api.Models;
using MediTrack.Api.Contracts;
using MediTrack.Api.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi;

const string bootstrapArgument = "--bootstrap-company-admin";
const string demoSeedArgument = "--seed-demo-data";
const string demoAccountVerifyArgument = "--verify-demo-accounts";
var bootstrapRequested = args.Contains(
    bootstrapArgument,
    StringComparer.Ordinal);
var demoSeedRequested = args.Contains(
    demoSeedArgument,
    StringComparer.Ordinal);
var demoAccountVerifyRequested = args.Contains(
    demoAccountVerifyArgument,
    StringComparer.Ordinal);
if (new[] { bootstrapRequested, demoSeedRequested, demoAccountVerifyRequested }
    .Count(requested => requested) > 1)
{
    throw new ArgumentException(
        "Development bootstrap, seed, and account verification options cannot be combined.");
}

var webArguments = args
    .Where(argument =>
        !string.Equals(argument, bootstrapArgument, StringComparison.Ordinal)
        && !string.Equals(argument, demoSeedArgument, StringComparison.Ordinal)
        && !string.Equals(argument, demoAccountVerifyArgument, StringComparison.Ordinal))
    .ToArray();
var builder = WebApplication.CreateBuilder(webArguments);

builder.Services.AddControllers();
builder.Services.AddScoped<IRepresentativeInvitationEmailSender, SmtpRepresentativeInvitationEmailSender>();
builder.Services.AddScoped<DevelopmentCompanyAdminBootstrapper>();
builder.Services.AddScoped<DevelopmentDemoSeeder>();
builder.Services.AddScoped<DevelopmentDemoAccountVerifier>();

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? throw new InvalidOperationException("Connection string 'DefaultConnection' was not found.");

builder.Services.AddDbContext<ApplicationDbContext>(options =>
    options.UseNpgsql(connectionString));

// Identity
builder.Services
    .AddIdentityCore<ApplicationUser>(options =>
    {
        options.User.RequireUniqueEmail = true;

        options.Password.RequiredLength = 10;
        options.Password.RequireDigit = false;
        options.Password.RequireUppercase = false;
        options.Password.RequireLowercase = false;
        options.Password.RequireNonAlphanumeric = false;

        options.Lockout.MaxFailedAccessAttempts = 5;
        options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
        options.Lockout.AllowedForNewUsers = true;
    })
    .AddEntityFrameworkStores<ApplicationDbContext>()
    .AddDefaultTokenProviders();

// JWT
var jwtKey = builder.Configuration["Jwt:SigningKey"]
    ?? throw new InvalidOperationException("JWT SigningKey is missing.");

var jwtIssuer = "MediTrack.Api";
var jwtAudience = "MediTrack.Mobile";

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwtIssuer,

            ValidateAudience = true,
            ValidAudience = jwtAudience,

            ValidateLifetime = true,
            ClockSkew = TimeSpan.Zero,

            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(
                Encoding.UTF8.GetBytes(jwtKey))
        };

        options.Events = new Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerEvents
        {
            OnChallenge = async context =>
            {
                context.HandleResponse();
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsJsonAsync(
                    new ApiErrorResponse(
                        "UNAUTHENTICATED",
                        "Authentication is required."));
            },
            OnForbidden = async context =>
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                context.Response.ContentType = "application/json";
                var endpoint = context.HttpContext.GetEndpoint();
                var authorizeData = endpoint?.Metadata.GetOrderedMetadata<IAuthorizeData>() ?? [];
                var isCompanyAdminEndpoint = authorizeData.Any(data => data.Policy == "CompanyAdmin");
                var isSystemAdminEndpoint = authorizeData.Any(data => data.Policy == "SystemAdmin");
                await context.Response.WriteAsJsonAsync(
                    new ApiErrorResponse(
                        "FORBIDDEN",
                        isSystemAdminEndpoint
                            ? "A SystemAdmin account is required."
                            : isCompanyAdminEndpoint
                                ? "A CompanyAdmin account is required."
                                : "A representative account is required."));
            }
        };
    });

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("Representative", policy =>
        policy.RequireRole("Representative"));
    options.AddPolicy("CompanyAdmin", policy =>
        policy.RequireRole("CompanyAdmin"));
    options.AddPolicy("SystemAdmin", policy =>
        policy.RequireRole("SystemAdmin"));
});

builder.Services.AddOpenApi(options =>
{
    options.AddDocumentTransformer((document, _, _) =>
    {
        document.Components ??= new OpenApiComponents();
        var components = document.Components;
        var securitySchemes = components.SecuritySchemes ??
            new Dictionary<string, IOpenApiSecurityScheme>();
        components.SecuritySchemes = securitySchemes;
        securitySchemes["Bearer"] =
            new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.Http,
                Scheme = "bearer",
                BearerFormat = "JWT",
                Description = "JWT Bearer access token."
            };

        return System.Threading.Tasks.Task.CompletedTask;
    });

    options.AddOperationTransformer((operation, context, _) =>
    {
        var endpointMetadata =
            context.Description.ActionDescriptor.EndpointMetadata;
        if (endpointMetadata.OfType<IAuthorizeData>().Any()
            && !endpointMetadata.OfType<IAllowAnonymous>().Any())
        {
            operation.Security ??= new List<OpenApiSecurityRequirement>();
            operation.Security.Add(
                new OpenApiSecurityRequirement
                {
                    [new OpenApiSecuritySchemeReference(
                        "Bearer",
                        context.Document,
                        null)] = new List<string>()
                });
        }

        var relativePath = context.Description.RelativePath?.TrimStart('/');
        if (relativePath == "api/representative/tasks")
        {
            var dateParameter = operation.Parameters?
                .OfType<OpenApiParameter>()
                .SingleOrDefault(parameter => parameter.Name == "date");
            if (dateParameter is not null)
            {
                dateParameter.Description =
                    "Optional scheduled date in YYYY-MM-DD format. Defaults to the current date in the representative company's time zone.";
                dateParameter.Schema = new OpenApiSchema
                {
                    Type = JsonSchemaType.String,
                    Format = "date"
                };
            }

            SetResponseExample(
                operation,
                "400",
                """{"code":"INVALID_DATE","message":"Date must use YYYY-MM-DD."}""");
        }
        else if (relativePath == "api/representative/tasks/{taskId}")
        {
            SetResponseExample(
                operation,
                "400",
                """{"code":"INVALID_TASK_ID","message":"Task ID must be a positive integer."}""");
            SetResponseExample(
                operation,
                "404",
                """{"code":"TASK_NOT_FOUND","message":"Task was not found."}""");
        }

        return System.Threading.Tasks.Task.CompletedTask;
    });
});
var app = builder.Build();

if (bootstrapRequested)
{
    await app.Services
        .GetRequiredService<DevelopmentCompanyAdminBootstrapper>()
        .RunAsync();
    return;
}

if (demoAccountVerifyRequested)
{
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider
        .GetRequiredService<DevelopmentDemoAccountVerifier>()
        .VerifyAsync();
    return;
}

if (demoSeedRequested)
{
    if (!app.Environment.IsDevelopment())
    {
        throw new InvalidOperationException(
            "Demo data can only be seeded in the Development environment.");
    }

    await using var scope = app.Services.CreateAsyncScope();
    var result = await scope.ServiceProvider
        .GetRequiredService<DevelopmentDemoSeeder>()
        .SeedAsync();
    Console.WriteLine(
        $"Development demo seed {(result.AlreadySeeded ? "verified existing targets" : "applied updates")}: "
            + $"{result.CustomerCount} customers added, {result.RenamedCustomerCount} customer names normalized, "
            + $"{result.RenamedTaskNotificationCount} task notification labels normalized, "
            + $"and {result.TaskCount} tasks added; "
            + $"{result.TotalDemoCustomers} customers and {result.TotalDemoTasks} tasks total. "
            + $"Task split: {result.CompletedVisitCount} completed, {result.PastDueTaskCount} past due, "
            + $"{result.TodayTaskCount} today, {result.UpcomingTaskCount} upcoming, "
            + $"{result.CancelledTaskCount} cancelled. "
            + $"{result.CompletedVisitCount} completed visits and {result.TotalSubmittedReports} submitted reports. "
            + $"{result.TotalCompanyAdminNotifications} Company Admin notifications and "
            + $"{result.TotalCompanyAdminPreferences} Company Admin preference(s). "
            + $"Company-wide totals: {result.TotalCompanyCustomerCount} customers and "
            + $"{result.TotalCompanyTaskCount} tasks; "
            + $"{result.TotalSubmittedReports} reports from "
            + $"{result.ReportSubmitterCount} representative(s). "
            + $"Accounts: {result.ActiveCompanyCount} active company, "
            + $"{result.ActiveCompanyAdminCount} active Company Admin(s), "
            + $"{result.ActiveRepresentativeCount} active Representative(s). "
            + "No visit or report records were fabricated; completing visits requires live GPS.");
    return;
}


if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.UseSwaggerUI(options =>
    {
        options.SwaggerEndpoint("/openapi/v1.json", "MediTrack API v1");
        options.RoutePrefix = "swagger";
    });
}

app.UseHttpsRedirection();
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = context =>
    {
        if (context.Context.Request.Path.StartsWithSegments("/invitation"))
        {
            context.Context.Response.Headers.CacheControl = "no-store";
        }
    }
});

app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();

app.Run();

static void SetResponseExample(
    OpenApiOperation operation,
    string statusCode,
    string example)
{
    if (operation.Responses is not null
        && operation.Responses.TryGetValue(statusCode, out var response)
        && response.Content is not null
        && response.Content.TryGetValue("application/json", out var mediaType))
    {
        mediaType.Example = JsonNode.Parse(example);
    }
}
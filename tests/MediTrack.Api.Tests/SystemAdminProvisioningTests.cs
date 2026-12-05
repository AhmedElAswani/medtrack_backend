using System.Security.Claims;
using MediTrack.Api.Contracts;
using MediTrack.Api.Contracts.Auth;
using MediTrack.Api.Contracts.SystemAdmin;
using MediTrack.Api.Controllers;
using MediTrack.Api.Data;
using MediTrack.Api.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace MediTrack.Api.Tests;

public sealed class SystemAdminProvisioningTests
{
    [Fact]
    public async Task CreateCompanyRejectsSingleCharacterNameBeforeDatabaseAccess()
    {
        var controller = new SystemAdminController(
            null!,
            null!,
            NullLogger<SystemAdminController>.Instance);

        var result = await controller.CreateCompany(new CreateCompanyRequest(
            "A",
            "UTC",
            "admin@test.com",
            "Admin",
            "ValidPassword123"));

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal(StatusCodes.Status400BadRequest, badRequest.StatusCode);
        Assert.Equal(
            "INVALID_COMPANY_NAME",
            Assert.IsType<ApiErrorResponse>(badRequest.Value).Code);
    }

    [Fact]
    public async Task CreateCompanyAndAdmin_Succeeds()
    {
        await using var scenario = await SystemAdminScenario.CreateAsync();
        
        var result = await scenario.CreateCompanyAsync(
            "Test Company",
            "UTC",
            "admin@testcompany.com",
            "Test Admin",
            "ValidPassword123");

        var response = Assert.IsType<CreateCompanyResponse>(
            Assert.IsType<ObjectResult>(result).Value);
        Assert.Equal(StatusCodes.Status201Created, Assert.IsType<ObjectResult>(result).StatusCode);
        Assert.Equal("Test Company", response.CompanyName);
        Assert.Equal("UTC", response.TimeZoneId);
        Assert.Equal("admin@testcompany.com", response.AdminEmail);
        Assert.Equal("Test Admin", response.AdminFullName);
        Assert.True(response.CompanyId > 0);
        Assert.False(string.IsNullOrEmpty(response.AdminUserId));

        // Verify in database
        await using var db = scenario.CreateDbContext();
        var company = await db.Companies.SingleAsync(c => c.Id == response.CompanyId);
        Assert.Equal("Test Company", company.Name);
        Assert.Equal("UTC", company.TimeZoneId);
        Assert.True(company.IsActive);

        var admin = await db.Users.SingleAsync(u => u.Id == response.AdminUserId);
        Assert.Equal("CompanyAdmin", admin.Role);
        Assert.Equal(response.CompanyId, admin.CompanyId);
        Assert.Equal("admin@testcompany.com", admin.Email);
        Assert.Equal("Test Admin", admin.FullName);
        Assert.True(admin.IsActive);
        Assert.True(admin.EmailConfirmed);
        Assert.False(string.IsNullOrEmpty(admin.PasswordHash));
        Assert.NotEqual("ValidPassword123", admin.PasswordHash);
    }

    [Fact]
    public async Task CreatedAdmin_CanLoginAndAccessCompanyAdminEndpoints()
    {
        await using var scenario = await SystemAdminScenario.CreateAsync();
        
        var createResult = await scenario.CreateCompanyAsync(
            "Login Test Company",
            "UTC",
            "loginadmin@test.com",
            "Login Admin",
            "ValidPassword123");
        var createResponse = Assert.IsType<CreateCompanyResponse>(
            Assert.IsType<ObjectResult>(createResult).Value);

        // Login as the new CompanyAdmin
        var loginResult = await scenario.LoginAsync("loginadmin@test.com", "ValidPassword123");
        var loginResponse = Assert.IsType<OkObjectResult>(loginResult);
        Assert.Equal(StatusCodes.Status200OK, loginResponse.StatusCode);
        var loginBody = Assert.IsType<LoginResponse>(loginResponse.Value);
        Assert.False(string.IsNullOrWhiteSpace(loginBody.AccessToken));
        Assert.False(string.IsNullOrWhiteSpace(loginBody.RefreshToken));
        Assert.True(loginBody.RefreshExpiresIn > 0);

        var refreshResult = await scenario.RefreshAsync(loginBody.RefreshToken);
        var refreshedBody = Assert.IsType<LoginResponse>(
            Assert.IsType<OkObjectResult>(refreshResult).Value);
        Assert.False(string.IsNullOrWhiteSpace(refreshedBody.RefreshToken));
        Assert.NotEqual(loginBody.RefreshToken, refreshedBody.RefreshToken);

        var logoutResult = await scenario.LogoutAsync(refreshedBody.RefreshToken);
        Assert.IsType<NoContentResult>(logoutResult);
        Assert.IsType<UnauthorizedObjectResult>(
            await scenario.RefreshAsync(refreshedBody.RefreshToken));

        // The controller test supplies claims directly; it does not validate the token.
        var listResult = await scenario.ListTasksAsCompanyAdminAsync(createResponse.AdminUserId);
        Assert.IsType<OkObjectResult>(listResult);
    }

    [Fact]
    public async Task CreateCompany_RejectsDuplicateEmail()
    {
        await using var scenario = await SystemAdminScenario.CreateAsync();
        
        await scenario.CreateCompanyAsync(
            "First Company",
            "UTC",
            "duplicate@test.com",
            "First Admin",
            "ValidPassword123");

        var result = await scenario.CreateCompanyAsync(
            "Second Company",
            "UTC",
            "duplicate@test.com",
            "Second Admin",
            "ValidPassword123");

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        Assert.Equal(StatusCodes.Status409Conflict, conflict.StatusCode);
        Assert.Equal("EMAIL_ALREADY_EXISTS", Assert.IsType<ApiErrorResponse>(conflict.Value).Code);
    }

    [Fact]
    public async Task CreateCompany_RejectsDuplicateNameWithoutCreatingAnotherAdmin()
    {
        await using var scenario = await SystemAdminScenario.CreateAsync();
        await scenario.CreateCompanyAsync(
            "Destripution",
            "UTC",
            "first-admin@example.test",
            "First Admin",
            "ValidPassword123");

        var result = await scenario.CreateCompanyAsync(
            "  destripution ",
            "UTC",
            "second-admin@example.test",
            "Second Admin",
            "ValidPassword123");

        var conflict = Assert.IsType<ConflictObjectResult>(result);
        Assert.Equal(
            "COMPANY_ALREADY_EXISTS",
            Assert.IsType<ApiErrorResponse>(conflict.Value).Code);
        await using var db = scenario.CreateDbContext();
        Assert.Equal(
            1,
            await db.Companies.CountAsync(company =>
                company.Name.ToUpper() == "DESTRIPUTION"));
        Assert.False(await db.Users.AnyAsync(user =>
            user.Email == "second-admin@example.test"));
    }

    [Fact]
    public async Task CreateCompany_RejectsInvalidTimeZone()
    {
        await using var scenario = await SystemAdminScenario.CreateAsync();
        
        var result = await scenario.CreateCompanyAsync(
            "Test Company",
            "Invalid/TimeZone",
            "admin@test.com",
            "Test Admin",
            "ValidPassword123");

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal(StatusCodes.Status400BadRequest, badRequest.StatusCode);
        Assert.Equal("INVALID_TIME_ZONE_ID", Assert.IsType<ApiErrorResponse>(badRequest.Value).Code);
    }

    [Fact]
    public async Task CreateCompany_AcceptsValidIanaTimeZone()
    {
        await using var scenario = await SystemAdminScenario.CreateAsync();
        
        // Africa/Cairo is a valid IANA time zone
        var result = await scenario.CreateCompanyAsync(
            "Cairo Company",
            "Africa/Cairo",
            "cairo@test.com",
            "Cairo Admin",
            "ValidPassword123");

        var response = Assert.IsType<CreateCompanyResponse>(
            Assert.IsType<ObjectResult>(result).Value);
        Assert.Equal(StatusCodes.Status201Created, Assert.IsType<ObjectResult>(result).StatusCode);
        Assert.Equal("Africa/Cairo", response.TimeZoneId);
    }

    [Fact]
    public async Task CreateCompany_RejectsWeakPassword()
    {
        await using var scenario = await SystemAdminScenario.CreateAsync();
        
        var result = await scenario.CreateCompanyAsync(
            "Test Company",
            "UTC",
            "weak@test.com",
            "Weak Admin",
            "short"); // Less than 10 chars

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal(StatusCodes.Status400BadRequest, badRequest.StatusCode);
        Assert.Equal("IDENTITY_VALIDATION_FAILED", Assert.IsType<ApiErrorResponse>(badRequest.Value).Code);
    }

    [Theory]
    [InlineData("", "UTC", "admin@test.com", "Admin", "ValidPassword123", "INVALID_COMPANY_NAME")]
    [InlineData("A", "UTC", "admin@test.com", "Admin", "ValidPassword123", "INVALID_COMPANY_NAME")]
    [InlineData("VeryLongCompanyNameThatExceedsTwoHundredCharactersVeryLongCompanyNameThatExceedsTwoHundredCharactersVeryLongCompanyNameThatExceedsTwoHundredCharactersVeryLongCompanyNameThatExceedsTwoHundredCharactersVeryLongCompanyNameThatExceedsTwoHundredCharacters", "UTC", "admin@test.com", "Admin", "ValidPassword123", "INVALID_COMPANY_NAME")]
    [InlineData("Test Co", "", "admin@test.com", "Admin", "ValidPassword123", "INVALID_TIME_ZONE_ID")]
    [InlineData("Test Co", "UTC", "", "Admin", "ValidPassword123", "INVALID_ADMIN_EMAIL")]
    [InlineData("Test Co", "UTC", "not-an-email", "Admin", "ValidPassword123", "INVALID_ADMIN_EMAIL")]
    [InlineData("Test Co", "UTC", "admin@test.com", "", "ValidPassword123", "INVALID_ADMIN_FULL_NAME")]
    [InlineData("Test Co", "UTC", "admin@test.com", "Admin", "", "INVALID_ADMIN_PASSWORD")]
    public async Task CreateCompany_RejectsInvalidFields(
        string companyName, string timeZoneId, string adminEmail, 
        string adminFullName, string adminPassword, string expectedCode)
    {
        await using var scenario = await SystemAdminScenario.CreateAsync();
        
        var result = await scenario.CreateCompanyAsync(
            companyName, timeZoneId, adminEmail, adminFullName, adminPassword);

        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal(StatusCodes.Status400BadRequest, badRequest.StatusCode);
        Assert.Equal(expectedCode, Assert.IsType<ApiErrorResponse>(badRequest.Value).Code);
    }

    [Fact]
    public async Task CreateCompany_CompanyAdminForbidden()
    {
        await using var scenario = await SystemAdminScenario.CreateAsync();
        await using var companyAdmin = scenario.CreateCompanyAdminSession();
        
        var result = await companyAdmin.Controller.CreateCompany(
            new CreateCompanyRequest(
                "Forbidden Company",
                "UTC",
                "forbidden@test.com",
                "Forbidden Admin",
                "ValidPassword123"));

        var forbidden = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status403Forbidden, forbidden.StatusCode);
        Assert.Equal("FORBIDDEN", Assert.IsType<ApiErrorResponse>(forbidden.Value).Code);
    }

    [Fact]
    public async Task CreateCompany_RepresentativeForbidden()
    {
        await using var scenario = await SystemAdminScenario.CreateAsync();
        await using var representative = scenario.CreateRepresentativeSession();
        
        var result = await representative.Controller.CreateCompany(
            new CreateCompanyRequest(
                "Forbidden Company",
                "UTC",
                "forbidden@test.com",
                "Forbidden Admin",
                "ValidPassword123"));

        var forbidden = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status403Forbidden, forbidden.StatusCode);
        Assert.Equal("FORBIDDEN", Assert.IsType<ApiErrorResponse>(forbidden.Value).Code);
    }

    [Fact]
    public async Task CreateCompany_Unauthenticated()
    {
        await using var scenario = await SystemAdminScenario.CreateAsync();
        
        var result = await scenario.CreateCompanyUnauthenticatedAsync(
            new CreateCompanyRequest(
                "Unauth Company",
                "UTC",
                "unauth@test.com",
                "Unauth Admin",
                "ValidPassword123"));

        var unauthorized = Assert.IsType<UnauthorizedObjectResult>(result);
        Assert.Equal(StatusCodes.Status401Unauthorized, unauthorized.StatusCode);
        Assert.Equal("UNAUTHENTICATED", Assert.IsType<ApiErrorResponse>(unauthorized.Value).Code);
    }

    [Fact]
    public async Task CreateCompany_RollbackOnIdentityFailure()
    {
        await using var scenario = await SystemAdminScenario.CreateAsync();
        
        // First create a company with an email
        await scenario.CreateCompanyAsync(
            "First Company",
            "UTC",
            "rollback@test.com",
            "First Admin",
            "ValidPassword123");

        var failedCompanyName = $"Rollback test {Guid.NewGuid():N}";
        var result = await scenario.CreateCompanyAsync(
            failedCompanyName,
            "UTC",
            "rollback@test.com", // Duplicate email
            "Second Admin",
            "ValidPassword123");

        Assert.IsType<ConflictObjectResult>(result);
        Assert.False(await scenario.CompanyExistsAsync(failedCompanyName));
    }

    // Test infrastructure
    internal sealed class SystemAdminScenario : IAsyncDisposable
    {
        private readonly DbContextOptions<ApplicationDbContext> _options;
        private readonly string _connectionString;
        private readonly string _systemAdminId;
        private readonly string _companyAdminId;
        private readonly string _representativeId;
        private readonly HashSet<int> _companyIds = [];
        private readonly HashSet<string> _userIds = [];

        private SystemAdminScenario(
            DbContextOptions<ApplicationDbContext> options,
            string connectionString,
            string systemAdminId,
            string companyAdminId,
            string representativeId,
            int fixtureCompanyId)
        {
            _options = options;
            _connectionString = connectionString;
            _systemAdminId = systemAdminId;
            _companyAdminId = companyAdminId;
            _representativeId = representativeId;
            _companyIds.Add(fixtureCompanyId);
            _userIds.Add(companyAdminId);
            _userIds.Add(representativeId);
        }

        public static async Task<SystemAdminScenario> CreateAsync()
        {
            var connectionString = GetDisposableLocalConnectionString();
            var options = new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseNpgsql(connectionString)
                .Options;

            await using var provider = CreateServiceProvider(connectionString);
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await db.Database.MigrateAsync();

            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var systemAdmin = await db.Users
                .SingleOrDefaultAsync(user => user.Role == "SystemAdmin");
            if (systemAdmin == null)
            {
                var systemAdminId = Guid.NewGuid().ToString();
                var systemAdminEmail = $"sysadmin-{systemAdminId}@test.com";
                systemAdmin = await CreateTestUserAsync(
                    userManager,
                    systemAdminId,
                    systemAdminEmail,
                    "SystemAdmin",
                    companyId: null);
            }

            if (!systemAdmin.IsActive)
            {
                throw new InvalidOperationException(
                    "The SystemAdmin test actor in the isolated database is inactive.");
            }

            var now = DateTime.UtcNow;
            var fixtureCompany = new Company
            {
                Name = $"SystemAdmin test {Guid.NewGuid():N}",
                TimeZoneId = "UTC",
                IsActive = true,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };
            db.Companies.Add(fixtureCompany);
            await db.SaveChangesAsync();

            var fixtureUserIds = new HashSet<string>();
            try
            {
                var companyAdminId = Guid.NewGuid().ToString();
                var companyAdminEmail = $"company-admin-{companyAdminId}@test.com";
                var companyAdmin = await CreateTestUserAsync(
                    userManager,
                    companyAdminId,
                    companyAdminEmail,
                    "CompanyAdmin",
                    fixtureCompany.Id);
                fixtureUserIds.Add(companyAdmin.Id);

                var representativeId = Guid.NewGuid().ToString();
                var representativeEmail = $"representative-{representativeId}@test.com";
                var representative = await CreateTestUserAsync(
                    userManager,
                    representativeId,
                    representativeEmail,
                    "Representative",
                    fixtureCompany.Id);
                fixtureUserIds.Add(representative.Id);

                return new SystemAdminScenario(
                    options,
                    connectionString,
                    systemAdmin.Id,
                    companyAdmin.Id,
                    representative.Id,
                    fixtureCompany.Id);
            }
            catch
            {
                var createdUsers = await db.Users
                    .Where(user => fixtureUserIds.Contains(user.Id))
                    .ToListAsync();
                db.Users.RemoveRange(createdUsers);
                db.Companies.Remove(fixtureCompany);
                await db.SaveChangesAsync();
                throw;
            }
        }

        public ApplicationDbContext CreateDbContext() => new(_options);

        public async Task<IActionResult> CreateCompanyAsync(
            string companyName, string timeZoneId, string adminEmail,
            string adminFullName, string adminPassword)
        {
            await using var provider = CreateServiceProvider(_connectionString);
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var controller = new SystemAdminController(db, userManager, NullLogger<SystemAdminController>.Instance)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity(
                        [
                            new Claim("sub", _systemAdminId),
                            new Claim(ClaimTypes.Role, "SystemAdmin")
                        ], "test"))
                    }
                }
            };

            var result = await controller.CreateCompany(
                new CreateCompanyRequest(companyName, timeZoneId, adminEmail, adminFullName, adminPassword));

            if (result is ObjectResult
                {
                    Value: CreateCompanyResponse response
                })
            {
                _companyIds.Add(response.CompanyId);
                _userIds.Add(response.AdminUserId);
            }

            return result;
        }

        public async Task<IActionResult> CreateCompanyUnauthenticatedAsync(
            CreateCompanyRequest request)
        {
            await using var provider = CreateServiceProvider(_connectionString);
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var controller = new SystemAdminController(
                db,
                userManager,
                NullLogger<SystemAdminController>.Instance)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext()
                }
            };

            return await controller.CreateCompany(request);
        }

        public async Task<IActionResult> LoginAsync(string email, string password)
        {
            await using var provider = CreateServiceProvider(_connectionString);
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var controller = new AuthController(
                userManager,
                CreateConfiguration(),
                db)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext()
                }
            };

            return await controller.Login(new LoginRequest(email, password));
        }

        public async Task<IActionResult> RefreshAsync(string refreshToken)
        {
            await using var provider = CreateServiceProvider(_connectionString);
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var controller = new AuthController(
                userManager,
                CreateConfiguration(),
                db)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext()
                }
            };

            return await controller.Refresh(new RefreshTokenRequest(refreshToken));
        }

        public async Task<IActionResult> LogoutAsync(string refreshToken)
        {
            await using var provider = CreateServiceProvider(_connectionString);
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var controller = new AuthController(
                userManager,
                CreateConfiguration(),
                db)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext()
                }
            };

            return await controller.Logout(new RefreshTokenRequest(refreshToken));
        }

        public async Task<IActionResult> ListTasksAsCompanyAdminAsync(string userId)
        {
            await using var db = CreateDbContext();
            var controller = new CompanyAdminTasksController(db, NullLogger<CompanyAdminTasksController>.Instance)
            {
                ControllerContext = new ControllerContext
                {
                    HttpContext = new DefaultHttpContext
                    {
                        User = new ClaimsPrincipal(new ClaimsIdentity(
                        [
                            new Claim("sub", userId),
                            new Claim(ClaimTypes.Role, "CompanyAdmin")
                        ], "test"))
                    }
                }
            };
            return await controller.ListTasks();
        }

        public async Task<bool> CompanyExistsAsync(string companyName)
        {
            await using var db = CreateDbContext();
            return await db.Companies.AnyAsync(company => company.Name == companyName);
        }

        public async ValueTask DisposeAsync()
        {
            await using var db = CreateDbContext();

            var users = await db.Users
                .Where(user => _userIds.Contains(user.Id))
                .ToListAsync();
            db.Users.RemoveRange(users);
            await db.SaveChangesAsync();

            var companies = await db.Companies
                .Where(company => _companyIds.Contains(company.Id))
                .ToListAsync();
            db.Companies.RemoveRange(companies);
            await db.SaveChangesAsync();
        }

        private static IConfiguration CreateConfiguration()
        {
            return new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Jwt:SigningKey"] = "test-signing-key-that-is-at-least-32-characters-long-for-hmac-sha256"
                })
                .Build();
        }

        private static ServiceProvider CreateServiceProvider(string connectionString)
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddDbContext<ApplicationDbContext>(
                options => options.UseNpgsql(connectionString));
            services
                .AddIdentityCore<ApplicationUser>(ConfigureIdentity)
                .AddEntityFrameworkStores<ApplicationDbContext>();
            return services.BuildServiceProvider();
        }

        private static async Task<ApplicationUser> CreateTestUserAsync(
            UserManager<ApplicationUser> userManager,
            string userId,
            string email,
            string role,
            int? companyId)
        {
            var user = new ApplicationUser
            {
                Id = userId,
                UserName = email,
                NormalizedUserName = email.ToUpperInvariant(),
                Email = email,
                NormalizedEmail = email.ToUpperInvariant(),
                EmailConfirmed = true,
                FullName = "Test User",
                Role = role,
                CompanyId = companyId,
                IsActive = true,
                CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow
            };

            var result = await userManager.CreateAsync(user, "SystemAdmin123!");
            if (!result.Succeeded)
            {
                var errors = string.Join(
                    ", ",
                    result.Errors.Select(error => error.Code));
                throw new InvalidOperationException(
                    $"Failed to create {role} test user: {errors}");
            }

            return user;
        }

        private static void ConfigureIdentity(IdentityOptions options)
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
        }

        private static string GetDisposableLocalConnectionString()
        {
            var connectionString = Environment.GetEnvironmentVariable("MEDITRACK_TEST_CONNECTION_STRING");
            if (string.IsNullOrWhiteSpace(connectionString))
            {
                throw new InvalidOperationException("Set MEDITRACK_TEST_CONNECTION_STRING to a disposable local PostgreSQL database.");
            }
            return connectionString;
        }

        public SystemAdminSession CreateCompanyAdminSession()
        {
            return new SystemAdminSession(this, _companyAdminId, "CompanyAdmin");
        }

        public SystemAdminSession CreateRepresentativeSession()
        {
            return new SystemAdminSession(this, _representativeId, "Representative");
        }

        public sealed class SystemAdminSession : IAsyncDisposable
        {
            private readonly ServiceProvider _provider;
            private readonly AsyncServiceScope _scope;
            public SystemAdminController Controller { get; }

            public SystemAdminSession(
                SystemAdminScenario scenario,
                string userId,
                string roleClaim)
            {
                _provider = CreateServiceProvider(scenario._connectionString);
                _scope = _provider.CreateAsyncScope();
                var db = _scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                var userManager = _scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
                Controller = new SystemAdminController(db, userManager, NullLogger<SystemAdminController>.Instance)
                {
                    ControllerContext = new ControllerContext
                    {
                        HttpContext = new DefaultHttpContext
                        {
                            User = new ClaimsPrincipal(new ClaimsIdentity(
                            [
                                new Claim("sub", userId),
                                new Claim(ClaimTypes.Role, roleClaim)
                            ], "test"))
                        }
                    }
                };
            }

            public async ValueTask DisposeAsync()
            {
                await _scope.DisposeAsync();
                await _provider.DisposeAsync();
            }
        }
    }
}
using System.Security.Claims;
using System.Reflection;
using MediTrack.Api.Controllers;
using MediTrack.Api.Contracts.SystemAdmin;
using MediTrack.Api.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace MediTrack.Api.Tests;

public sealed class SystemAdminDataControllerAuthorizationTests
{
    [Fact]
    public void ControllerRequiresExistingSystemAdminPolicy()
    {
        var authorization = Assert.Single(
            typeof(SystemAdminDataController).GetCustomAttributes(typeof(AuthorizeAttribute), true));

        Assert.Equal("SystemAdmin", Assert.IsType<AuthorizeAttribute>(authorization).Policy);
    }

    [Fact]
    public async Task DashboardRejectsRoleClaimWithoutAuthenticatedUserId()
    {
        var controller = CreateControllerWithRoleOnly();

        var result = await controller.GetDashboard();

        Assert.IsType<UnauthorizedObjectResult>(result);
    }

    [Fact]
    public async Task CompanyListRejectsRoleClaimWithoutAuthenticatedUserId()
    {
        var controller = CreateControllerWithRoleOnly();

        var result = await controller.GetCompanies(null, null);

        Assert.IsType<UnauthorizedObjectResult>(result);
    }

    [Fact]
    public void AuditActivityRedactsQuotedAndUnquotedSensitiveFields()
    {
        var method = typeof(SystemAdminDataController).GetMethod(
            "RedactSensitiveDetails",
            BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(method);

        var result = Assert.IsType<string>(method.Invoke(
            null,
            ["{\"password\":\"private\",\"access_token\":\"private\",\"authorization\":\"Bearer private\"}"]));

        Assert.Equal(
            "{\"password\":\"[redacted]\",\"access_token\":\"[redacted]\",\"authorization\":\"[redacted]\"}",
            result);
    }

    [Fact]
    public void CompanyActivityQueryOrdersByMappedTimestampBeforeProjection()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql("Host=127.0.0.1;Database=medtrack_test")
            .Options;
        using var context = new ApplicationDbContext(options);
        var controller = new SystemAdminDataController(context, null!);
        var method = typeof(SystemAdminDataController).GetMethod(
            "QueryActivity",
            BindingFlags.NonPublic | BindingFlags.Instance);

        Assert.NotNull(method);
        var query = Assert.IsAssignableFrom<IQueryable<SystemAdminActivityResponse>>(
            method.Invoke(controller, [1, null, null, null, null, null]));

        var sql = query.Take(20).ToQueryString();

        Assert.Contains("ORDER BY", sql);
        Assert.Contains("\"OccurredAtUtc\" DESC", sql);
    }

    private static SystemAdminDataController CreateControllerWithRoleOnly()
    {
        var controller = new SystemAdminDataController(null!, null!)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(ClaimTypes.Role, "SystemAdmin")],
                        "test"))
                }
            }
        };
        return controller;
    }
}

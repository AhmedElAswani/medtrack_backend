using System.Security.Claims;
using System.Reflection;
using MediTrack.Api.Controllers;
using MediTrack.Api.Contracts.SystemAdmin;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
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

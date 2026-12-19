using System.Reflection;
using MediTrack.Api.Controllers;
using MediTrack.Api.Data;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace MediTrack.Api.Tests;

public sealed class CompanyAdminInsightsQueryTests
{
    [Fact]
    public void VisitQueryOrdersByMappedFieldsBeforeProjection()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql("Host=127.0.0.1;Database=medtrack_test")
            .Options;
        using var context = new ApplicationDbContext(options);
        var controller = new CompanyAdminInsightsController(context);
        var method = typeof(CompanyAdminInsightsController).GetMethod(
            "BuildVisitQuery",
            BindingFlags.NonPublic | BindingFlags.Instance);

        Assert.NotNull(method);
        var query = Assert.IsAssignableFrom<IQueryable>(
            method.Invoke(controller, [1]));

        var sql = query.ToQueryString();

        Assert.Contains("ORDER BY", sql);
        Assert.Contains("\"StartedAtUtc\" DESC", sql);
        Assert.Contains("\"Id\" DESC", sql);
    }
}

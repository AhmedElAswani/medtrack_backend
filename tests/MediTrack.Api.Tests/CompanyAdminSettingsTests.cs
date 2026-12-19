using System.Security.Claims;
using MediTrack.Api.Contracts.CompanyAdmin;
using MediTrack.Api.Controllers;
using MediTrack.Api.Data;
using MediTrack.Api.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace MediTrack.Api.Tests;

public sealed class CompanyAdminSettingsTests
{
    [Fact]
    public async Task UpdateCompanyProfileChangesOnlySupportedCompanyFields()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        await using var db = scenario.CreateDbContext();

        var result = await CreateSettingsController(db, scenario.CreatorId)
            .UpdateCompanyProfile(new UpdateCompanyProfileRequest(
                "Updated test company",
                "UTC"));

        var response = Assert.IsType<CompanyProfileResponse>(
            Assert.IsType<OkObjectResult>(result).Value);
        Assert.Equal(scenario.CompanyId, response.Id);
        Assert.Equal("Updated test company", response.Name);
        Assert.Equal("UTC", response.TimeZoneId);
        Assert.True(response.IsActive);

        var company = await db.Companies.SingleAsync();
        Assert.Equal("Updated test company", company.Name);
        Assert.Equal("UTC", company.TimeZoneId);
    }

    [Fact]
    public async Task GetPreferencesReturnsDefaultsWithoutCreatingARecord()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        await using var db = scenario.CreateDbContext();

        var result = await CreateSettingsController(db, scenario.CreatorId)
            .GetPreferences();

        var response = Assert.IsType<CompanyPreferenceResponse>(
            Assert.IsType<OkObjectResult>(result).Value);
        Assert.Equal("English", response.Language);
        Assert.Equal("PDF", response.ReportFormat);
        Assert.True(response.EmailNotifications);
        Assert.True(response.TaskNotifications);
        Assert.Empty(await db.CompanyPreferences.ToListAsync());
    }

    [Fact]
    public async Task GetPreferencesDoesNotReturnAnotherAdminsSettings()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        await using var db = scenario.CreateDbContext();
        var otherAdminId = Guid.NewGuid().ToString();
        var now = DateTime.UtcNow;
        db.Users.Add(new ApplicationUser
        {
            Id = otherAdminId,
            UserName = $"other-{otherAdminId}@example.test",
            NormalizedUserName = $"OTHER-{otherAdminId}@EXAMPLE.TEST",
            Email = $"other-{otherAdminId}@example.test",
            NormalizedEmail = $"OTHER-{otherAdminId}@EXAMPLE.TEST",
            EmailConfirmed = true,
            SecurityStamp = Guid.NewGuid().ToString(),
            FullName = "Other Company Admin",
            CompanyId = scenario.CompanyId,
            IsActive = true,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
            Role = "CompanyAdmin"
        });
        db.CompanyPreferences.Add(new CompanyPreference
        {
            CompanyId = scenario.CompanyId,
            UserId = otherAdminId,
            Language = "Arabic",
            ReportFormat = "CSV",
            EmailNotifications = false,
            TaskNotifications = false,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        });
        await db.SaveChangesAsync();

        var result = await CreateSettingsController(db, scenario.CreatorId)
            .GetPreferences();

        var response = Assert.IsType<CompanyPreferenceResponse>(
            Assert.IsType<OkObjectResult>(result).Value);
        Assert.Equal("English", response.Language);
        Assert.Equal("PDF", response.ReportFormat);
        Assert.True(response.EmailNotifications);
        Assert.True(response.TaskNotifications);
    }

    [Fact]
    public async Task UpdatePreferencesPersistsPartialValuesForTheCurrentAdmin()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        await using var db = scenario.CreateDbContext();

        var result = await CreateSettingsController(db, scenario.CreatorId)
            .UpdatePreferences(new UpdateCompanyPreferenceRequest(
                " arabic ",
                null,
                null,
                false));

        var response = Assert.IsType<CompanyPreferenceResponse>(
            Assert.IsType<OkObjectResult>(result).Value);
        Assert.Equal("Arabic", response.Language);
        Assert.Equal("PDF", response.ReportFormat);
        Assert.True(response.EmailNotifications);
        Assert.False(response.TaskNotifications);

        var preference = await db.CompanyPreferences.SingleAsync();
        Assert.Equal(scenario.CompanyId, preference.CompanyId);
        Assert.Equal(scenario.CreatorId, preference.UserId);
        Assert.Equal("Arabic", preference.Language);
        Assert.False(preference.TaskNotifications);
    }

    [Fact]
    public async Task NotificationListIsScopedToTheAuthenticatedCompanyAdmin()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        await using var db = scenario.CreateDbContext();
        var now = DateTime.UtcNow;
        db.CompanyNotifications.AddRange(
            new CompanyNotification
            {
                CompanyId = scenario.CompanyId,
                UserId = scenario.CreatorId,
                Title = "Admin notification",
                Message = "Visible to this admin",
                Category = "tasks",
                IsRead = false,
                CreatedAtUtc = now
            },
            new CompanyNotification
            {
                CompanyId = scenario.CompanyId,
                UserId = scenario.RepresentativeId,
                Title = "Representative notification",
                Message = "Not visible to this admin",
                Category = "tasks",
                IsRead = false,
                CreatedAtUtc = now
            });
        await db.SaveChangesAsync();

        var result = await CreateNotificationsController(db, scenario.CreatorId)
            .ListNotifications();

        var response = Assert.IsType<CompanyNotificationPageResponse>(
            Assert.IsType<OkObjectResult>(result).Value);
        var notification = Assert.Single(response.Items);
        Assert.Equal("Admin notification", notification.Title);
        Assert.Equal(1, response.UnreadCount);
        Assert.Equal(1, response.TotalCount);
    }

    private static CompanyAdminSettingsController CreateSettingsController(
        ApplicationDbContext db,
        string userId)
    {
        var controller = new CompanyAdminSettingsController(
            db,
            NullLogger<CompanyAdminSettingsController>.Instance);
        SetAuthenticatedUser(controller, userId);
        return controller;
    }

    private static CompanyAdminNotificationsController CreateNotificationsController(
        ApplicationDbContext db,
        string userId)
    {
        var controller = new CompanyAdminNotificationsController(db);
        SetAuthenticatedUser(controller, userId);
        return controller;
    }

    private static void SetAuthenticatedUser(ControllerBase controller, string userId)
    {
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim("sub", userId)
                ], "test"))
            }
        };
    }
}

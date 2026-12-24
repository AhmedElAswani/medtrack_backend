using MediTrack.Api.Models;
using MediTrack.Api.Services;
using Xunit;
using TaskEntity = MediTrack.Api.Models.Task;

namespace MediTrack.Api.Tests;

public sealed class DevelopmentDemoSeedPlanTests
{
    [Fact]
    public void CreateMissingTaskPlansFillsOnlyTheMissingStatusBuckets()
    {
        var today = new DateOnly(2026, 12, 21);
        var customers = Enumerable.Range(1, 20)
            .Select(index => new Customer
            {
                CompanyId = 1,
                Name = $"Demo Customer {index}",
                Latitude = 30m,
                Longitude = 31m,
                IsActive = true,
                CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow
            })
            .ToArray();
        var representatives = Enumerable.Range(1, 6)
            .Select(index => new Representative
            {
                UserId = $"representative-{index}",
                CompanyId = 1,
                Role = "Representative",
                IsActive = true,
                CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow
            })
            .ToArray();

        var plans = DevelopmentDemoSeedPlan.CreateMissingTaskPlans(
            today,
            customers,
            representatives,
            new DemoTaskCounts(
                PastDue: 0,
                Today: 1,
                Upcoming: 1,
                Cancelled: 0));

        Assert.Equal(296, plans.Count);
        Assert.Equal(100, plans.Count(plan => plan.Kind == DemoTaskKind.PastDue));
        Assert.Equal(19, plans.Count(plan => plan.Kind == DemoTaskKind.Today));
        Assert.Equal(149, plans.Count(plan => plan.Kind == DemoTaskKind.Upcoming));
        Assert.Equal(28, plans.Count(plan => plan.Kind == DemoTaskKind.Cancelled));
        Assert.Equal(6, plans.Select(plan => plan.Representative.UserId).Distinct().Count());
        Assert.All(
            plans.Where(plan => plan.Kind == DemoTaskKind.PastDue),
            plan => Assert.True(plan.ScheduledDate < today));
        Assert.All(
            plans.Where(plan => plan.Kind == DemoTaskKind.Today),
            plan => Assert.Equal(today, plan.ScheduledDate));
        Assert.All(
            plans.Where(plan => plan.Kind is DemoTaskKind.Upcoming or DemoTaskKind.Cancelled),
            plan => Assert.True(plan.ScheduledDate > today));
    }

    [Fact]
    public void CreateMissingTaskPlansDoesNotDuplicateSatisfiedTargets()
    {
        var plans = DevelopmentDemoSeedPlan.CreateMissingTaskPlans(
            new DateOnly(2026, 12, 21),
            [new Customer
            {
                CompanyId = 1,
                Name = "Demo Customer",
                Latitude = 30m,
                Longitude = 31m,
                IsActive = true,
                CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow
            }],
            [new Representative
            {
                UserId = "representative",
                CompanyId = 1,
                Role = "Representative",
                IsActive = true,
                CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow
            }],
            new DemoTaskCounts(100, 20, 150, 28));

        Assert.Empty(plans);
    }

    [Fact]
    public void LegacyTaskNotificationMessagesAreNormalizedForBothTaskTriggers()
    {
        var messages = DevelopmentDemoSeeder.CreateLegacyTaskNotificationMessages(
        [
            new TaskEntity
            {
                Id = 42,
                CompanyId = 1,
                CustomerId = 1,
                RepresentativeId = "representative-1",
                Status = "Scheduled",
                CreatedByUserId = "admin"
            },
            new TaskEntity
            {
                Id = 43,
                CompanyId = 1,
                CustomerId = 2,
                RepresentativeId = "representative-2",
                Status = "Cancelled",
                CreatedByUserId = "admin"
            }
        ]);

        Assert.Equal(
            "Task 42 was created and assigned.",
            messages[("Task assigned", "Demo task 42 was created and assigned.")]);
        Assert.Equal(
            "Task 43 was updated or cancelled.",
            messages[("Task cancelled", "Demo task 43 was updated or cancelled.")]);
        Assert.DoesNotContain(
            messages.Values,
            message => message.StartsWith("Demo ", StringComparison.Ordinal));
    }

    [Fact]
    public void CustomerNameNormalizationOnlyMatchesKnownSeededIdentities()
    {
        var seededCustomer = new Customer
        {
            Name = "Demo Verification - Sunrise Pharmacy",
            Phone = "+20 2 5550 0101"
        };
        var realCustomer = new Customer
        {
            Name = "Demo Verification - Sunrise Pharmacy",
            Phone = "+20 2 5550 9999"
        };

        Assert.True(DevelopmentDemoSeeder.IsKnownDemoCustomer(seededCustomer));
        Assert.False(DevelopmentDemoSeeder.IsKnownDemoCustomer(realCustomer));
    }

    [Fact]
    public void CreateMissingTaskPlansFillsLargeDemoTargetsWithoutDuplicatingExistingTasks()
    {
        var plans = DevelopmentDemoSeedPlan.CreateMissingTaskPlans(
            new DateOnly(2026, 12, 21),
            [new Customer
            {
                CompanyId = 1,
                Name = "Demo Customer",
                Latitude = 30m,
                Longitude = 31m,
                IsActive = true,
                CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow
            }],
            [new Representative
            {
                UserId = "representative",
                CompanyId = 1,
                Role = "Representative",
                IsActive = true,
                CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow
            }],
            new DemoTaskCounts(15, 4, 6, 3));

        Assert.Equal(270, plans.Count);
        Assert.Equal(85, plans.Count(plan => plan.Kind == DemoTaskKind.PastDue));
        Assert.Equal(16, plans.Count(plan => plan.Kind == DemoTaskKind.Today));
        Assert.Equal(144, plans.Count(plan => plan.Kind == DemoTaskKind.Upcoming));
        Assert.Equal(25, plans.Count(plan => plan.Kind == DemoTaskKind.Cancelled));
    }
}

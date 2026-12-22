using MediTrack.Api.Models;
using MediTrack.Api.Services;
using Xunit;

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

        Assert.Equal(26, plans.Count);
        Assert.Equal(15, plans.Count(plan => plan.Kind == DemoTaskKind.PastDue));
        Assert.Equal(3, plans.Count(plan => plan.Kind == DemoTaskKind.Today));
        Assert.Equal(5, plans.Count(plan => plan.Kind == DemoTaskKind.Upcoming));
        Assert.Equal(3, plans.Count(plan => plan.Kind == DemoTaskKind.Cancelled));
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
            new DemoTaskCounts(15, 4, 6, 3));

        Assert.Empty(plans);
    }
}

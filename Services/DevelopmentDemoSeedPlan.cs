using MediTrack.Api.Models;

namespace MediTrack.Api.Services;

internal enum DemoTaskKind
{
    PastDue,
    Today,
    Upcoming,
    Cancelled
}

internal sealed record DemoTaskPlan(
    Customer Customer,
    Representative Representative,
    DateOnly ScheduledDate,
    DemoTaskKind Kind);

internal readonly record struct DemoTaskCounts(
    int PastDue,
    int Today,
    int Upcoming,
    int Cancelled);

internal static class DevelopmentDemoSeedPlan
{
    private const int TargetPastDueTasks = 100;
    private const int TargetTodayTasks = 20;
    private const int TargetUpcomingTasks = 150;
    private const int TargetCancelledTasks = 28;

    internal static IReadOnlyList<DemoTaskPlan> CreateMissingTaskPlans(
        DateOnly today,
        IReadOnlyList<Customer> customers,
        IReadOnlyList<Representative> representatives,
        DemoTaskCounts currentCounts)
    {
        if (customers.Count == 0)
        {
            throw new ArgumentException(
                "At least one demo customer is required.",
                nameof(customers));
        }

        if (representatives.Count == 0)
        {
            throw new ArgumentException(
                "At least one active representative is required.",
                nameof(representatives));
        }

        var plans = new List<DemoTaskPlan>();
        Add(DemoTaskKind.PastDue, TargetPastDueTasks - currentCounts.PastDue);
        Add(DemoTaskKind.Today, TargetTodayTasks - currentCounts.Today);
        Add(DemoTaskKind.Upcoming, TargetUpcomingTasks - currentCounts.Upcoming);
        Add(DemoTaskKind.Cancelled, TargetCancelledTasks - currentCounts.Cancelled);
        return plans;

        void Add(DemoTaskKind kind, int count)
        {
            for (var index = 0; index < Math.Max(0, count); index++)
            {
                var scheduledDate = kind switch
                {
                    DemoTaskKind.PastDue =>
                        today.AddDays(-1 - index % 7),
                    DemoTaskKind.Today => today,
                    DemoTaskKind.Upcoming or DemoTaskKind.Cancelled =>
                        today.AddDays(1 + index % 7),
                    _ => throw new ArgumentOutOfRangeException(nameof(kind))
                };
                var assignmentIndex = plans.Count;
                plans.Add(new DemoTaskPlan(
                    customers[assignmentIndex % customers.Count],
                    representatives[assignmentIndex % representatives.Count],
                    scheduledDate,
                    kind));
            }
        }
    }
}

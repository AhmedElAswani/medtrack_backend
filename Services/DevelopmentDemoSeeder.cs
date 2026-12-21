using System.Data;
using MediTrack.Api.Data;
using MediTrack.Api.Models;
using Microsoft.EntityFrameworkCore;
using TaskEntity = MediTrack.Api.Models.Task;

namespace MediTrack.Api.Services;

public sealed class DevelopmentDemoSeeder
{
    private const string SeedAction = "DevelopmentDemoSeedApplied";
    private const string SeedEntityType = "DevelopmentDemoSeed";
    private const string SeedEntityId = "demo-data-verification-v1";

    private readonly ApplicationDbContext _context;
    private readonly IHostEnvironment _environment;

    public DevelopmentDemoSeeder(
        ApplicationDbContext context,
        IHostEnvironment environment)
    {
        _context = context;
        _environment = environment;
    }

    public async Task<DevelopmentDemoSeedResult> SeedAsync(
        CancellationToken cancellationToken = default)
    {
        if (!_environment.IsDevelopment())
        {
            throw new InvalidOperationException(
                "Demo data can only be seeded in the Development environment.");
        }

        var pendingMigrations = await _context.Database
            .GetPendingMigrationsAsync(cancellationToken);
        if (pendingMigrations.Any())
        {
            throw new InvalidOperationException(
                "Apply all existing migrations before seeding demo data.");
        }

        var companies = await _context.Companies
            .AsNoTracking()
            .Where(company => company.IsActive)
            .OrderBy(company => company.Id)
            .Take(2)
            .ToListAsync(cancellationToken);
        if (companies.Count != 1)
        {
            throw new InvalidOperationException(
                "Demo seeding requires exactly one active company in the local database.");
        }

        var company = companies[0];
        var admins = await _context.Users
            .AsNoTracking()
            .Where(user =>
                user.CompanyId == company.Id
                && user.Role == "CompanyAdmin"
                && user.IsActive)
            .OrderBy(user => user.Id)
            .Take(2)
            .ToListAsync(cancellationToken);
        if (admins.Count != 1)
        {
            throw new InvalidOperationException(
                "Demo seeding requires exactly one active Company Admin for the active company.");
        }

        var representatives = await (
            from representative in _context.Representatives.AsNoTracking()
            join user in _context.Users.AsNoTracking()
                on representative.UserId equals user.Id
            where representative.CompanyId == company.Id
                && representative.IsActive
                && user.CompanyId == company.Id
                && user.Role == "Representative"
                && user.IsActive
            orderby representative.EmployeeCode, representative.UserId
            select representative)
            .Take(3)
            .ToListAsync(cancellationToken);
        if (representatives.Count < 2)
        {
            throw new InvalidOperationException(
                "Demo seeding requires at least two active Representatives for the active company.");
        }

        await using var transaction = await _context.Database
            .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);

        var alreadySeeded = await _context.AuditLogs
            .AsNoTracking()
            .AnyAsync(log =>
                log.CompanyId == company.Id
                && log.Action == SeedAction
                && log.EntityType == SeedEntityType
                && log.EntityId == SeedEntityId,
                cancellationToken);
        if (alreadySeeded)
        {
            await transaction.CommitAsync(cancellationToken);
            return new DevelopmentDemoSeedResult(
                AlreadySeeded: true,
                CustomerCount: 0,
                TaskCount: 0,
                VisitCount: 0,
                ReportCount: 0);
        }

        var nowUtc = DateTime.UtcNow;
        var timeZone = TimeZoneInfo.FindSystemTimeZoneById(company.TimeZoneId);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(
            nowUtc,
            timeZone));
        var customers = new[]
        {
            new Customer
            {
                CompanyId = company.Id,
                Name = "Demo Verification - Sunrise Pharmacy",
                Address = "18 Tahrir Street, Cairo",
                Phone = "+20 2 5550 0101",
                Latitude = 30.044420m,
                Longitude = 31.235712m,
                IsActive = true,
                CreatedAtUtc = nowUtc,
                UpdatedAtUtc = nowUtc
            },
            new Customer
            {
                CompanyId = company.Id,
                Name = "Demo Verification - Nile Medical",
                Address = "42 Corniche El Nil, Cairo",
                Phone = "+20 2 5550 0102",
                Latitude = 30.062631m,
                Longitude = 31.228128m,
                IsActive = true,
                CreatedAtUtc = nowUtc,
                UpdatedAtUtc = nowUtc
            },
            new Customer
            {
                CompanyId = company.Id,
                Name = "Demo Verification - Garden Clinic",
                Address = "7 Abbas El Akkad Street, Nasr City",
                Phone = "+20 2 5550 0103",
                Latitude = 30.056112m,
                Longitude = 31.345615m,
                IsActive = true,
                CreatedAtUtc = nowUtc,
                UpdatedAtUtc = nowUtc
            },
            new Customer
            {
                CompanyId = company.Id,
                Name = "Demo Verification - Central Care",
                Address = "21 El Hegaz Street, Heliopolis",
                Phone = "+20 2 5550 0104",
                Latitude = 30.117803m,
                Longitude = 31.345474m,
                IsActive = true,
                CreatedAtUtc = nowUtc,
                UpdatedAtUtc = nowUtc
            }
        };
        _context.Customers.AddRange(customers);
        await _context.SaveChangesAsync(cancellationToken);

        var taskPlans = new[]
        {
            new DemoTaskPlan(customers[0], representatives[0], today.AddDays(-2)),
            new DemoTaskPlan(customers[1], representatives[1], today.AddDays(-1)),
            new DemoTaskPlan(customers[2], representatives[0], today),
            new DemoTaskPlan(customers[3], representatives[1], today.AddDays(3))
        };
        var tasks = taskPlans.Select(plan => new TaskEntity
        {
            CompanyId = company.Id,
            RepresentativeId = plan.Representative.UserId,
            CustomerId = plan.Customer.Id,
            ScheduledDate = plan.ScheduledDate,
            Status = "Scheduled",
            CreatedByUserId = admins[0].Id,
            CreatedAtUtc = nowUtc,
            UpdatedAtUtc = nowUtc
        }).ToArray();
        _context.Tasks.AddRange(tasks);
        await _context.SaveChangesAsync(cancellationToken);

        foreach (var task in tasks)
        {
            await CompanyAdminNotificationWriter.AddTaskNotificationAsync(
                _context,
                company.Id,
                "Task assigned",
                $"Demo task {task.Id} was created and assigned.",
                cancellationToken);
        }

        var visits = new List<Visit>(2);
        for (var index = 0; index < 2; index++)
        {
            var task = tasks[index];
            var plan = taskPlans[index];
            var startedAtUtc = nowUtc.AddDays(-index - 1).AddHours(-1);
            var visit = new Visit
            {
                CompanyId = company.Id,
                TaskId = task.Id,
                RepresentativeId = plan.Representative.UserId,
                CustomerId = plan.Customer.Id,
                CustomerLatitude = plan.Customer.Latitude,
                CustomerLongitude = plan.Customer.Longitude,
                StartedAtUtc = startedAtUtc,
                CheckInLatitude = plan.Customer.Latitude,
                CheckInLongitude = plan.Customer.Longitude,
                CheckInAccuracyMeters = 8.5m,
                Status = "Completed",
                CompletedAtUtc = startedAtUtc.AddMinutes(35)
            };
            visits.Add(visit);
        }

        _context.Visits.AddRange(visits);
        await _context.SaveChangesAsync(cancellationToken);

        var reports = new List<VisitReport>(2);
        for (var index = 0; index < visits.Count; index++)
        {
            var taskPlan = taskPlans[index];
            var visit = visits[index];
            reports.Add(new VisitReport
            {
                CompanyId = company.Id,
                VisitId = visit.Id,
                VersionNumber = 1,
                Summary = $"Demo verification visit completed for {taskPlan.Customer.Name}.",
                Notes = "Seeded local development report for workflow verification.",
                NextStep = "Review the account and schedule a follow-up.",
                SubmittedByUserId = taskPlan.Representative.UserId,
                SubmittedAtUtc = visit.CompletedAtUtc!.Value,
                Status = "PendingReview"
            });
        }

        _context.VisitReports.AddRange(reports);
        await _context.SaveChangesAsync(cancellationToken);

        foreach (var report in reports)
        {
            await CompanyAdminNotificationWriter.AddTaskNotificationAsync(
                _context,
                company.Id,
                "Visit report submitted",
                $"Demo visit report for visit {report.VisitId} was submitted for review.",
                cancellationToken);
        }

        _context.AuditLogs.Add(new AuditLog
        {
            CompanyId = company.Id,
            ActorUserId = admins[0].Id,
            Action = SeedAction,
            EntityType = SeedEntityType,
            EntityId = SeedEntityId,
            Details = "Created repeatable local development demo customers, tasks, visits, and reports.",
            OccurredAtUtc = nowUtc
        });
        await _context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return new DevelopmentDemoSeedResult(
            AlreadySeeded: false,
            CustomerCount: customers.Length,
            TaskCount: tasks.Length,
            VisitCount: visits.Count,
            ReportCount: reports.Count);
    }

    private sealed record DemoTaskPlan(
        Customer Customer,
        Representative Representative,
        DateOnly ScheduledDate);
}

public sealed record DevelopmentDemoSeedResult(
    bool AlreadySeeded,
    int CustomerCount,
    int TaskCount,
    int VisitCount,
    int ReportCount);

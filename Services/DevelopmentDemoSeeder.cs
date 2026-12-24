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
    private const string SeedEntityId = "demo-data-verification-v2";
    private const string LegacyCustomerNamePrefix = "Demo Verification - ";

    private static readonly (string Name, string Address, string Phone, decimal Latitude, decimal Longitude)[] BaseCustomerPlans =
    [
        ("Sunrise Pharmacy", "18 Tahrir Street, Downtown Cairo", "+20 2 5550 0101", 30.044420m, 31.235712m),
        ("Nile Medical", "42 Corniche El Nil, Garden City", "+20 2 5550 0102", 30.062631m, 31.228128m),
        ("Garden Clinic", "7 Abbas El Akkad Street, Nasr City", "+20 2 5550 0103", 30.056112m, 31.345615m),
        ("Central Care", "21 El Hegaz Street, Heliopolis", "+20 2 5550 0104", 30.117803m, 31.345474m),
        ("Zamalek Family Clinic", "12 Brazil Street, Zamalek", "+20 2 5550 0105", 30.061820m, 31.219600m),
        ("Dokki Wellness Center", "33 Tahrir Street, Dokki", "+20 2 5550 0106", 30.038200m, 31.211900m),
        ("Maadi Community Pharmacy", "9 Road 9, Maadi", "+20 2 5550 0107", 29.960200m, 31.256900m),
        ("Heliopolis Medical Hub", "15 Baghdad Street, Korba", "+20 2 5550 0108", 30.086100m, 31.326200m),
        ("Nasr City Care", "28 Makram Ebeid Street, Nasr City", "+20 2 5550 0109", 30.060900m, 31.335700m),
        ("Agouza Family Pharmacy", "5 Nile Street, Agouza", "+20 2 5550 0110", 30.061300m, 31.213900m),
        ("Mohandessin Medical", "22 Syria Street, Mohandessin", "+20 2 5550 0111", 30.056400m, 31.199500m),
        ("Shubra General Clinic", "41 Shubra Street, Shubra", "+20 2 5550 0112", 30.080900m, 31.245600m),
        ("New Cairo Wellness", "90 Street, Fifth Settlement", "+20 2 5550 0113", 30.007400m, 31.430100m),
        ("Giza Pyramids Pharmacy", "16 Faisal Street, Giza", "+20 2 5550 0114", 29.995600m, 31.167500m),
        ("Imbaba Medical Center", "3 Sudan Street, Imbaba", "+20 2 5550 0115", 30.073000m, 31.207000m),
        ("October City Clinic", "12 Central Axis, 6th of October", "+20 2 5550 0116", 29.969200m, 30.939400m),
        ("Obour Family Pharmacy", "17 Main District, Obour", "+20 2 5550 0117", 30.229500m, 31.481800m),
        ("Ain Shams Care", "8 El Khalifa El Maamoun Street", "+20 2 5550 0118", 30.078600m, 31.292500m),
        ("Fustat Medical", "14 Salah Salem Road, Old Cairo", "+20 2 5550 0119", 30.005700m, 31.231400m),
        ("Bulaq Health Point", "26 Ramses Street, Bulaq", "+20 2 5550 0120", 30.058800m, 31.238800m)
    ];

    private static readonly (string Name, string City, decimal Latitude, decimal Longitude)[] CustomerAreas =
    [
        ("Nasr City", "Cairo", 30.062000m, 31.336000m),
        ("Heliopolis", "Cairo", 30.087000m, 31.322000m),
        ("Maadi", "Cairo", 29.959000m, 31.258000m),
        ("Dokki", "Giza", 30.039000m, 31.200000m),
        ("Mohandessin", "Giza", 30.060000m, 31.200000m),
        ("Faisal", "Giza", 29.990000m, 31.140000m),
        ("Smouha", "Alexandria", 31.215000m, 29.955000m),
        ("Mansoura Center", "Mansoura", 31.040000m, 31.380000m),
        ("Tanta Center", "Tanta", 30.790000m, 31.000000m),
        ("Ismailia Center", "Ismailia", 30.590000m, 32.270000m)
    ];

    private static readonly string[] CustomerTypes =
    [
        "Al Shifa Pharmacy",
        "El Hayah Pharmacy",
        "Nile Care Pharmacy",
        "Al Amal Medical Center",
        "Family Health Clinic",
        "El Nour Pharmacy",
        "Dar El Teb Clinic",
        "Green Cross Pharmacy"
    ];

    private static readonly (string Name, string Address, string Phone, decimal Latitude, decimal Longitude)[] CustomerPlans =
        BaseCustomerPlans.Concat(CreateAdditionalCustomerPlans()).ToArray();

    private readonly ApplicationDbContext _context;
    private readonly IHostEnvironment _environment;

    public DevelopmentDemoSeeder(
        ApplicationDbContext context,
        IHostEnvironment environment)
    {
        _context = context;
        _environment = environment;
    }

    private static IEnumerable<(string Name, string Address, string Phone, decimal Latitude, decimal Longitude)>
        CreateAdditionalCustomerPlans()
    {
        for (var index = 0; index < 80; index++)
        {
            var area = CustomerAreas[index % CustomerAreas.Length];
            var repeat = index / CustomerAreas.Length;
            var type = CustomerTypes[index % CustomerTypes.Length];
            var number = index + 21;
            yield return (
                $"{type} {number:D3} - {area.Name}",
                $"No. {10 + repeat * 3} Main Street, {area.Name}, {area.City}, Egypt",
                $"+20 10 5550 {number:D4}",
                area.Latitude + (repeat % 4) * 0.001m,
                area.Longitude + (repeat % 5) * 0.001m);
        }
    }

    public async Task<DevelopmentDemoSeedResult> SeedAsync(
        CancellationToken cancellationToken = default)
    {
        DevelopmentDemoDatabaseGuard.Validate(_context, _environment);

        if ((await _context.Database.GetPendingMigrationsAsync(cancellationToken)).Any())
        {
            throw new InvalidOperationException(
                "Apply all existing migrations before seeding demo data.");
        }

        await using var transaction = await _context.Database
            .BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);

        var companies = await _context.Companies
            .AsNoTracking()
            .Where(company => company.IsActive)
            .OrderBy(company => company.Id)
            .ToListAsync(cancellationToken);
        var demoCustomerNames = CustomerPlans
            .Select(plan => plan.Name)
            .ToArray();
        var demoPhoneNumbers = CustomerPlans
            .Select(plan => plan.Phone)
            .ToArray();
        if (companies.Count == 0)
        {
            throw new InvalidOperationException(
                "Demo record seeding requires an existing active company.");
        }

        Company? company;
        if (companies.Count == 1)
        {
            company = companies[0];
        }
        else
        {
            var activeCompanyIds = companies.Select(candidate => candidate.Id).ToArray();
            var demoCustomerCandidates = await _context.Customers
                .AsNoTracking()
                .Where(customer =>
                    activeCompanyIds.Contains(customer.CompanyId)
                    && demoPhoneNumbers.Contains(customer.Phone!))
                .ToListAsync(cancellationToken);
            var demoCompanyIds = demoCustomerCandidates
                .Where(IsKnownDemoCustomer)
                .Select(customer => customer.CompanyId)
                .Distinct()
                .Take(2)
                .ToList();
            company = demoCompanyIds.Count == 1
                ? companies.Single(candidate => candidate.Id == demoCompanyIds[0])
                : null;
        }

        if (company is null)
        {
            throw new InvalidOperationException(
                "Demo record seeding could not identify one existing demo company. " +
                "Create additional companies through the authenticated System Admin workflow.");
        }

        var admins = await _context.Users
            .Where(user =>
                user.CompanyId == company.Id
                && user.Role == "CompanyAdmin"
                && user.IsActive)
            .OrderBy(user => user.Id)
            .ToListAsync(cancellationToken);
        if (admins.Count == 0)
        {
            throw new InvalidOperationException(
                "Demo record seeding requires an existing active Company Admin.");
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
            .ToListAsync(cancellationToken);
        if (representatives.Count == 0)
        {
            throw new InvalidOperationException(
                "Demo record seeding requires at least one existing active Representative.");
        }

        var nowUtc = DateTime.UtcNow;
        var timeZone = TimeZoneInfo.FindSystemTimeZoneById(company.TimeZoneId);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(nowUtc, timeZone));
        var existingCustomers = await _context.Customers
            .Where(customer => customer.CompanyId == company.Id)
            .ToListAsync(cancellationToken);
        var customersRenamed = 0;
        foreach (var customer in existingCustomers.Where(customer =>
                     customer.Name.StartsWith(
                         LegacyCustomerNamePrefix,
                         StringComparison.Ordinal)
                     && IsKnownDemoCustomer(customer)))
        {
            var normalizedName = customer.Name[LegacyCustomerNamePrefix.Length..];
            if (string.IsNullOrWhiteSpace(normalizedName)
                || existingCustomers.Any(candidate =>
                    candidate.Id != customer.Id
                    && string.Equals(
                        candidate.Name,
                        normalizedName,
                        StringComparison.Ordinal)))
            {
                throw new InvalidOperationException(
                    $"Cannot remove the legacy demo prefix from customer {customer.Id} because its normalized name is empty or already in use.");
            }

            customer.Name = normalizedName;
            customer.UpdatedAtUtc = nowUtc;
            customersRenamed++;
        }

        var customersToAdd = new List<Customer>();
        foreach (var plan in CustomerPlans)
        {
            var customerByName = existingCustomers.SingleOrDefault(customer =>
                customer.Name == plan.Name
                || customer.Name == LegacyCustomerNamePrefix + plan.Name);
            if (customerByName is not null)
            {
                if (!string.Equals(
                    customerByName.Phone,
                    plan.Phone,
                    StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"The demo customer name '{plan.Name}' is already in use with different contact data.");
                }

                continue;
            }

            if (existingCustomers.Any(customer => customer.Phone == plan.Phone))
            {
                throw new InvalidOperationException(
                    $"The demo customer phone number for '{plan.Name}' is already assigned to another customer.");
            }

            var customer = new Customer
            {
                CompanyId = company.Id,
                Name = plan.Name,
                Address = plan.Address,
                Phone = plan.Phone,
                Latitude = plan.Latitude,
                Longitude = plan.Longitude,
                IsActive = true,
                CreatedAtUtc = nowUtc,
                UpdatedAtUtc = nowUtc
            };
            customersToAdd.Add(customer);
            existingCustomers.Add(customer);
        }
        _context.Customers.AddRange(customersToAdd);

        foreach (var admin in admins)
        {
            var hasPreference = await _context.CompanyPreferences
                .AnyAsync(preference =>
                    preference.CompanyId == company.Id
                    && preference.UserId == admin.Id,
                    cancellationToken);
            if (!hasPreference)
            {
                _context.CompanyPreferences.Add(new CompanyPreference
                {
                    CompanyId = company.Id,
                    UserId = admin.Id,
                    Language = "English",
                    ReportFormat = "PDF",
                    EmailNotifications = true,
                    TaskNotifications = true,
                    CreatedAtUtc = nowUtc,
                    UpdatedAtUtc = nowUtc
                });
            }
        }

        await _context.SaveChangesAsync(cancellationToken);

        var customers = await _context.Customers
            .AsNoTracking()
            .Where(customer =>
                customer.CompanyId == company.Id
                && demoCustomerNames.Contains(customer.Name))
            .OrderBy(customer => customer.Name)
            .ToListAsync(cancellationToken);
        var demoTasks = await _context.Tasks
            .Where(task =>
                task.CompanyId == company.Id
                && customers.Select(customer => customer.Id).Contains(task.CustomerId))
            .ToListAsync(cancellationToken);
        var adminIds = admins.Select(admin => admin.Id).ToArray();
        var legacyTaskNotificationMessages =
            CreateLegacyTaskNotificationMessages(demoTasks);
        var existingTaskNotifications = await _context.CompanyNotifications
            .Where(notification =>
                notification.CompanyId == company.Id
                && adminIds.Contains(notification.UserId)
                && notification.Category == "tasks")
            .ToListAsync(cancellationToken);
        var taskNotificationsRenamed = 0;
        foreach (var notification in existingTaskNotifications)
        {
            if (legacyTaskNotificationMessages.TryGetValue(
                    (notification.Title, notification.Message),
                    out var normalizedMessage))
            {
                notification.Message = normalizedMessage;
                taskNotificationsRenamed++;
            }
        }

        var demoTaskIds = demoTasks.Select(task => task.Id).ToArray();
        var visits = await _context.Visits
            .AsNoTracking()
            .Where(visit =>
                visit.CompanyId == company.Id
                && demoTaskIds.Contains(visit.TaskId))
            .ToListAsync(cancellationToken);
        var visitByTaskId = visits.ToDictionary(visit => visit.TaskId);
        var visitIds = visits.Select(visit => visit.Id).ToArray();
        var existingReports = await _context.VisitReports
            .Where(report =>
                report.CompanyId == company.Id
                && visitIds.Contains(report.VisitId))
            .OrderBy(report => report.Id)
            .ToListAsync(cancellationToken);
        foreach (var report in existingReports)
        {
            await CompanyAdminNotificationWriter.AddReportSubmittedNotificationAsync(
                _context,
                company.Id,
                report.Id,
                cancellationToken);
        }

        var taskCounts = new DemoTaskCounts(
            PastDue: demoTasks.Count(task =>
                task.Status == "Scheduled"
                && task.ScheduledDate < today
                && (!visitByTaskId.TryGetValue(task.Id, out var visit)
                    || visit.Status != "Completed")),
            Today: demoTasks.Count(task =>
                task.Status == "Scheduled"
                && task.ScheduledDate == today),
            Upcoming: demoTasks.Count(task =>
                task.Status == "Scheduled"
                && task.ScheduledDate > today),
            Cancelled: demoTasks.Count(task => task.Status == "Cancelled"));
        var taskPlans = DevelopmentDemoSeedPlan.CreateMissingTaskPlans(
            today,
            customers,
            representatives,
            taskCounts);
        var tasksToAdd = taskPlans.Select(plan => new TaskEntity
        {
            CompanyId = company.Id,
            RepresentativeId = plan.Representative.UserId,
            CustomerId = plan.Customer.Id,
            ScheduledDate = plan.ScheduledDate,
            Status = plan.Kind == DemoTaskKind.Cancelled ? "Cancelled" : "Scheduled",
            CreatedByUserId = admins[0].Id,
            CreatedAtUtc = nowUtc,
            UpdatedAtUtc = nowUtc,
            CancelledAtUtc = plan.Kind == DemoTaskKind.Cancelled ? nowUtc : null,
            CancelledByUserId = plan.Kind == DemoTaskKind.Cancelled ? admins[0].Id : null,
            CancelReason = plan.Kind == DemoTaskKind.Cancelled
                ? "Cancelled as part of the local development demo dataset."
                : null
        }).ToArray();
        _context.Tasks.AddRange(tasksToAdd);
        await _context.SaveChangesAsync(cancellationToken);

        foreach (var task in tasksToAdd)
        {
            var title = task.Status == "Cancelled" ? "Task cancelled" : "Task assigned";
            var trigger = task.Status == "Cancelled"
                ? "updated or cancelled"
                : "created and assigned";
            await CompanyAdminNotificationWriter.AddTaskNotificationAsync(
                _context,
                company.Id,
                title,
                $"Task {task.Id} was {trigger}.",
                cancellationToken);
        }

        if (customersToAdd.Count > 0
            || customersRenamed > 0
            || tasksToAdd.Length > 0
            || taskNotificationsRenamed > 0)
        {
            var auditExists = await _context.AuditLogs
                .AnyAsync(log =>
                    log.CompanyId == company.Id
                    && log.Action == SeedAction
                    && log.EntityType == SeedEntityType
                    && log.EntityId == SeedEntityId,
                    cancellationToken);
            if (!auditExists)
            {
                _context.AuditLogs.Add(new AuditLog
                {
                    CompanyId = company.Id,
                    ActorUserId = admins[0].Id,
                    Action = SeedAction,
                    EntityType = SeedEntityType,
                    EntityId = SeedEntityId,
                    Details = "Incrementally populated local customers and tasks and normalized task notification labels; visits require live GPS workflow.",
                    OccurredAtUtc = nowUtc
                });
            }
        }
        await _context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        var totalTaskCount = demoTasks.Count + tasksToAdd.Length;
        var totalReports = existingReports.Count;
        var totalNotifications = await _context.CompanyNotifications
            .CountAsync(notification =>
                notification.CompanyId == company.Id
                && adminIds.Contains(notification.UserId),
                cancellationToken);
        var totalPreferences = await _context.CompanyPreferences
            .CountAsync(preference =>
                preference.CompanyId == company.Id
                && adminIds.Contains(preference.UserId),
                cancellationToken);
        var totalCompanyCustomerCount = await _context.Customers
            .CountAsync(customer => customer.CompanyId == company.Id, cancellationToken);
        var totalCompanyTaskCount = await _context.Tasks
            .CountAsync(task => task.CompanyId == company.Id, cancellationToken);
        var reportSubmitterCount = await _context.VisitReports
            .AsNoTracking()
            .Where(report => report.CompanyId == company.Id)
            .Select(report => report.SubmittedByUserId)
            .Distinct()
            .CountAsync(cancellationToken);
        return new DevelopmentDemoSeedResult(
            AlreadySeeded: customersToAdd.Count == 0
                && customersRenamed == 0
                && tasksToAdd.Length == 0
                && taskNotificationsRenamed == 0,
            CustomerCount: customersToAdd.Count,
            RenamedCustomerCount: customersRenamed,
            RenamedTaskNotificationCount: taskNotificationsRenamed,
            TaskCount: tasksToAdd.Length,
            VisitCount: 0,
            ReportCount: 0,
            TotalDemoCustomers: customers.Count,
            TotalDemoTasks: totalTaskCount,
            ActiveCompanyCount: companies.Count,
            ActiveCompanyAdminCount: admins.Count,
            ActiveRepresentativeCount: representatives.Count,
            CompletedVisitCount: visits.Count(visit => visit.Status == "Completed"),
            PastDueTaskCount: taskCounts.PastDue
                + taskPlans.Count(plan => plan.Kind == DemoTaskKind.PastDue),
            TodayTaskCount: taskCounts.Today
                + taskPlans.Count(plan => plan.Kind == DemoTaskKind.Today),
            UpcomingTaskCount: taskCounts.Upcoming
                + taskPlans.Count(plan => plan.Kind == DemoTaskKind.Upcoming),
            CancelledTaskCount: taskCounts.Cancelled
                + taskPlans.Count(plan => plan.Kind == DemoTaskKind.Cancelled),
            TotalSubmittedReports: totalReports,
            TotalCompanyAdminNotifications: totalNotifications,
            TotalCompanyAdminPreferences: totalPreferences,
            TotalCompanyCustomerCount: totalCompanyCustomerCount,
            TotalCompanyTaskCount: totalCompanyTaskCount,
            ReportSubmitterCount: reportSubmitterCount);
    }

    internal static Dictionary<(string Title, string LegacyMessage), string>
        CreateLegacyTaskNotificationMessages(IEnumerable<TaskEntity> tasks) =>
        tasks.SelectMany(task =>
            new[]
            {
                (
                    Title: "Task assigned",
                    LegacyMessage: $"Demo task {task.Id} was created and assigned.",
                    Message: $"Task {task.Id} was created and assigned."),
                (
                    Title: "Task cancelled",
                    LegacyMessage: $"Demo task {task.Id} was updated or cancelled.",
                    Message: $"Task {task.Id} was updated or cancelled.")
            })
            .ToDictionary(
                message => (message.Title, message.LegacyMessage),
                message => message.Message);

    internal static bool IsKnownDemoCustomer(Customer customer) =>
        CustomerPlans.Any(plan =>
            customer.Phone == plan.Phone
            && (customer.Name == plan.Name
                || customer.Name == LegacyCustomerNamePrefix + plan.Name));
}

public sealed record DevelopmentDemoSeedResult(
    bool AlreadySeeded,
    int CustomerCount,
    int RenamedCustomerCount,
    int RenamedTaskNotificationCount,
    int TaskCount,
    int VisitCount,
    int ReportCount,
    int TotalDemoCustomers,
    int TotalDemoTasks,
    int ActiveCompanyCount,
    int ActiveCompanyAdminCount,
    int ActiveRepresentativeCount,
    int CompletedVisitCount,
    int PastDueTaskCount,
    int TodayTaskCount,
    int UpcomingTaskCount,
    int CancelledTaskCount,
    int TotalSubmittedReports,
    int TotalCompanyAdminNotifications,
    int TotalCompanyAdminPreferences,
    int TotalCompanyCustomerCount,
    int TotalCompanyTaskCount,
    int ReportSubmitterCount);

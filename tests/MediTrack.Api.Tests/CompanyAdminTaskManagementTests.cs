using System.Security.Claims;
using MediTrack.Api.Contracts;
using MediTrack.Api.Contracts.CompanyAdmin;
using MediTrack.Api.Contracts.Representative;
using MediTrack.Api.Controllers;
using MediTrack.Api.Data;
using MediTrack.Api.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Task = System.Threading.Tasks.Task;
using TaskEntity = MediTrack.Api.Models.Task;

namespace MediTrack.Api.Tests;

public sealed class CompanyAdminTaskManagementTests
{
    [Fact]
    public async Task DatabaseRoleCheckPreventsRepresentativesFromManagingTasks()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        await using var db = scenario.CreateDbContext();
        var controller = CreateController(
            db,
            scenario.RepresentativeId,
            "CompanyAdmin");

        var result = Assert.IsType<ObjectResult>(await controller.ListTasks());
        Assert.Equal(StatusCodes.Status403Forbidden, result.StatusCode);
        Assert.Equal(
            "FORBIDDEN",
            Assert.IsType<ApiErrorResponse>(result.Value).Code);
    }

    [Fact]
    public async Task AddAndUpdateTaskUseActiveCompanyRecordsAndAllowAnyScheduledDate()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        await using var db = scenario.CreateDbContext();
        var medicine = NewMedicine(scenario.CompanyId, "Task medicine");
        var secondMedicine = NewMedicine(scenario.CompanyId, "Updated task medicine");
        db.Medicines.AddRange(medicine, secondMedicine);
        await db.SaveChangesAsync();
        var controller = CreateController(db, scenario.CreatorId);

        var addResult = await controller.AddTask(new AddTaskRequest(
            scenario.RepresentativeId,
            scenario.CustomerId,
            "2000-01-02",
            [medicine.Id]));
        var added = Assert.IsType<CompanyAdminTaskResponse>(
            Assert.IsType<ObjectResult>(addResult).Value);
        Assert.Equal(StatusCodes.Status201Created, Assert.IsType<ObjectResult>(addResult).StatusCode);
        Assert.Equal(scenario.RepresentativeId, added.RepresentativeId);
        Assert.Equal(scenario.CustomerId, added.ClientId);
        Assert.Equal(new DateOnly(2000, 1, 2), added.ScheduledDate);
        Assert.Equal("Scheduled", added.Status);
        Assert.Null(added.VisitStatus);
        Assert.Equal(scenario.CreatorId, added.CreatedByUserId);
        Assert.Equal(added.CreatedAtUtc, added.UpdatedAtUtc);
        Assert.Equal(medicine.Id, Assert.Single(added.Medicines).MedicineId);

        var updateResult = await controller.UpdateTask(
            added.Id,
            new UpdateTaskRequest(
                scenario.SecondaryRepresentativeId,
                scenario.CustomerId,
                "1999-12-31",
                [secondMedicine.Id]));
        var updated = Assert.IsType<CompanyAdminTaskResponse>(
            Assert.IsType<OkObjectResult>(updateResult).Value);
        Assert.Equal(scenario.SecondaryRepresentativeId, updated.RepresentativeId);
        Assert.Equal(new DateOnly(1999, 12, 31), updated.ScheduledDate);
        Assert.Equal(added.CreatedAtUtc, updated.CreatedAtUtc);
        Assert.True(updated.UpdatedAtUtc > added.UpdatedAtUtc);
        Assert.Equal(secondMedicine.Id, Assert.Single(updated.Medicines).MedicineId);

        db.ChangeTracker.Clear();
        var stored = await db.Tasks.SingleAsync(task => task.Id == added.Id);
        Assert.Equal(scenario.CompanyId, stored.CompanyId);
        Assert.Equal(scenario.CreatorId, stored.CreatedByUserId);
        Assert.Equal("Scheduled", stored.Status);
        Assert.Equal(
            secondMedicine.Id,
            await db.TaskMedicines
                .Where(assignment => assignment.TaskId == added.Id)
                .Select(assignment => assignment.MedicineId)
                .SingleAsync());
        var notifications = await db.CompanyNotifications
            .AsNoTracking()
            .OrderBy(notification => notification.Id)
            .ToListAsync();
        Assert.Collection(
            notifications,
            notification =>
            {
                Assert.Equal(scenario.CompanyId, notification.CompanyId);
                Assert.Equal(scenario.CreatorId, notification.UserId);
                Assert.Equal("Task assigned", notification.Title);
                Assert.Equal("tasks", notification.Category);
                Assert.False(notification.IsRead);
            },
            notification =>
            {
                Assert.Equal(scenario.CompanyId, notification.CompanyId);
                Assert.Equal(scenario.CreatorId, notification.UserId);
                Assert.Equal("Task updated", notification.Title);
                Assert.Equal("tasks", notification.Category);
                Assert.False(notification.IsRead);
            });
    }

    [Fact]
    public async Task DisabledTaskNotificationsDoNotCreateInAppNotifications()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        await using var db = scenario.CreateDbContext();
        var now = DateTime.UtcNow;
        var medicine = NewMedicine(scenario.CompanyId, "Notification test medicine", now);
        db.Medicines.Add(medicine);
        db.CompanyPreferences.Add(new CompanyPreference
        {
            CompanyId = scenario.CompanyId,
            UserId = scenario.CreatorId,
            Language = "English",
            ReportFormat = "PDF",
            EmailNotifications = true,
            TaskNotifications = false,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        });
        await db.SaveChangesAsync();

        var result = await CreateController(db, scenario.CreatorId).AddTask(
            new AddTaskRequest(
                scenario.RepresentativeId,
                scenario.CustomerId,
                "2099-12-31",
                [medicine.Id]));

        Assert.Equal(
            StatusCodes.Status201Created,
            Assert.IsType<ObjectResult>(result).StatusCode);
        Assert.Empty(await db.CompanyNotifications.ToListAsync());
    }

    [Fact]
    public async Task FutureAssignmentPersistsAndIsVisibleOnlyToItsRepresentative()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        await using var db = scenario.CreateDbContext();
        var medicine = NewMedicine(scenario.CompanyId, "Future assignment medicine");
        db.Medicines.Add(medicine);
        await db.SaveChangesAsync();

        var scheduledDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(30));
        var createResult = await CreateController(db, scenario.CreatorId).AddTask(
            new AddTaskRequest(
                scenario.RepresentativeId,
                scenario.CustomerId,
                scheduledDate.ToString("yyyy-MM-dd"),
                [medicine.Id]));

        var created = Assert.IsType<CompanyAdminTaskResponse>(
            Assert.IsType<ObjectResult>(createResult).Value);
        Assert.Equal(StatusCodes.Status201Created, Assert.IsType<ObjectResult>(createResult).StatusCode);
        Assert.Equal(scenario.RepresentativeId, created.RepresentativeId);
        Assert.Equal(scheduledDate, created.ScheduledDate);
        Assert.Equal("Scheduled", created.Status);

        var storedTask = await db.Tasks.AsNoTracking()
            .SingleAsync(task => task.Id == created.Id);
        Assert.Equal(scenario.CompanyId, storedTask.CompanyId);
        Assert.Equal(scenario.RepresentativeId, storedTask.RepresentativeId);
        Assert.Equal(scheduledDate, storedTask.ScheduledDate);
        Assert.True(await db.TaskMedicines.AnyAsync(assignment =>
            assignment.CompanyId == scenario.CompanyId
            && assignment.TaskId == created.Id
            && assignment.MedicineId == medicine.Id));

        var assignedList = Assert.IsType<OkObjectResult>(
            await CreateRepresentativeController(db, scenario.RepresentativeId)
                .GetTasks(null));
        var assignedTasks = Assert.IsAssignableFrom<IEnumerable<RepresentativeTaskListItem>>(
            assignedList.Value);
        var assignedTask = Assert.Single(assignedTasks, task => task.Id == created.Id);
        Assert.Equal(scheduledDate, assignedTask.ScheduledDate);
        Assert.False(assignedTask.IsToday);

        var otherRepresentativeController = CreateRepresentativeController(
            db,
            scenario.SecondaryRepresentativeId);
        var otherList = Assert.IsType<OkObjectResult>(
            await otherRepresentativeController.GetTasks(null));
        Assert.DoesNotContain(
            Assert.IsAssignableFrom<IEnumerable<RepresentativeTaskListItem>>(otherList.Value),
            task => task.Id == created.Id);
        Assert.IsType<NotFoundObjectResult>(
            await otherRepresentativeController.GetTask(created.Id));
    }

    [Fact]
    public async Task TaskListIsTenantScopedIncludesInactiveAndVisitStatusAndIsOrdered()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        await using var db = scenario.CreateDbContext();
        var controller = CreateController(db, scenario.CreatorId);
        var now = DateTime.UtcNow;
        var visitMedicine = NewMedicine(scenario.CompanyId, "Visit task medicine", now);
        db.Medicines.Add(visitMedicine);
        await db.SaveChangesAsync();
        db.TaskMedicines.Add(new TaskMedicine
        {
            CompanyId = scenario.CompanyId,
            TaskId = scenario.TaskId,
            MedicineId = visitMedicine.Id
        });
        db.Tasks.Add(new TaskEntity
        {
            CompanyId = scenario.CompanyId,
            RepresentativeId = scenario.RepresentativeId,
            CustomerId = scenario.CustomerId,
            ScheduledDate = DateOnly.FromDateTime(now.AddDays(2)),
            Status = "Cancelled",
            CreatedByUserId = scenario.CreatorId,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
            CancelledAtUtc = now,
            CancelledByUserId = scenario.CreatorId,
            CancelReason = "No longer required"
        });

        var foreign = await AddForeignRecordsAsync(db, now);
        db.Tasks.Add(new TaskEntity
        {
            CompanyId = foreign.Company.Id,
            RepresentativeId = foreign.Representative.UserId,
            CustomerId = foreign.Client.Id,
            ScheduledDate = DateOnly.FromDateTime(now.AddDays(30)),
            Status = "Scheduled",
            CreatedByUserId = foreign.RepresentativeUser.Id,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        });
        await db.SaveChangesAsync();

        var visit = NewCompletedVisit(scenario, scenario.TaskId, now);
        db.Visits.Add(visit);
        var representative = await db.Representatives.SingleAsync(
            profile => profile.UserId == scenario.RepresentativeId);
        var representativeUser = await db.Users.SingleAsync(
            user => user.Id == scenario.RepresentativeId);
        var client = await db.Customers.SingleAsync(
            candidate => candidate.Id == scenario.CustomerId);
        representative.IsActive = false;
        representativeUser.IsActive = false;
        client.IsActive = false;
        await db.SaveChangesAsync();

        var result = Assert.IsType<OkObjectResult>(await controller.ListTasks());
        var tasks = Assert.IsAssignableFrom<IEnumerable<CompanyAdminTaskResponse>>(result.Value)
            .ToList();
        Assert.Equal(2, tasks.Count);
        Assert.Equal(
            tasks.OrderByDescending(task => task.ScheduledDate)
                .ThenByDescending(task => task.CreatedAtUtc)
                .ThenByDescending(task => task.Id)
                .Select(task => task.Id),
            tasks.Select(task => task.Id));

        var completedTask = Assert.Single(tasks, task => task.Id == scenario.TaskId);
        Assert.Equal("Scheduled", completedTask.Status);
        Assert.Equal("Completed", completedTask.VisitStatus);
        Assert.Equal(visit.Id, completedTask.VisitId);
        Assert.False(completedTask.RepresentativeIsActive);
        Assert.False(completedTask.ClientIsActive);
        Assert.Single(completedTask.Medicines);
        Assert.Contains(tasks, task => task.Status == "Cancelled");
        Assert.DoesNotContain(tasks, task =>
            task.RepresentativeId == foreign.Representative.UserId);

        var foreignTask = await db.Tasks
            .Where(task => task.CompanyId == foreign.Company.Id)
            .Select(task => task.Id)
            .SingleAsync();
        Assert.IsType<NotFoundObjectResult>(
            await controller.GetTask(foreignTask));
    }

    [Fact]
    public async Task AddTaskRejectsInvalidDuplicateForeignAndInactiveRelatedRecords()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        await using var db = scenario.CreateDbContext();
        var now = DateTime.UtcNow;
        var medicine = NewMedicine(scenario.CompanyId, "Task validation medicine", now);
        db.Medicines.Add(medicine);
        await db.SaveChangesAsync();
        var foreign = await AddForeignRecordsAsync(db, now);
        var foreignMedicine = NewMedicine(foreign.Company.Id, "Foreign task medicine", now);
        db.Medicines.Add(foreignMedicine);
        await db.SaveChangesAsync();

        var controller = CreateController(db, scenario.CreatorId);
        AssertBadRequest(
            await controller.AddTask(new AddTaskRequest(
                scenario.RepresentativeId,
                scenario.CustomerId,
                "not-a-date",
                [])),
            "INVALID_TASK_DATE");
        AssertBadRequest(
            await controller.AddTask(new AddTaskRequest(
                scenario.RepresentativeId,
                scenario.CustomerId,
                "2026-01-02",
                [medicine.Id, medicine.Id])),
            "DUPLICATE_TASK_MEDICINE");
        AssertNotFound(
            await controller.AddTask(new AddTaskRequest(
                "missing-representative",
                scenario.CustomerId,
                "2026-01-02",
                [medicine.Id])),
            "REPRESENTATIVE_NOT_FOUND");
        AssertNotFound(
            await controller.AddTask(new AddTaskRequest(
                scenario.RepresentativeId,
                int.MaxValue,
                "2026-01-02",
                [medicine.Id])),
            "CLIENT_NOT_FOUND");
        AssertNotFound(
            await controller.AddTask(new AddTaskRequest(
                scenario.RepresentativeId,
                scenario.CustomerId,
                "2026-01-02",
                [foreignMedicine.Id])),
            "MEDICINE_NOT_FOUND");
        AssertNotFound(
            await controller.AddTask(new AddTaskRequest(
                foreign.Representative.UserId,
                scenario.CustomerId,
                "2026-01-02",
                [medicine.Id])),
            "REPRESENTATIVE_NOT_FOUND");
        AssertNotFound(
            await controller.AddTask(new AddTaskRequest(
                scenario.RepresentativeId,
                foreign.Client.Id,
                "2026-01-02",
                [medicine.Id])),
            "CLIENT_NOT_FOUND");

        var representative = await db.Representatives.SingleAsync(
            profile => profile.UserId == scenario.RepresentativeId);
        var representativeUser = await db.Users.SingleAsync(
            user => user.Id == scenario.RepresentativeId);
        representative.IsActive = false;
        representativeUser.IsActive = false;
        await db.SaveChangesAsync();
        AssertConflict(
            await controller.AddTask(new AddTaskRequest(
                scenario.RepresentativeId,
                scenario.CustomerId,
                "2026-01-02",
                [medicine.Id])),
            "REPRESENTATIVE_INACTIVE");

        representative.IsActive = true;
        representativeUser.IsActive = true;
        var client = await db.Customers.SingleAsync(
            candidate => candidate.Id == scenario.CustomerId);
        client.IsActive = false;
        await db.SaveChangesAsync();
        AssertConflict(
            await controller.AddTask(new AddTaskRequest(
                scenario.RepresentativeId,
                scenario.CustomerId,
                "2026-01-02",
                [medicine.Id])),
            "CLIENT_INACTIVE");

        client.IsActive = true;
        medicine.IsActive = false;
        await db.SaveChangesAsync();
        AssertConflict(
            await controller.AddTask(new AddTaskRequest(
                scenario.RepresentativeId,
                scenario.CustomerId,
                "2026-01-02",
                [medicine.Id])),
            "MEDICINE_INACTIVE");
    }

    [Fact]
    public async Task VisitFreezesTaskContextAndMedicinesAndPreventsCancellation()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        await using var db = scenario.CreateDbContext();
        var medicine = NewMedicine(scenario.CompanyId, "Frozen task medicine");
        db.Medicines.Add(medicine);
        await db.SaveChangesAsync();
        db.TaskMedicines.Add(new TaskMedicine
        {
            CompanyId = scenario.CompanyId,
            TaskId = scenario.TaskId,
            MedicineId = medicine.Id
        });
        await db.SaveChangesAsync();
        var now = DateTime.UtcNow;
        var visit = NewCompletedVisit(scenario, scenario.TaskId, now);
        db.Visits.Add(visit);
        await db.SaveChangesAsync();

        var controller = CreateController(db, scenario.CreatorId);
        AssertConflict(
            await controller.UpdateTask(
                scenario.TaskId,
                new UpdateTaskRequest(
                    scenario.SecondaryRepresentativeId,
                    scenario.CustomerId,
                    "2030-01-01",
                    [])),
            "TASK_FROZEN_AFTER_VISIT");
        AssertConflict(
            await controller.CancelTask(
                scenario.TaskId,
                new CancelTaskRequest("Cancellation after visit")),
            "TASK_HAS_VISIT");

        db.ChangeTracker.Clear();
        var task = await db.Tasks.SingleAsync(candidate => candidate.Id == scenario.TaskId);
        Assert.Equal(scenario.RepresentativeId, task.RepresentativeId);
        Assert.Equal(scenario.CustomerId, task.CustomerId);
        Assert.Equal(scenario.ScheduledDate, task.ScheduledDate);
        Assert.Equal("Scheduled", task.Status);
        Assert.True(await db.TaskMedicines.AnyAsync(assignment =>
            assignment.TaskId == scenario.TaskId
            && assignment.MedicineId == medicine.Id));
        Assert.Equal("Completed", (await db.Visits.SingleAsync(
            candidate => candidate.Id == visit.Id)).Status);
    }

    [Fact]
    public async Task CancellationRequiresReasonAndPreservesTaskAndMedicines()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        await using var db = scenario.CreateDbContext();
        var medicine = NewMedicine(scenario.CompanyId, "Cancellation medicine");
        db.Medicines.Add(medicine);
        await db.SaveChangesAsync();
        var controller = CreateController(db, scenario.CreatorId);
        var addResult = await controller.AddTask(new AddTaskRequest(
            scenario.RepresentativeId,
            scenario.CustomerId,
            "2020-05-01",
            [medicine.Id]));
        var added = Assert.IsType<CompanyAdminTaskResponse>(
            Assert.IsType<ObjectResult>(addResult).Value);

        AssertBadRequest(
            await controller.CancelTask(added.Id, new CancelTaskRequest("  ")),
            "INVALID_TASK_CANCELLATION_REASON");
        AssertBadRequest(
            await controller.CancelTask(
                added.Id,
                new CancelTaskRequest(new string('r', 501))),
            "INVALID_TASK_CANCELLATION_REASON");

        Assert.IsType<NoContentResult>(
            await controller.CancelTask(
                added.Id,
                new CancelTaskRequest("  No longer needed  ")));
        AssertConflict(
            await controller.UpdateTask(
                added.Id,
                new UpdateTaskRequest(
                    scenario.RepresentativeId,
                    scenario.CustomerId,
                    "2020-05-01",
                    [medicine.Id])),
            "TASK_CANCELLED");
        AssertConflict(
            await controller.CancelTask(
                added.Id,
                new CancelTaskRequest("Another reason")),
            "TASK_CANCELLED");

        db.ChangeTracker.Clear();
        var stored = await db.Tasks.SingleAsync(task => task.Id == added.Id);
        Assert.Equal("Cancelled", stored.Status);
        Assert.Equal("No longer needed", stored.CancelReason);
        Assert.Equal(scenario.CreatorId, stored.CancelledByUserId);
        Assert.NotNull(stored.CancelledAtUtc);
        Assert.True(stored.UpdatedAtUtc >= stored.CancelledAtUtc);
        Assert.True(await db.TaskMedicines.AnyAsync(assignment =>
            assignment.TaskId == added.Id
            && assignment.MedicineId == medicine.Id));
        var cancellationNotification = await db.CompanyNotifications
            .AsNoTracking()
            .SingleAsync(notification =>
                notification.CompanyId == scenario.CompanyId
                && notification.UserId == scenario.CreatorId
                && notification.Title == "Task cancelled");
        Assert.Equal($"Task {added.Id} was cancelled.", cancellationNotification.Message);
        Assert.Equal("tasks", cancellationNotification.Category);
    }

    private static CompanyAdminTasksController CreateController(
        ApplicationDbContext db,
        string userId,
        string roleClaim = "CompanyAdmin")
    {
        var controller = new CompanyAdminTasksController(
            db,
            NullLogger<CompanyAdminTasksController>.Instance);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim("sub", userId),
                    new Claim(ClaimTypes.Role, roleClaim)
                ], "test"))
            }
        };
        return controller;
    }

    private static RepresentativeTasksController CreateRepresentativeController(
        ApplicationDbContext db,
        string userId)
    {
        var controller = new RepresentativeTasksController(
            db,
            NullLogger<RepresentativeTasksController>.Instance);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim("sub", userId),
                    new Claim(ClaimTypes.Role, "Representative")
                ], "test"))
            }
        };
        return controller;
    }

    private static Medicine NewMedicine(
        int companyId,
        string name,
        DateTime? now = null)
    {
        var timestamp = now ?? DateTime.UtcNow;
        return new Medicine
        {
            CompanyId = companyId,
            Name = name,
            IsActive = true,
            CreatedAtUtc = timestamp,
            UpdatedAtUtc = timestamp
        };
    }

    private static Visit NewCompletedVisit(
        VisitStartScenario scenario,
        int taskId,
        DateTime now) =>
        new()
        {
            CompanyId = scenario.CompanyId,
            TaskId = taskId,
            RepresentativeId = scenario.RepresentativeId,
            CustomerId = scenario.CustomerId,
            CustomerLatitude = VisitStartScenario.CustomerLatitude,
            CustomerLongitude = VisitStartScenario.CustomerLongitude,
            StartedAtUtc = now.AddHours(-1),
            CheckInLatitude = VisitStartScenario.CustomerLatitude,
            CheckInLongitude = VisitStartScenario.CustomerLongitude,
            CheckInAccuracyMeters = 5m,
            Status = "Completed",
            CompletedAtUtc = now
        };

    private static async Task<ForeignRecords> AddForeignRecordsAsync(
        ApplicationDbContext db,
        DateTime now)
    {
        var company = new Company
        {
            Name = $"Foreign task test {Guid.NewGuid():N}",
            TimeZoneId = "UTC",
            IsActive = true,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };
        db.Companies.Add(company);
        await db.SaveChangesAsync();

        var email = $"foreign-task-{Guid.NewGuid():N}@example.test";
        var user = new ApplicationUser
        {
            Id = Guid.NewGuid().ToString(),
            UserName = email,
            NormalizedUserName = email.ToUpperInvariant(),
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
            EmailConfirmed = true,
            FullName = "Foreign Representative",
            CompanyId = company.Id,
            Role = "Representative",
            IsActive = true,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();

        var representative = new Representative
        {
            UserId = user.Id,
            CompanyId = company.Id,
            Role = "Representative",
            IsActive = true,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };
        var client = new Customer
        {
            CompanyId = company.Id,
            Name = "Foreign Client",
            Latitude = 0m,
            Longitude = 0m,
            IsActive = true,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };
        db.Representatives.Add(representative);
        db.Customers.Add(client);
        await db.SaveChangesAsync();
        return new ForeignRecords(company, user, representative, client);
    }

    private static void AssertBadRequest(IActionResult result, string expectedCode)
    {
        var badRequest = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal(
            expectedCode,
            Assert.IsType<ApiErrorResponse>(badRequest.Value).Code);
    }

    private static void AssertConflict(IActionResult result, string expectedCode)
    {
        var conflict = Assert.IsType<ConflictObjectResult>(result);
        Assert.Equal(
            expectedCode,
            Assert.IsType<ApiErrorResponse>(conflict.Value).Code);
    }

    private static void AssertNotFound(IActionResult result, string expectedCode)
    {
        var notFound = Assert.IsType<NotFoundObjectResult>(result);
        Assert.Equal(
            expectedCode,
            Assert.IsType<ApiErrorResponse>(notFound.Value).Code);
    }

    private sealed record ForeignRecords(
        Company Company,
        ApplicationUser RepresentativeUser,
        Representative Representative,
        Customer Client);
}

using System.Globalization;
using System.Security.Claims;
using MediTrack.Api.Contracts;
using MediTrack.Api.Contracts.CompanyAdmin;
using MediTrack.Api.Data;
using MediTrack.Api.Models;
using MediTrack.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TaskEntity = MediTrack.Api.Models.Task;

namespace MediTrack.Api.Controllers;

[ApiController]
[Route("api/company-admin/tasks")]
[Authorize(Policy = "CompanyAdmin")]
public sealed class CompanyAdminTasksController : ControllerBase
{
    private readonly ApplicationDbContext _context;
    private readonly ILogger<CompanyAdminTasksController> _logger;

    public CompanyAdminTasksController(
        ApplicationDbContext context,
        ILogger<CompanyAdminTasksController> logger)
    {
        _context = context;
        _logger = logger;
    }

    [HttpGet]
    [Produces("application/json")]
    [ProducesResponseType(typeof(IReadOnlyList<CompanyAdminTaskResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> ListTasks()
    {
        var adminResult = await GetCompanyAdminAsync();
        if (adminResult.Value is not CompanyAdminIdentity admin)
        {
            return adminResult.Result!;
        }

        return Ok(await LoadTaskResponsesAsync(admin.CompanyId));
    }

    [HttpGet("{taskId:int}")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(CompanyAdminTaskResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetTask(int taskId)
    {
        if (taskId <= 0)
        {
            return InvalidTaskId();
        }

        var adminResult = await GetCompanyAdminAsync();
        if (adminResult.Value is not CompanyAdminIdentity admin)
        {
            return adminResult.Result!;
        }

        var task = (await LoadTaskResponsesAsync(admin.CompanyId, taskId))
            .SingleOrDefault();
        return task == null ? TaskNotFound() : Ok(task);
    }

    [HttpPost]
    [Produces("application/json")]
    [ProducesResponseType(typeof(CompanyAdminTaskResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> AddTask([FromBody] AddTaskRequest? request)
    {
        var validationError = ValidateTaskFields(
            request?.RepresentativeId,
            request?.ClientId,
            request?.ScheduledDate,
            request?.MedicineIds,
            out var scheduledDate);
        if (validationError != null)
        {
            return validationError;
        }

        var adminResult = await GetCompanyAdminAsync();
        if (adminResult.Value is not CompanyAdminIdentity admin)
        {
            return adminResult.Result!;
        }

        var validRequest = request!;
        await using var transaction = await _context.Database.BeginTransactionAsync();
        try
        {
            await LockRepresentativeAsync(
                validRequest.RepresentativeId!,
                admin.CompanyId);

            var representative = await FindRepresentativeAsync(
                validRequest.RepresentativeId!,
                admin.CompanyId);
            if (representative == null)
            {
                await transaction.RollbackAsync();
                return RepresentativeNotFound();
            }

            if (!representative.Profile.IsActive || !representative.User.IsActive)
            {
                await transaction.RollbackAsync();
                return RepresentativeInactive();
            }

            await LockClientAsync(validRequest.ClientId!.Value, admin.CompanyId);
            var client = await FindClientAsync(validRequest.ClientId.Value, admin.CompanyId);
            if (client == null)
            {
                await transaction.RollbackAsync();
                return ClientNotFound();
            }

            if (!client.IsActive)
            {
                await transaction.RollbackAsync();
                return ClientInactive();
            }

            await LockMedicinesAsync(validRequest.MedicineIds!, admin.CompanyId);
            var medicines = await FindMedicinesAsync(
                validRequest.MedicineIds!,
                admin.CompanyId);
            if (medicines.Count != validRequest.MedicineIds!.Count)
            {
                await transaction.RollbackAsync();
                return MedicineNotFound();
            }

            if (medicines.Any(medicine => !medicine.IsActive))
            {
                await transaction.RollbackAsync();
                return MedicineInactive();
            }

            var now = DateTime.UtcNow;
            var task = new TaskEntity
            {
                CompanyId = admin.CompanyId,
                RepresentativeId = representative.Profile.UserId,
                CustomerId = client.Id,
                ScheduledDate = scheduledDate,
                Status = "Scheduled",
                CreatedByUserId = admin.UserId,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };
            _context.Tasks.Add(task);
            await _context.SaveChangesAsync();

            AddTaskMedicines(task, validRequest.MedicineIds!);
            await _context.SaveChangesAsync();
            await CompanyAdminNotificationWriter.AddTaskNotificationAsync(
                _context,
                admin.CompanyId,
                "Task assigned",
                $"Task {task.Id} was created and assigned.");
            await _context.SaveChangesAsync();
            await transaction.CommitAsync();

            var response = (await LoadTaskResponsesAsync(admin.CompanyId, task.Id))
                .SingleOrDefault();
            if (response == null)
            {
                _logger.LogError(
                    "Created Task {TaskId} could not be loaded for its response.",
                    task.Id);
                return OperationFailed();
            }

            return StatusCode(StatusCodes.Status201Created, response);
        }
        catch (DbUpdateException exception)
        {
            await transaction.RollbackAsync();
            _context.ChangeTracker.Clear();
            _logger.LogError(
                exception,
                "Failed to create a Task for company {CompanyId}.",
                admin.CompanyId);
            return OperationFailed();
        }
    }

    [HttpPut("{taskId:int}")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(CompanyAdminTaskResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> UpdateTask(
        int taskId,
        [FromBody] UpdateTaskRequest? request)
    {
        if (taskId <= 0)
        {
            return InvalidTaskId();
        }

        var validationError = ValidateTaskFields(
            request?.RepresentativeId,
            request?.ClientId,
            request?.ScheduledDate,
            request?.MedicineIds,
            out var scheduledDate);
        if (validationError != null)
        {
            return validationError;
        }

        var adminResult = await GetCompanyAdminAsync();
        if (adminResult.Value is not CompanyAdminIdentity admin)
        {
            return adminResult.Result!;
        }

        var validRequest = request!;
        if (!await _context.Tasks.AnyAsync(task =>
            task.Id == taskId && task.CompanyId == admin.CompanyId))
        {
            return TaskNotFound();
        }

        await using var transaction = await _context.Database.BeginTransactionAsync();
        try
        {
            await LockRepresentativeAsync(
                validRequest.RepresentativeId!,
                admin.CompanyId);
            await LockTaskAsync(taskId, admin.CompanyId);

            var task = await _context.Tasks.SingleOrDefaultAsync(candidate =>
                candidate.Id == taskId
                && candidate.CompanyId == admin.CompanyId);
            if (task == null)
            {
                await transaction.RollbackAsync();
                return TaskNotFound();
            }

            if (task.Status == "Cancelled")
            {
                await transaction.RollbackAsync();
                return TaskCancelled();
            }

            if (await _context.Visits.AnyAsync(visit =>
                visit.CompanyId == admin.CompanyId
                && visit.TaskId == taskId))
            {
                await transaction.RollbackAsync();
                return TaskFrozenAfterVisit();
            }

            var representative = await FindRepresentativeAsync(
                validRequest.RepresentativeId!,
                admin.CompanyId);
            if (representative == null)
            {
                await transaction.RollbackAsync();
                return RepresentativeNotFound();
            }

            if (!representative.Profile.IsActive || !representative.User.IsActive)
            {
                await transaction.RollbackAsync();
                return RepresentativeInactive();
            }

            await LockClientAsync(validRequest.ClientId!.Value, admin.CompanyId);
            var client = await FindClientAsync(validRequest.ClientId.Value, admin.CompanyId);
            if (client == null)
            {
                await transaction.RollbackAsync();
                return ClientNotFound();
            }

            if (!client.IsActive)
            {
                await transaction.RollbackAsync();
                return ClientInactive();
            }

            await LockMedicinesAsync(validRequest.MedicineIds!, admin.CompanyId);
            var medicines = await FindMedicinesAsync(
                validRequest.MedicineIds!,
                admin.CompanyId);
            if (medicines.Count != validRequest.MedicineIds!.Count)
            {
                await transaction.RollbackAsync();
                return MedicineNotFound();
            }

            if (medicines.Any(medicine => !medicine.IsActive))
            {
                await transaction.RollbackAsync();
                return MedicineInactive();
            }

            task.RepresentativeId = representative.Profile.UserId;
            task.CustomerId = client.Id;
            task.ScheduledDate = scheduledDate;
            task.UpdatedAtUtc = DateTime.UtcNow;
            await ReplaceTaskMedicinesAsync(task, validRequest.MedicineIds!);
            await _context.SaveChangesAsync();
            await CompanyAdminNotificationWriter.AddTaskNotificationAsync(
                _context,
                admin.CompanyId,
                "Task updated",
                $"Task {task.Id} was updated.");
            await _context.SaveChangesAsync();
            await transaction.CommitAsync();

            var response = (await LoadTaskResponsesAsync(admin.CompanyId, task.Id))
                .SingleOrDefault();
            if (response == null)
            {
                _logger.LogError(
                    "Updated Task {TaskId} could not be loaded for its response.",
                    task.Id);
                return OperationFailed();
            }

            return Ok(response);
        }
        catch (DbUpdateConcurrencyException exception)
        {
            await transaction.RollbackAsync();
            _context.ChangeTracker.Clear();
            _logger.LogInformation(
                exception,
                "Task {TaskId} changed concurrently during update.",
                taskId);
            return TaskUpdateConflict();
        }
        catch (DbUpdateException exception)
        {
            await transaction.RollbackAsync();
            _context.ChangeTracker.Clear();
            if (IsTaskContextFrozenException(exception))
            {
                return TaskFrozenAfterVisit();
            }

            _logger.LogError(
                exception,
                "Failed to update Task {TaskId}.",
                taskId);
            return OperationFailed();
        }
    }

    [HttpPost("{taskId:int}/cancel")]
    [Produces("application/json")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> CancelTask(
        int taskId,
        [FromBody] CancelTaskRequest? request)
    {
        if (taskId <= 0)
        {
            return InvalidTaskId();
        }

        var reason = request?.Reason?.Trim();
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > 500)
        {
            return BadRequest(new ApiErrorResponse(
                "INVALID_TASK_CANCELLATION_REASON",
                "A non-empty cancellation reason of at most 500 characters is required."));
        }

        var adminResult = await GetCompanyAdminAsync();
        if (adminResult.Value is not CompanyAdminIdentity admin)
        {
            return adminResult.Result!;
        }

        await using var transaction = await _context.Database.BeginTransactionAsync();
        try
        {
            await LockTaskAsync(taskId, admin.CompanyId);
            var task = await _context.Tasks.SingleOrDefaultAsync(candidate =>
                candidate.Id == taskId
                && candidate.CompanyId == admin.CompanyId);
            if (task == null)
            {
                await transaction.RollbackAsync();
                return TaskNotFound();
            }

            if (task.Status == "Cancelled")
            {
                await transaction.RollbackAsync();
                return TaskCancelled();
            }

            if (await _context.Visits.AnyAsync(visit =>
                visit.CompanyId == admin.CompanyId
                && visit.TaskId == taskId))
            {
                await transaction.RollbackAsync();
                return TaskHasVisit();
            }

            var now = DateTime.UtcNow;
            task.Status = "Cancelled";
            task.CancelledAtUtc = now;
            task.CancelledByUserId = admin.UserId;
            task.CancelReason = reason;
            task.UpdatedAtUtc = now;
            await _context.SaveChangesAsync();
            await CompanyAdminNotificationWriter.AddTaskNotificationAsync(
                _context,
                admin.CompanyId,
                "Task cancelled",
                $"Task {task.Id} was cancelled.");
            await _context.SaveChangesAsync();
            await transaction.CommitAsync();
            return NoContent();
        }
        catch (DbUpdateConcurrencyException exception)
        {
            await transaction.RollbackAsync();
            _context.ChangeTracker.Clear();
            _logger.LogInformation(
                exception,
                "Task {TaskId} changed concurrently during cancellation.",
                taskId);
            return TaskUpdateConflict();
        }
        catch (DbUpdateException exception)
        {
            await transaction.RollbackAsync();
            _context.ChangeTracker.Clear();
            _logger.LogError(
                exception,
                "Failed to cancel Task {TaskId}.",
                taskId);
            return OperationFailed();
        }
    }

    private IQueryable<TaskRow> TaskRows(int companyId, int? taskId = null)
    {
        var query =
            from task in _context.Tasks.AsNoTracking()
            join profile in _context.Representatives.AsNoTracking()
                on new { task.CompanyId, UserId = task.RepresentativeId }
                equals new { profile.CompanyId, profile.UserId }
            join representative in _context.Users.AsNoTracking()
                on profile.UserId equals representative.Id
            join client in _context.Customers.AsNoTracking()
                on new { task.CompanyId, CustomerId = task.CustomerId }
                equals new { client.CompanyId, CustomerId = client.Id }
            join visit in _context.Visits.AsNoTracking()
                on new { task.CompanyId, TaskId = task.Id }
                equals new { visit.CompanyId, visit.TaskId }
                into visitJoin
            from visit in visitJoin.DefaultIfEmpty()
            where task.CompanyId == companyId
                && representative.CompanyId == companyId
                && representative.Role == "Representative"
            select new { task, profile, representative, client, visit };

        if (taskId.HasValue)
        {
            query = query.Where(row => row.task.Id == taskId.Value);
        }

        return query
            .OrderByDescending(row => row.task.ScheduledDate)
            .ThenByDescending(row => row.task.CreatedAtUtc)
            .ThenByDescending(row => row.task.Id)
            .Select(row => new TaskRow(
                row.task.Id,
                row.task.RepresentativeId,
                row.representative.FullName,
                row.profile.IsActive && row.representative.IsActive,
                row.task.CustomerId,
                row.client.Name,
                row.client.Address,
                row.client.Phone,
                row.client.IsActive,
                row.task.ScheduledDate,
                row.task.Status,
                row.visit == null ? (int?)null : row.visit.Id,
                row.visit == null ? null : row.visit.Status,
                row.visit == null ? null : row.visit.StartedAtUtc,
                row.visit == null ? null : row.visit.CompletedAtUtc,
                row.visit == null ? null : row.visit.AbandonedAtUtc,
                row.task.CreatedByUserId,
                row.task.CreatedAtUtc,
                row.task.UpdatedAtUtc,
                row.task.CancelledAtUtc,
                row.task.CancelledByUserId,
                row.task.CancelReason));
    }

    private async Task<List<CompanyAdminTaskResponse>> LoadTaskResponsesAsync(
        int companyId,
        int? taskId = null)
    {
        var tasks = await TaskRows(companyId, taskId).ToListAsync();
        if (tasks.Count == 0)
        {
            return [];
        }

        var taskIds = tasks.Select(task => task.Id).ToArray();
        var medicines = await (
            from assignment in _context.TaskMedicines.AsNoTracking()
            join medicine in _context.Medicines.AsNoTracking()
                on new { assignment.CompanyId, assignment.MedicineId }
                equals new { medicine.CompanyId, MedicineId = medicine.Id }
            where assignment.CompanyId == companyId
                && taskIds.Contains(assignment.TaskId)
                && medicine.CompanyId == companyId
            orderby assignment.TaskId, medicine.Id
            select new TaskMedicineRow(
                assignment.TaskId,
                medicine.Id,
                medicine.Name,
                medicine.Strength,
                medicine.DosageForm,
                medicine.Description,
                medicine.IsActive))
            .ToListAsync();
        var medicinesByTask = medicines
            .GroupBy(medicine => medicine.TaskId)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<CompanyAdminTaskMedicineResponse>)group
                    .Select(medicine => new CompanyAdminTaskMedicineResponse(
                        medicine.MedicineId,
                        medicine.Name,
                        medicine.Strength,
                        medicine.DosageForm,
                        medicine.Description,
                        medicine.IsActive))
                    .ToList());

        return tasks.Select(task => new CompanyAdminTaskResponse(
            task.Id,
            task.RepresentativeId,
            task.RepresentativeName,
            task.RepresentativeIsActive,
            task.ClientId,
            task.ClientName,
            task.ClientAddress,
            task.ClientPhone,
            task.ClientIsActive,
            task.ScheduledDate,
            task.Status,
            task.VisitId,
            task.VisitStatus,
            task.VisitStartedAtUtc,
            task.VisitCompletedAtUtc,
            task.VisitAbandonedAtUtc,
            medicinesByTask.TryGetValue(task.Id, out var taskMedicines)
                ? taskMedicines
                : Array.Empty<CompanyAdminTaskMedicineResponse>(),
            task.CreatedByUserId,
            task.CreatedAtUtc,
            task.UpdatedAtUtc,
            task.CancelledAtUtc,
            task.CancelledByUserId,
            task.CancelReason))
            .ToList();
    }

    private async Task<TargetRepresentative?> FindRepresentativeAsync(
        string representativeId,
        int companyId)
    {
        var profile = await _context.Representatives.SingleOrDefaultAsync(candidate =>
            candidate.UserId == representativeId
            && candidate.CompanyId == companyId
            && candidate.Role == "Representative");
        if (profile == null)
        {
            return null;
        }

        var user = await _context.Users.SingleOrDefaultAsync(candidate =>
            candidate.Id == representativeId
            && candidate.CompanyId == companyId
            && candidate.Role == "Representative");
        return user == null ? null : new TargetRepresentative(profile, user);
    }

    private async Task<Customer?> FindClientAsync(int clientId, int companyId) =>
        await _context.Customers.SingleOrDefaultAsync(client =>
            client.Id == clientId
            && client.CompanyId == companyId);

    private async Task<List<Medicine>> FindMedicinesAsync(
        IReadOnlyList<int> medicineIds,
        int companyId)
    {
        if (medicineIds.Count == 0)
        {
            return [];
        }

        return await _context.Medicines
            .Where(medicine =>
                medicine.CompanyId == companyId
                && medicineIds.Contains(medicine.Id))
            .OrderBy(medicine => medicine.Id)
            .ToListAsync();
    }

    private async System.Threading.Tasks.Task LockRepresentativeAsync(
        string representativeId,
        int companyId)
    {
        await _context.Database.ExecuteSqlInterpolatedAsync(
            $"""
            SELECT 1
            FROM "Representatives"
            WHERE "UserId" = {representativeId}
              AND "CompanyId" = {companyId}
              AND "Role" = 'Representative'
            FOR UPDATE
            """);
    }

    private async System.Threading.Tasks.Task LockClientAsync(int clientId, int companyId)
    {
        await _context.Database.ExecuteSqlInterpolatedAsync(
            $"""
            SELECT 1
            FROM "Customers"
            WHERE "Id" = {clientId}
              AND "CompanyId" = {companyId}
            FOR UPDATE
            """);
    }

    private async System.Threading.Tasks.Task LockMedicinesAsync(
        IReadOnlyList<int> medicineIds,
        int companyId)
    {
        foreach (var medicineId in medicineIds.OrderBy(id => id))
        {
            await _context.Database.ExecuteSqlInterpolatedAsync(
                $"""
                SELECT 1
                FROM "Medicines"
                WHERE "Id" = {medicineId}
                  AND "CompanyId" = {companyId}
                FOR UPDATE
                """);
        }
    }

    private async System.Threading.Tasks.Task LockTaskAsync(int taskId, int companyId)
    {
        await _context.Database.ExecuteSqlInterpolatedAsync(
            $"""
            SELECT 1
            FROM "Tasks"
            WHERE "Id" = {taskId}
              AND "CompanyId" = {companyId}
            FOR UPDATE
            """);
    }

    private void AddTaskMedicines(TaskEntity task, IReadOnlyList<int> medicineIds)
    {
        _context.TaskMedicines.AddRange(medicineIds.Select(medicineId =>
            new TaskMedicine
            {
                CompanyId = task.CompanyId,
                TaskId = task.Id,
                MedicineId = medicineId
            }));
    }

    private async System.Threading.Tasks.Task ReplaceTaskMedicinesAsync(
        TaskEntity task,
        IReadOnlyList<int> medicineIds)
    {
        var requestedMedicineIds = medicineIds.ToHashSet();
        var existingAssignments = await _context.TaskMedicines
            .Where(assignment =>
                assignment.CompanyId == task.CompanyId
                && assignment.TaskId == task.Id)
            .ToListAsync();
        var existingMedicineIds = existingAssignments
            .Select(assignment => assignment.MedicineId)
            .ToHashSet();

        _context.TaskMedicines.RemoveRange(existingAssignments.Where(assignment =>
            !requestedMedicineIds.Contains(assignment.MedicineId)));
        _context.TaskMedicines.AddRange(medicineIds
            .Where(medicineId => !existingMedicineIds.Contains(medicineId))
            .Select(medicineId => new TaskMedicine
            {
                CompanyId = task.CompanyId,
                TaskId = task.Id,
                MedicineId = medicineId
            }));
    }

    private async Task<ActionResult<CompanyAdminIdentity>> GetCompanyAdminAsync()
    {
        var userId = User.FindFirstValue("sub")
            ?? User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Unauthorized(new ApiErrorResponse(
                "UNAUTHENTICATED",
                "Authentication is required."));
        }

        var user = await _context.Users
            .AsNoTracking()
            .SingleOrDefaultAsync(candidate => candidate.Id == userId);
        if (user == null)
        {
            return Unauthorized(new ApiErrorResponse(
                "UNAUTHENTICATED",
                "Authentication is required."));
        }

        if (!user.IsActive)
        {
            return Unauthorized(new ApiErrorResponse(
                "INACTIVE_USER",
                "The authenticated user is inactive."));
        }

        if (user.Role != "CompanyAdmin")
        {
            return StatusCode(StatusCodes.Status403Forbidden,
                new ApiErrorResponse(
                    "FORBIDDEN",
                    "A CompanyAdmin account is required."));
        }

        if (!user.CompanyId.HasValue)
        {
            return StatusCode(StatusCodes.Status403Forbidden,
                new ApiErrorResponse(
                    "COMPANY_ADMIN_COMPANY_REQUIRED",
                    "The CompanyAdmin must belong to a company."));
        }

        var company = await _context.Companies
            .AsNoTracking()
            .SingleOrDefaultAsync(candidate => candidate.Id == user.CompanyId.Value);
        if (company == null || !company.IsActive)
        {
            return StatusCode(StatusCodes.Status403Forbidden,
                new ApiErrorResponse(
                    "INACTIVE_COMPANY",
                    "The CompanyAdmin company is not active."));
        }

        return new CompanyAdminIdentity(user.Id, company.Id);
    }

    private static IActionResult? ValidateTaskFields(
        string? representativeId,
        int? clientId,
        string? scheduledDate,
        IReadOnlyList<int>? medicineIds,
        out DateOnly parsedDate)
    {
        parsedDate = default;
        if (string.IsNullOrWhiteSpace(representativeId)
            || representativeId.Length > 450)
        {
            return new BadRequestObjectResult(new ApiErrorResponse(
                "INVALID_REPRESENTATIVE_ID",
                "A valid Representative ID is required."));
        }

        if (!clientId.HasValue || clientId.Value <= 0)
        {
            return new BadRequestObjectResult(new ApiErrorResponse(
                "INVALID_CLIENT_ID",
                "Client ID must be a positive integer."));
        }

        if (!DateOnly.TryParseExact(
            scheduledDate?.Trim(),
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out parsedDate))
        {
            return new BadRequestObjectResult(new ApiErrorResponse(
                "INVALID_TASK_DATE",
                "ScheduledDate must use YYYY-MM-DD."));
        }

        if (medicineIds == null)
        {
            return new BadRequestObjectResult(new ApiErrorResponse(
                "INVALID_TASK_MEDICINES",
                "MedicineIds is required; use an empty array when the task has no medicines."));
        }

        if (medicineIds.Any(medicineId => medicineId <= 0))
        {
            return new BadRequestObjectResult(new ApiErrorResponse(
                "INVALID_MEDICINE_ID",
                "Medicine IDs must be positive integers."));
        }

        if (medicineIds.Distinct().Count() != medicineIds.Count)
        {
            return new BadRequestObjectResult(new ApiErrorResponse(
                "DUPLICATE_TASK_MEDICINE",
                "A Medicine can only be listed once for a task."));
        }

        return null;
    }

    private static bool IsTaskContextFrozenException(Exception exception)
    {
        var postgresException = FindPostgresException(exception);
        return postgresException?.SqlState == PostgresErrorCodes.CheckViolation
            && postgresException.ConstraintName is
                "CK_Tasks_ContextFrozenAfterVisit"
                or "CK_TaskMedicines_ContextFrozenAfterVisit";
    }

    private static PostgresException? FindPostgresException(Exception exception)
    {
        for (Exception? current = exception; current != null; current = current.InnerException)
        {
            if (current is PostgresException postgresException)
            {
                return postgresException;
            }
        }

        return null;
    }

    private static BadRequestObjectResult InvalidTaskId() =>
        new(new ApiErrorResponse(
            "INVALID_TASK_ID",
            "Task ID must be a positive integer."));

    private static NotFoundObjectResult TaskNotFound() =>
        new(new ApiErrorResponse(
            "TASK_NOT_FOUND",
            "Task was not found."));

    private static NotFoundObjectResult RepresentativeNotFound() =>
        new(new ApiErrorResponse(
            "REPRESENTATIVE_NOT_FOUND",
            "Representative was not found."));

    private static NotFoundObjectResult ClientNotFound() =>
        new(new ApiErrorResponse(
            "CLIENT_NOT_FOUND",
            "Client was not found."));

    private static NotFoundObjectResult MedicineNotFound() =>
        new(new ApiErrorResponse(
            "MEDICINE_NOT_FOUND",
            "Medicine was not found."));

    private static ConflictObjectResult RepresentativeInactive() =>
        new(new ApiErrorResponse(
            "REPRESENTATIVE_INACTIVE",
            "An inactive Representative cannot be assigned a Task."));

    private static ConflictObjectResult ClientInactive() =>
        new(new ApiErrorResponse(
            "CLIENT_INACTIVE",
            "An inactive Client cannot be assigned to a Task."));

    private static ConflictObjectResult MedicineInactive() =>
        new(new ApiErrorResponse(
            "MEDICINE_INACTIVE",
            "An inactive Medicine cannot be assigned to a Task."));

    private static ConflictObjectResult TaskFrozenAfterVisit() =>
        new(new ApiErrorResponse(
            "TASK_FROZEN_AFTER_VISIT",
            "Task context and medicines cannot be changed after a Visit has been created."));

    private static ConflictObjectResult TaskHasVisit() =>
        new(new ApiErrorResponse(
            "TASK_HAS_VISIT",
            "A Task with a Visit cannot be cancelled."));

    private static ConflictObjectResult TaskCancelled() =>
        new(new ApiErrorResponse(
            "TASK_CANCELLED",
            "A cancelled Task cannot be changed."));

    private static ConflictObjectResult TaskUpdateConflict() =>
        new(new ApiErrorResponse(
            "TASK_STATE_CONFLICT",
            "Task state changed before the operation could be completed."));

    private IActionResult OperationFailed() =>
        StatusCode(
            StatusCodes.Status500InternalServerError,
            new ApiErrorResponse(
                "TASK_OPERATION_FAILED",
                "The Task operation could not be completed."));

    private sealed record CompanyAdminIdentity(string UserId, int CompanyId);

    private sealed record TargetRepresentative(
        Representative Profile,
        ApplicationUser User);

    private sealed record TaskRow(
        int Id,
        string RepresentativeId,
        string RepresentativeName,
        bool RepresentativeIsActive,
        int ClientId,
        string ClientName,
        string? ClientAddress,
        string? ClientPhone,
        bool ClientIsActive,
        DateOnly ScheduledDate,
        string Status,
        int? VisitId,
        string? VisitStatus,
        DateTime? VisitStartedAtUtc,
        DateTime? VisitCompletedAtUtc,
        DateTime? VisitAbandonedAtUtc,
        string CreatedByUserId,
        DateTime CreatedAtUtc,
        DateTime UpdatedAtUtc,
        DateTime? CancelledAtUtc,
        string? CancelledByUserId,
        string? CancelReason);

    private sealed record TaskMedicineRow(
        int TaskId,
        int MedicineId,
        string Name,
        string? Strength,
        string? DosageForm,
        string? Description,
        bool IsActive);
}

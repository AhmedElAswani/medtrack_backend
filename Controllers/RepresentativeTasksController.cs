using System.Data;
using System.Globalization;
using System.Security.Claims;
using MediTrack.Api.Contracts;
using MediTrack.Api.Contracts.Representative;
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
[Route("api/representative/tasks")]
[Authorize(Policy = "Representative")]
public sealed class RepresentativeTasksController : ControllerBase
{
    private readonly ApplicationDbContext _context;
    private readonly ILogger<RepresentativeTasksController> _logger;

    public RepresentativeTasksController(
        ApplicationDbContext context,
        ILogger<RepresentativeTasksController> logger)
    {
        _context = context;
        _logger = logger;
    }

    [HttpGet]
    [Microsoft.AspNetCore.Http.EndpointSummary("List representative tasks")]
    [Microsoft.AspNetCore.Http.EndpointDescription("Returns Scheduled tasks for the supplied YYYY-MM-DD date. When date is omitted, returns today's and future Scheduled tasks using the representative company's configured time zone.")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(IReadOnlyList<RepresentativeTaskListItem>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> GetTasks([FromQuery] string? date)
    {
        var representativeResult = await GetRepresentativeAsync();
        if (representativeResult.Value is Representative representative)
        {
            if (!representative.IsActive)
            {
                return Unauthorized(new ApiErrorResponse(
                    "INACTIVE_REPRESENTATIVE",
                    "The representative account is inactive."));
            }
        }
        else
        {
            return representativeResult.Result!;
        }

        var representativeEntity = representativeResult.Value!;
        DateOnly? requestedDate = null;
        if (!string.IsNullOrWhiteSpace(date))
        {
            if (!DateOnly.TryParseExact(
                     date,
                     "yyyy-MM-dd",
                     CultureInfo.InvariantCulture,
                     DateTimeStyles.None,
                     out var parsedDate))
            {
                return BadRequest(new ApiErrorResponse(
                    "INVALID_DATE",
                    "Date must use YYYY-MM-DD."));
            }

            requestedDate = parsedDate;
        }

        var company = await _context.Companies
            .AsNoTracking()
            .SingleOrDefaultAsync(candidate => candidate.Id == representativeEntity.CompanyId);
        if (company == null)
        {
            return Unauthorized(new ApiErrorResponse(
                "COMPANY_NOT_FOUND",
                "The representative company could not be found."));
        }

        TimeZoneInfo companyTimeZone;
        try
        {
            companyTimeZone = TimeZoneInfo.FindSystemTimeZoneById(company.TimeZoneId);
        }
        catch (TimeZoneNotFoundException)
        {
            return StatusCode(StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(
                    "INVALID_COMPANY_TIME_ZONE",
                    "The representative company time zone is not configured correctly."));
        }
        catch (InvalidTimeZoneException)
        {
            return StatusCode(StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(
                    "INVALID_COMPANY_TIME_ZONE",
                    "The representative company time zone is not configured correctly."));
        }

        var companyToday = DateOnly.FromDateTime(
            TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, companyTimeZone));
        var tasksQuery = _context.Tasks
            .AsNoTracking()
            .Where(task =>
                task.CompanyId == representativeEntity.CompanyId
                && task.RepresentativeId == representativeEntity.UserId
                && task.Status == "Scheduled");
        tasksQuery = requestedDate.HasValue
            ? tasksQuery.Where(task => task.ScheduledDate == requestedDate.Value)
            : tasksQuery.Where(task => task.ScheduledDate >= companyToday);

        var tasks = await tasksQuery
            .Join(
                _context.Customers.AsNoTracking(),
                task => new { task.CompanyId, task.CustomerId },
                customer => new { customer.CompanyId, CustomerId = customer.Id },
                (task, customer) => new
                {
                    task.Id,
                    task.ScheduledDate,
                    task.Status,
                    IsToday = task.ScheduledDate == companyToday,
                    Customer = new RepresentativeTaskCustomerSummary(
                        customer.Id,
                        customer.Name,
                        customer.Address,
                        customer.Phone)
                })
            .OrderBy(item => item.Id)
            .Select(item => new RepresentativeTaskListItem(
                item.Id,
                item.ScheduledDate,
                item.IsToday,
                item.Status,
                item.Customer))
            .ToListAsync();

        return Ok(tasks);
    }

    [HttpGet("{taskId:int}")]
    [Microsoft.AspNetCore.Http.EndpointSummary("Get representative task details")]
    [Microsoft.AspNetCore.Http.EndpointDescription("Returns the task, customer, and assigned medicines only when the task belongs to the authenticated representative and company. Missing or inaccessible tasks return the same TASK_NOT_FOUND 404.")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(RepresentativeTaskDetail), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetTask(int taskId)
    {
        if (taskId <= 0)
        {
            return BadRequest(new ApiErrorResponse(
                "INVALID_TASK_ID",
                "Task ID must be a positive integer."));
        }

        var representativeResult = await GetRepresentativeAsync();
        if (representativeResult.Value is Representative representative)
        {
            if (!representative.IsActive)
            {
                return Unauthorized(new ApiErrorResponse(
                    "INACTIVE_REPRESENTATIVE",
                    "The representative account is inactive."));
            }
        }
        else
        {
            return representativeResult.Result!;
        }

        var representativeEntity = representativeResult.Value!;

        var task = await _context.Tasks
            .AsNoTracking()
            .Where(candidate =>
                candidate.Id == taskId
                && candidate.CompanyId == representativeEntity.CompanyId
                && candidate.RepresentativeId == representativeEntity.UserId)
            .Join(
                _context.Customers.AsNoTracking(),
                candidate => new { candidate.CompanyId, candidate.CustomerId },
                customer => new { customer.CompanyId, CustomerId = customer.Id },
                (candidate, customer) => new
                {
                    candidate.Id,
                    candidate.ScheduledDate,
                    candidate.Status,
                    candidate.CreatedAtUtc,
                    candidate.UpdatedAtUtc,
                    Customer = customer
                })
            .SingleOrDefaultAsync();

        if (task == null)
        {
            return NotFound(new ApiErrorResponse(
                "TASK_NOT_FOUND",
                "Task was not found."));
        }

        var medicines = await _context.TaskMedicines
            .AsNoTracking()
            .Where(taskMedicine =>
                taskMedicine.CompanyId == representativeEntity.CompanyId
                && taskMedicine.TaskId == task.Id)
            .Join(
                _context.Medicines.AsNoTracking(),
                taskMedicine => new
                {
                    taskMedicine.CompanyId,
                    taskMedicine.MedicineId
                },
                medicine => new
                {
                    medicine.CompanyId,
                    MedicineId = medicine.Id
                },
                (taskMedicine, medicine) => new { Medicine = medicine })
            .OrderBy(item => item.Medicine.Id)
            .Select(item => new RepresentativeTaskMedicine(
                item.Medicine.Id,
                item.Medicine.Name,
                item.Medicine.Strength,
                item.Medicine.DosageForm,
                item.Medicine.Description))
            .ToListAsync();

        var detail = new RepresentativeTaskDetail(
            task.Id,
            task.ScheduledDate,
            task.Status,
            new RepresentativeTaskCustomerDetail(
                task.Customer.Id,
                task.Customer.Name,
                task.Customer.Address,
                task.Customer.Phone,
                task.Customer.Latitude,
                task.Customer.Longitude),
            medicines,
            task.CreatedAtUtc,
            task.UpdatedAtUtc);

        return Ok(detail);
    }

    [HttpGet("~/api/representative/visits/active")]
    [Microsoft.AspNetCore.Http.EndpointSummary("Get the representative's active visit")]
    [Microsoft.AspNetCore.Http.EndpointDescription("Returns the authenticated representative's InProgress visit with visit-time location and medicine snapshots, or JSON null when no active visit exists.")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(ActiveVisitResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetActiveVisit()
    {
        var representativeResult = await GetRepresentativeAsync();
        if (representativeResult.Value is Representative representative)
        {
            if (!representative.IsActive)
            {
                return Unauthorized(new ApiErrorResponse(
                    "INACTIVE_REPRESENTATIVE",
                    "The representative account is inactive."));
            }
        }
        else
        {
            return representativeResult.Result!;
        }

        var representativeEntity = representativeResult.Value!;
        var visit = await (
            from candidate in _context.Visits.AsNoTracking()
            join task in _context.Tasks.AsNoTracking()
                on new { candidate.CompanyId, TaskId = candidate.TaskId }
                equals new { task.CompanyId, TaskId = task.Id }
            join customer in _context.Customers.AsNoTracking()
                on new { candidate.CompanyId, CustomerId = candidate.CustomerId }
                equals new { customer.CompanyId, CustomerId = customer.Id }
            where candidate.CompanyId == representativeEntity.CompanyId
                && candidate.RepresentativeId == representativeEntity.UserId
                && candidate.Status == "InProgress"
            select new
            {
                VisitId = candidate.Id,
                candidate.TaskId,
                candidate.Status,
                candidate.StartedAtUtc,
                task.ScheduledDate,
                candidate.CheckInLatitude,
                candidate.CheckInLongitude,
                candidate.CheckInAccuracyMeters,
                Customer = new ActiveVisitCustomer(
                    customer.Id,
                    customer.Name,
                    customer.Address,
                    customer.Phone,
                    candidate.CustomerLatitude,
                    candidate.CustomerLongitude)
            })
            .SingleOrDefaultAsync();

        if (visit == null)
        {
            return new JsonResult(null)
            {
                StatusCode = StatusCodes.Status200OK
            };
        }

        var medicines = await _context.VisitMedicines
            .AsNoTracking()
            .Where(medicine =>
                medicine.CompanyId == representativeEntity.CompanyId
                && medicine.VisitId == visit.VisitId)
            .OrderBy(medicine => medicine.MedicineId)
            .Select(medicine => new ActiveVisitMedicine(
                medicine.MedicineId,
                medicine.MedicineName,
                medicine.Strength,
                medicine.DosageForm,
                medicine.Description))
            .ToListAsync();

        return Ok(new ActiveVisitResponse(
            visit.VisitId,
            visit.TaskId,
            visit.Status,
            visit.StartedAtUtc,
            visit.ScheduledDate,
            visit.CheckInLatitude,
            visit.CheckInLongitude,
            visit.CheckInAccuracyMeters,
            visit.Customer,
            medicines));
    }

    [HttpPost("~/api/representative/visits/{visitId:int}/abandon")]
    [Microsoft.AspNetCore.Http.EndpointSummary("Abandon a representative visit")]
    [Microsoft.AspNetCore.Http.EndpointDescription("Abandons an InProgress visit owned by the authenticated representative and requires an abandonment reason.")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(AbandonVisitResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> AbandonVisit(
        int visitId,
        [FromBody] AbandonVisitRequest? request)
    {
        if (visitId <= 0)
        {
            return BadRequest(new ApiErrorResponse(
                "INVALID_VISIT_ID",
                "Visit ID must be a positive integer."));
        }

        var reason = request?.Reason?.Trim();
        if (string.IsNullOrWhiteSpace(reason) || reason.Length > 500)
        {
            return BadRequest(new ApiErrorResponse(
                "INVALID_ABANDON_REASON",
                "A non-empty abandonment reason of at most 500 characters is required."));
        }

        var representativeResult = await GetRepresentativeAsync();
        if (representativeResult.Value is not Representative representative)
        {
            return representativeResult.Result!;
        }

        if (!representative.IsActive)
        {
            return Unauthorized(new ApiErrorResponse(
                "INACTIVE_REPRESENTATIVE",
                "The representative account is inactive."));
        }

        var visit = await _context.Visits.SingleOrDefaultAsync(candidate =>
            candidate.Id == visitId
            && candidate.CompanyId == representative.CompanyId
            && candidate.RepresentativeId == representative.UserId);

        if (visit == null)
        {
            return NotFound(new ApiErrorResponse(
                "VISIT_NOT_FOUND",
                "Visit was not found."));
        }

        if (visit.Status != "InProgress")
        {
            return VisitCannotBeAbandoned();
        }

        var abandonedAtUtc = DateTime.UtcNow;
        visit.Status = "Abandoned";
        visit.AbandonedAtUtc = abandonedAtUtc;
        visit.AbandonedByUserId = representative.UserId;
        visit.AbandonReason = reason;

        try
        {
            await _context.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            return Conflict(new ApiErrorResponse(
                "VISIT_STATE_CONFLICT",
                "Visit state changed before it could be abandoned."));
        }

        return Ok(new AbandonVisitResponse(
            visit.Id,
            visit.Status,
            abandonedAtUtc,
            reason));
    }

    private static ConflictObjectResult VisitCannotBeAbandoned() =>
        new(new ApiErrorResponse(
            "VISIT_NOT_IN_PROGRESS",
            "Only an InProgress visit can be abandoned."));

    [HttpPost("~/api/representative/visits/{visitId:int}/reports")]
    [Microsoft.AspNetCore.Http.EndpointSummary("Submit a representative visit report")]
    [Microsoft.AspNetCore.Http.EndpointDescription("Submits an immutable report version for an owned visit. Requires an Idempotency-Key header.")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(SubmitVisitReportResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> SubmitVisitReport(
        int visitId,
        [FromBody] SubmitVisitReportRequest? request,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey)
    {
        if (visitId <= 0)
        {
            return BadRequest(new ApiErrorResponse(
                "INVALID_VISIT_ID",
                "Visit ID must be a positive integer."));
        }

        var normalizedKey = idempotencyKey?.Trim();
        if (string.IsNullOrWhiteSpace(normalizedKey) || normalizedKey.Length > 100)
        {
            return BadRequest(new ApiErrorResponse(
                "INVALID_IDEMPOTENCY_KEY",
                "A non-empty Idempotency-Key of at most 100 characters is required."));
        }

        var summary = request?.Summary?.Trim();
        if (string.IsNullOrWhiteSpace(summary) || summary.Length > 2000)
        {
            return BadRequest(new ApiErrorResponse(
                "INVALID_REPORT_SUMMARY",
                "A non-empty summary of at most 2000 characters is required."));
        }

        var notes = NormalizeOptionalReportText(request?.Notes);
        if (notes?.Length > 4000)
        {
            return BadRequest(new ApiErrorResponse(
                "INVALID_REPORT_NOTES",
                "Notes must be at most 4000 characters."));
        }

        var nextStep = NormalizeOptionalReportText(request?.NextStep);
        if (nextStep?.Length > 1000)
        {
            return BadRequest(new ApiErrorResponse(
                "INVALID_REPORT_NEXT_STEP",
                "NextStep must be at most 1000 characters."));
        }

        var representativeResult = await GetRepresentativeAsync();
        if (representativeResult.Value is not Representative representative)
        {
            return representativeResult.Result!;
        }

        if (!representative.IsActive)
        {
            return Unauthorized(new ApiErrorResponse(
                "INACTIVE_REPRESENTATIVE",
                "The representative account is inactive."));
        }

        await using var transaction = await _context.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted);
        try
        {
            var existingKey = await FindIdempotencyKeyAsync(
                representative.UserId,
                normalizedKey);
            var nowUtc = DateTime.UtcNow;

            if (existingKey != null && existingKey.ExpiresAtUtc > nowUtc)
            {
                var replay = await CreateVisitReportReplayResultAsync(
                    existingKey,
                    visitId,
                    representative,
                    summary,
                    notes,
                    nextStep);
                await transaction.CommitAsync();
                return replay;
            }

            await _context.Database.ExecuteSqlInterpolatedAsync(
                $"""
                SELECT 1
                FROM "Visits"
                WHERE "Id" = {visitId}
                  AND "CompanyId" = {representative.CompanyId}
                  AND "RepresentativeId" = {representative.UserId}
                FOR UPDATE
                """);

            existingKey = await FindIdempotencyKeyAsync(
                representative.UserId,
                normalizedKey);
            nowUtc = DateTime.UtcNow;
            if (existingKey != null && existingKey.ExpiresAtUtc > nowUtc)
            {
                var replay = await CreateVisitReportReplayResultAsync(
                    existingKey,
                    visitId,
                    representative,
                    summary,
                    notes,
                    nextStep);
                await transaction.CommitAsync();
                return replay;
            }

            var visit = await _context.Visits.SingleOrDefaultAsync(candidate =>
                candidate.Id == visitId
                && candidate.CompanyId == representative.CompanyId
                && candidate.RepresentativeId == representative.UserId);
            if (visit == null)
            {
                return NotFound(new ApiErrorResponse(
                    "VISIT_NOT_FOUND",
                    "Visit was not found."));
            }

            var latestReport = await _context.VisitReports
                .AsNoTracking()
                .Where(candidate =>
                    candidate.CompanyId == representative.CompanyId
                    && candidate.VisitId == visit.Id)
                .OrderByDescending(candidate => candidate.VersionNumber)
                .FirstOrDefaultAsync();

            int versionNumber;
            if (latestReport?.Status == "Approved")
            {
                return Conflict(new ApiErrorResponse(
                    "REPORT_APPROVED_FINAL",
                    "An approved report is final and cannot be revised."));
            }

            if (visit.Status == "Abandoned")
            {
                return Conflict(new ApiErrorResponse(
                    "VISIT_ABANDONED",
                    "An abandoned visit cannot receive a report."));
            }

            if (visit.Status == "InProgress" && latestReport == null)
            {
                versionNumber = 1;
                visit.Status = "Completed";
                visit.CompletedAtUtc = nowUtc;
            }
            else if (visit.Status == "Completed" && latestReport?.Status == "RevisionRequested")
            {
                if (latestReport.VersionNumber == int.MaxValue)
                {
                    return Conflict(new ApiErrorResponse(
                        "REPORT_VERSION_LIMIT",
                        "No further report versions can be created."));
                }

                versionNumber = latestReport.VersionNumber + 1;
            }
            else if (latestReport?.Status == "PendingReview")
            {
                return Conflict(new ApiErrorResponse(
                    "REPORT_PENDING_REVIEW",
                    "A report is already pending review for this visit."));
            }
            else
            {
                return Conflict(new ApiErrorResponse(
                    "REPORT_NOT_ACCEPTED",
                    "A report can only be submitted for an InProgress visit or a visit whose latest report was revision-requested."));
            }

            if (existingKey != null)
            {
                _context.IdempotencyKeys.Remove(existingKey);
            }

            var report = new VisitReport
            {
                CompanyId = visit.CompanyId,
                VisitId = visit.Id,
                VersionNumber = versionNumber,
                Summary = summary,
                Notes = notes,
                NextStep = nextStep,
                SubmittedByUserId = representative.UserId,
                SubmittedAtUtc = nowUtc,
                Status = "PendingReview"
            };
            _context.VisitReports.Add(report);

            await _context.SaveChangesAsync();
            await CompanyAdminNotificationWriter.AddTaskNotificationAsync(
                _context,
                representative.CompanyId,
                "Visit report submitted",
                $"Visit report {report.Id} was submitted for review.");

            _context.IdempotencyKeys.Add(new IdempotencyKey
            {
                UserId = representative.UserId,
                Operation = "ReportSubmit",
                IdempotencyKeyValue = normalizedKey,
                ResultEntityId = report.Id,
                CreatedAtUtc = nowUtc,
                ExpiresAtUtc = nowUtc.AddDays(7)
            });

            await _context.SaveChangesAsync();
            await transaction.CommitAsync();

            return StatusCode(
                StatusCodes.Status201Created,
                ToSubmitVisitReportResponse(report));
        }
        catch (DbUpdateConcurrencyException)
        {
            await transaction.RollbackAsync();
            _context.ChangeTracker.Clear();
            return Conflict(new ApiErrorResponse(
                "REPORT_STATE_CONFLICT",
                "Visit or report state changed before submission could be completed."));
        }
        catch (DbUpdateException exception)
        {
            await transaction.RollbackAsync();
            var postgresException = FindPostgresException(exception);
            _context.ChangeTracker.Clear();

            if (postgresException?.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                var concurrentKey = await FindIdempotencyKeyAsync(
                    representative.UserId,
                    normalizedKey);
                if (concurrentKey != null && concurrentKey.ExpiresAtUtc > DateTime.UtcNow)
                {
                    return await CreateVisitReportReplayResultAsync(
                        concurrentKey,
                        visitId,
                        representative,
                        summary,
                        notes,
                        nextStep);
                }

                if (postgresException.ConstraintName
                    == "IX_VisitReports_CompanyId_VisitId_VersionNumber")
                {
                    return Conflict(new ApiErrorResponse(
                        "REPORT_VERSION_CONFLICT",
                        "A report version was concurrently created for this visit."));
                }

                if (postgresException.ConstraintName
                    == "IX_VisitReports_CompanyId_VisitId_PendingReview")
                {
                    return Conflict(new ApiErrorResponse(
                        "REPORT_PENDING_REVIEW",
                        "A report is already pending review for this visit."));
                }

                if (postgresException.ConstraintName
                    == "IX_VisitReports_CompanyId_VisitId_Approved")
                {
                    return Conflict(new ApiErrorResponse(
                        "REPORT_APPROVED_FINAL",
                        "An approved report is final and cannot be revised."));
                }

                if (postgresException.ConstraintName
                    == "IX_IdempotencyKeys_UserId_Operation_IdempotencyKey")
                {
                    return Conflict(new ApiErrorResponse(
                        "IDEMPOTENCY_CONFLICT",
                        "The Idempotency-Key was concurrently used by another request."));
                }
            }

            _logger.LogError(
                exception,
                "Failed to submit a report for visit {VisitId}.",
                visitId);
            return StatusCode(StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(
                    "VISIT_REPORT_SUBMISSION_FAILED",
                    "The visit report could not be submitted."));
        }
    }

    private async Task<IdempotencyKey?> FindIdempotencyKeyAsync(
        string userId,
        string idempotencyKey) =>
        await _context.IdempotencyKeys
            .AsNoTracking()
            .SingleOrDefaultAsync(candidate =>
                candidate.UserId == userId
                && candidate.Operation == "ReportSubmit"
                && candidate.IdempotencyKeyValue == idempotencyKey);

    private async Task<IActionResult> CreateVisitReportReplayResultAsync(
        IdempotencyKey idempotencyKey,
        int visitId,
        Representative representative,
        string summary,
        string? notes,
        string? nextStep)
    {
        if (!idempotencyKey.ResultEntityId.HasValue)
        {
            _logger.LogError(
                "ReportSubmit idempotency key {IdempotencyKeyId} has no result entity.",
                idempotencyKey.Id);
            return StatusCode(StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(
                    "IDEMPOTENCY_RESULT_INVALID",
                    "The prior report result could not be loaded."));
        }

        var report = await _context.VisitReports
            .AsNoTracking()
            .SingleOrDefaultAsync(candidate =>
                candidate.Id == idempotencyKey.ResultEntityId.Value
                && candidate.CompanyId == representative.CompanyId
                && candidate.SubmittedByUserId == representative.UserId);

        if (report == null)
        {
            _logger.LogError(
                "ReportSubmit idempotency key {IdempotencyKeyId} references a missing report.",
                idempotencyKey.Id);
            return StatusCode(StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(
                    "IDEMPOTENCY_RESULT_INVALID",
                    "The prior report result could not be loaded."));
        }

        if (report.VisitId != visitId
            || !string.Equals(report.Summary, summary, StringComparison.Ordinal)
            || !string.Equals(report.Notes, notes, StringComparison.Ordinal)
            || !string.Equals(report.NextStep, nextStep, StringComparison.Ordinal))
        {
            return Conflict(new ApiErrorResponse(
                "IDEMPOTENCY_KEY_REUSED",
                "The Idempotency-Key was already used with a different request."));
        }

        return StatusCode(
            StatusCodes.Status201Created,
            ToSubmitVisitReportResponse(report));
    }

    private static SubmitVisitReportResponse ToSubmitVisitReportResponse(
        VisitReport report) =>
        new(
            report.Id,
            report.VisitId,
            report.VersionNumber,
            report.Summary,
            report.Notes,
            report.NextStep,
            "PendingReview",
            report.SubmittedAtUtc);

    private static string? NormalizeOptionalReportText(string? value)
    {
        var normalized = value?.Trim();
        return string.IsNullOrWhiteSpace(normalized) ? null : normalized;
    }

    [HttpPost("{taskId:int}/visits/start")]
    [Microsoft.AspNetCore.Http.EndpointSummary("Start a representative task visit")]
    [Microsoft.AspNetCore.Http.EndpointDescription("Starts a visit for an eligible task owned by the authenticated representative. Requires an Idempotency-Key header and check-in GPS coordinates with accuracy no worse than 100 meters.")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(StartVisitResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> StartVisit(
        int taskId,
        [FromBody] StartVisitRequest request,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey)
    {
        if (taskId <= 0)
        {
            return BadRequest(new ApiErrorResponse(
                "INVALID_TASK_ID",
                "Task ID must be a positive integer."));
        }

        var normalizedKey = idempotencyKey?.Trim();
        if (string.IsNullOrWhiteSpace(normalizedKey) || normalizedKey.Length > 100)
        {
            return BadRequest(new ApiErrorResponse(
                "INVALID_IDEMPOTENCY_KEY",
                "A non-empty Idempotency-Key of at most 100 characters is required."));
        }

        if (!request.Latitude.HasValue
            || !request.Longitude.HasValue
            || !request.AccuracyMeters.HasValue)
        {
            return BadRequest(new ApiErrorResponse(
                "INVALID_CHECK_IN_LOCATION",
                "Latitude, longitude, and accuracy in meters are required."));
        }

        var latitude = request.Latitude.Value;
        var longitude = request.Longitude.Value;
        var accuracyMeters = request.AccuracyMeters.Value;

        if (latitude < -90m || latitude > 90m || longitude < -180m || longitude > 180m)
        {
            return BadRequest(new ApiErrorResponse(
                "INVALID_CHECK_IN_LOCATION",
                "Latitude or longitude is outside its valid range."));
        }

        if (accuracyMeters <= 0m)
        {
            return BadRequest(new ApiErrorResponse(
                "INVALID_CHECK_IN_LOCATION",
                "Accuracy must be greater than zero."));
        }

        if (accuracyMeters > 100m)
        {
            return UnprocessableEntity(new ApiErrorResponse(
                "GPS_ACCURACY_EXCEEDED",
                "GPS accuracy must be 100 meters or better."));
        }

        latitude = decimal.Round(latitude, 6, MidpointRounding.AwayFromZero);
        longitude = decimal.Round(longitude, 6, MidpointRounding.AwayFromZero);
        accuracyMeters = decimal.Round(accuracyMeters, 2, MidpointRounding.AwayFromZero);

        if (accuracyMeters <= 0m)
        {
            return BadRequest(new ApiErrorResponse(
                "INVALID_CHECK_IN_LOCATION",
                "Accuracy must be greater than zero."));
        }

        var representativeResult = await GetRepresentativeAsync();
        if (representativeResult.Value is not Representative representative)
        {
            return representativeResult.Result!;
        }

        if (!representative.IsActive)
        {
            return Unauthorized(new ApiErrorResponse(
                "INACTIVE_REPRESENTATIVE",
                "The representative account is inactive."));
        }

        await using var transaction = await _context.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted);
        try
        {
            // Take the shared Representative lock before the Task lock so deactivation and visit start serialize consistently.
            await _context.Database.ExecuteSqlInterpolatedAsync(
                $"""
                SELECT 1
                FROM "Representatives"
                WHERE "UserId" = {representative.UserId}
                  AND "CompanyId" = {representative.CompanyId}
                  AND "Role" = 'Representative'
                FOR UPDATE
                """);

            var lockedRepresentative = await _context.Representatives
                .AsNoTracking()
                .SingleOrDefaultAsync(candidate =>
                    candidate.UserId == representative.UserId
                    && candidate.CompanyId == representative.CompanyId
                    && candidate.Role == "Representative");
            if (lockedRepresentative == null)
            {
                return NotFound(new ApiErrorResponse(
                    "REPRESENTATIVE_NOT_FOUND",
                    "Representative profile was not found."));
            }

            if (!lockedRepresentative.IsActive)
            {
                return Unauthorized(new ApiErrorResponse(
                    "INACTIVE_REPRESENTATIVE",
                    "The representative account is inactive."));
            }

            var existingKey = await _context.IdempotencyKeys
                .AsNoTracking()
                .SingleOrDefaultAsync(candidate =>
                    candidate.UserId == representative.UserId
                    && candidate.Operation == "VisitStart"
                    && candidate.IdempotencyKeyValue == normalizedKey);

            var nowUtc = DateTime.UtcNow;
            if (existingKey != null && existingKey.ExpiresAtUtc > nowUtc)
            {
                var replay = await CreateVisitReplayResultAsync(
                    existingKey,
                    taskId,
                    representative,
                    latitude,
                    longitude,
                    accuracyMeters);
                await transaction.CommitAsync();
                return replay;
            }

            // Serialize start with task-medicine mutations, which lock this parent task in their database trigger.
            await _context.Database.ExecuteSqlInterpolatedAsync(
                $"""
                SELECT 1
                FROM "Tasks"
                WHERE "Id" = {taskId}
                  AND "CompanyId" = {representative.CompanyId}
                  AND "RepresentativeId" = {representative.UserId}
                FOR UPDATE
                """);

            existingKey = await _context.IdempotencyKeys
                .AsNoTracking()
                .SingleOrDefaultAsync(candidate =>
                    candidate.UserId == representative.UserId
                    && candidate.Operation == "VisitStart"
                    && candidate.IdempotencyKeyValue == normalizedKey);
            nowUtc = DateTime.UtcNow;
            if (existingKey != null && existingKey.ExpiresAtUtc > nowUtc)
            {
                var replay = await CreateVisitReplayResultAsync(
                    existingKey,
                    taskId,
                    representative,
                    latitude,
                    longitude,
                    accuracyMeters);
                await transaction.CommitAsync();
                return replay;
            }

            var task = await _context.Tasks
                .AsNoTracking()
                .SingleOrDefaultAsync(candidate =>
                    candidate.Id == taskId
                    && candidate.CompanyId == representative.CompanyId
                    && candidate.RepresentativeId == representative.UserId);

            if (task == null)
            {
                return NotFound(new ApiErrorResponse(
                    "TASK_NOT_FOUND",
                    "Task was not found."));
            }

            if (await _context.Visits.AnyAsync(candidate =>
                    candidate.CompanyId == task.CompanyId
                    && candidate.TaskId == task.Id))
            {
                return TaskVisitAlreadyExists();
            }

            if (task.Status != "Scheduled")
            {
                return Conflict(new ApiErrorResponse(
                    "TASK_NOT_ELIGIBLE",
                    "Only a Scheduled task can be started."));
            }

            var company = await _context.Companies
                .AsNoTracking()
                .SingleOrDefaultAsync(candidate => candidate.Id == task.CompanyId);

            if (company == null)
            {
                return NotFound(new ApiErrorResponse(
                    "TASK_NOT_FOUND",
                    "Task was not found."));
            }

            TimeZoneInfo companyTimeZone;
            try
            {
                companyTimeZone = TimeZoneInfo.FindSystemTimeZoneById(company.TimeZoneId);
            }
            catch (TimeZoneNotFoundException exception)
            {
                _logger.LogError(exception, "Company {CompanyId} has an invalid time zone.", company.Id);
                return StatusCode(StatusCodes.Status500InternalServerError,
                    new ApiErrorResponse(
                        "INVALID_COMPANY_TIME_ZONE",
                        "The company time zone is not configured correctly."));
            }
            catch (InvalidTimeZoneException exception)
            {
                _logger.LogError(exception, "Company {CompanyId} has an invalid time zone.", company.Id);
                return StatusCode(StatusCodes.Status500InternalServerError,
                    new ApiErrorResponse(
                        "INVALID_COMPANY_TIME_ZONE",
                        "The company time zone is not configured correctly."));
            }

            nowUtc = DateTime.UtcNow;
            var companyLocalDate = DateOnly.FromDateTime(
                TimeZoneInfo.ConvertTimeFromUtc(nowUtc, companyTimeZone));
            if (task.ScheduledDate != companyLocalDate)
            {
                return Conflict(new ApiErrorResponse(
                    "TASK_NOT_ELIGIBLE",
                    "The task can only be started on its scheduled date in the company time zone."));
            }

            // Keep the existing Representative-then-Task lock order, then serialize against Client deactivation.
            await _context.Database.ExecuteSqlInterpolatedAsync(
                $"""
                SELECT 1
                FROM "Customers"
                WHERE "Id" = {task.CustomerId}
                  AND "CompanyId" = {task.CompanyId}
                FOR UPDATE
                """);

            var customer = await _context.Customers
                .AsNoTracking()
                .SingleOrDefaultAsync(candidate =>
                    candidate.Id == task.CustomerId
                    && candidate.CompanyId == task.CompanyId);

            if (customer == null)
            {
                return NotFound(new ApiErrorResponse(
                    "TASK_NOT_FOUND",
                    "Task was not found."));
            }

            if (!customer.IsActive)
            {
                return Conflict(new ApiErrorResponse(
                    "CLIENT_INACTIVE",
                    "A visit cannot be started for an inactive Client."));
            }

            // This pre-check improves the conflict response; the filtered unique index is the concurrency-safe enforcement.
            if (await _context.Visits.AnyAsync(candidate =>
                    candidate.RepresentativeId == representative.UserId
                    && candidate.Status == "InProgress"))
            {
                return Conflict(new ApiErrorResponse(
                    "ACTIVE_VISIT_EXISTS",
                    "The representative already has an active visit."));
            }

            var distanceMeters = CalculateDistanceMeters(
                latitude,
                longitude,
                customer.Latitude,
                customer.Longitude);

            // Validate against the stored customer coordinates; no client-provided distance is accepted.
            if (distanceMeters > 100d)
            {
                return UnprocessableEntity(new ApiErrorResponse(
                    "CUSTOMER_DISTANCE_EXCEEDED",
                    "The check-in location must be within 100 meters of the customer."));
            }

            var medicines = await (
                from assignment in _context.TaskMedicines.AsNoTracking()
                join medicine in _context.Medicines.AsNoTracking()
                    on new { assignment.CompanyId, assignment.MedicineId }
                    equals new { medicine.CompanyId, MedicineId = medicine.Id }
                where assignment.CompanyId == task.CompanyId
                    && assignment.TaskId == task.Id
                orderby medicine.Id
                select medicine)
                .ToListAsync();

            if (existingKey != null)
            {
                _context.IdempotencyKeys.Remove(existingKey);
                await _context.SaveChangesAsync();
            }

            // Copy the saved customer coordinates and check-in measurements into the visit-time record.
            var visit = new Visit
            {
                CompanyId = task.CompanyId,
                TaskId = task.Id,
                RepresentativeId = representative.UserId,
                CustomerId = customer.Id,
                CustomerLatitude = customer.Latitude,
                CustomerLongitude = customer.Longitude,
                StartedAtUtc = nowUtc,
                CheckInLatitude = latitude,
                CheckInLongitude = longitude,
                CheckInAccuracyMeters = accuracyMeters,
                Status = "InProgress"
            };

            _context.Visits.Add(visit);
            await _context.SaveChangesAsync();

            // Visit medicines retain the values seen at check-in even if medicine master data changes later.
            _context.VisitMedicines.AddRange(medicines.Select(medicine => new VisitMedicine
            {
                CompanyId = task.CompanyId,
                VisitId = visit.Id,
                MedicineId = medicine.Id,
                MedicineName = medicine.Name,
                Strength = medicine.Strength,
                DosageForm = medicine.DosageForm,
                Description = medicine.Description
            }));

            _context.IdempotencyKeys.Add(new IdempotencyKey
            {
                UserId = representative.UserId,
                Operation = "VisitStart",
                IdempotencyKeyValue = normalizedKey,
                ResultEntityId = visit.Id,
                CreatedAtUtc = nowUtc,
                ExpiresAtUtc = nowUtc.AddDays(7)
            });

            await _context.SaveChangesAsync();
            await transaction.CommitAsync();

            return StatusCode(
                StatusCodes.Status201Created,
                ToStartVisitResponse(visit));
        }
        catch (DbUpdateException exception)
        {
            await transaction.RollbackAsync();
            var postgresException = FindPostgresException(exception);
            _context.ChangeTracker.Clear();

            if (postgresException?.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                var concurrentKey = await _context.IdempotencyKeys
                    .AsNoTracking()
                    .SingleOrDefaultAsync(candidate =>
                        candidate.UserId == representative.UserId
                        && candidate.Operation == "VisitStart"
                        && candidate.IdempotencyKeyValue == normalizedKey);

                if (concurrentKey != null && concurrentKey.ExpiresAtUtc > DateTime.UtcNow)
                {
                    return await CreateVisitReplayResultAsync(
                        concurrentKey,
                        taskId,
                        representative,
                        latitude,
                        longitude,
                        accuracyMeters);
                }

                if (postgresException.ConstraintName == "IX_Visits_CompanyId_TaskId")
                {
                    return TaskVisitAlreadyExists();
                }

                if (postgresException.ConstraintName == "IX_Visits_RepresentativeId_InProgress")
                {
                    return Conflict(new ApiErrorResponse(
                        "ACTIVE_VISIT_EXISTS",
                        "The representative already has an active visit."));
                }

                if (postgresException.ConstraintName == "IX_IdempotencyKeys_UserId_Operation_IdempotencyKey")
                {
                    return Conflict(new ApiErrorResponse(
                        "IDEMPOTENCY_CONFLICT",
                        "The Idempotency-Key was concurrently used by another request."));
                }
            }

            _logger.LogError(exception, "Failed to start a visit for task {TaskId}.", taskId);
            return StatusCode(StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(
                    "VISIT_START_FAILED",
                    "The visit could not be started."));
        }
    }

    private static ConflictObjectResult TaskVisitAlreadyExists() =>
        new(new ApiErrorResponse(
            "TASK_VISIT_ALREADY_EXISTS",
            "A visit has already been created for this task."));

    private async Task<IActionResult> CreateVisitReplayResultAsync(
        IdempotencyKey idempotencyKey,
        int taskId,
        Representative representative,
        decimal latitude,
        decimal longitude,
        decimal accuracyMeters)
    {
        if (!idempotencyKey.ResultEntityId.HasValue)
        {
            _logger.LogError(
                "VisitStart idempotency key {IdempotencyKeyId} has no result entity.",
                idempotencyKey.Id);
            return StatusCode(StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(
                    "IDEMPOTENCY_RESULT_INVALID",
                    "The prior visit result could not be loaded."));
        }

        var visit = await _context.Visits
            .AsNoTracking()
            .SingleOrDefaultAsync(candidate =>
                candidate.Id == idempotencyKey.ResultEntityId.Value
                && candidate.CompanyId == representative.CompanyId
                && candidate.RepresentativeId == representative.UserId);

        if (visit == null)
        {
            _logger.LogError(
                "VisitStart idempotency key {IdempotencyKeyId} references a missing visit.",
                idempotencyKey.Id);
            return StatusCode(StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(
                    "IDEMPOTENCY_RESULT_INVALID",
                    "The prior visit result could not be loaded."));
        }

        if (visit.TaskId != taskId
            || visit.CheckInLatitude != latitude
            || visit.CheckInLongitude != longitude
            || visit.CheckInAccuracyMeters != accuracyMeters)
        {
            return Conflict(new ApiErrorResponse(
                "IDEMPOTENCY_KEY_REUSED",
                "The Idempotency-Key was already used with a different request."));
        }

        return StatusCode(
            StatusCodes.Status201Created,
            ToStartVisitResponse(visit));
    }

    private static StartVisitResponse ToStartVisitResponse(Visit visit) =>
        new(
            visit.Id,
            visit.TaskId,
            "InProgress",
            visit.StartedAtUtc,
            visit.CheckInLatitude,
            visit.CheckInLongitude,
            visit.CheckInAccuracyMeters);

    private static double CalculateDistanceMeters(
        decimal latitude,
        decimal longitude,
        decimal customerLatitude,
        decimal customerLongitude)
    {
        const double earthRadiusMeters = 6_371_000d;
        var latitudeRadians = (double)latitude * Math.PI / 180d;
        var customerLatitudeRadians = (double)customerLatitude * Math.PI / 180d;
        var latitudeDelta = customerLatitudeRadians - latitudeRadians;
        var longitudeDelta = ((double)customerLongitude - (double)longitude) * Math.PI / 180d;
        var haversine = Math.Pow(Math.Sin(latitudeDelta / 2d), 2d)
            + Math.Cos(latitudeRadians)
            * Math.Cos(customerLatitudeRadians)
            * Math.Pow(Math.Sin(longitudeDelta / 2d), 2d);
        var boundedHaversine = Math.Clamp(haversine, 0d, 1d);

        return 2d * earthRadiusMeters
            * Math.Atan2(Math.Sqrt(boundedHaversine), Math.Sqrt(1d - boundedHaversine));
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

    private async Task<ActionResult<Representative>> GetRepresentativeAsync()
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

        if (user.Role != "Representative")
        {
            return StatusCode(StatusCodes.Status403Forbidden,
                new ApiErrorResponse(
                    "FORBIDDEN",
                    "A representative account is required."));
        }

        var company = await _context.Companies
            .AsNoTracking()
            .SingleOrDefaultAsync(candidate => candidate.Id == user.CompanyId);
        if (company == null || !company.IsActive)
        {
            return StatusCode(StatusCodes.Status403Forbidden,
                new ApiErrorResponse(
                    "INACTIVE_COMPANY",
                    "The Representative company is not active."));
        }

        var representative = await _context.Representatives
            .AsNoTracking()
            .SingleOrDefaultAsync(candidate =>
                candidate.UserId == userId
                && candidate.CompanyId == user.CompanyId
                && candidate.Role == "Representative");

        if (representative == null)
        {
            return NotFound(new ApiErrorResponse(
                "REPRESENTATIVE_NOT_FOUND",
                "Representative profile was not found."));
        }

        return representative;
    }
}

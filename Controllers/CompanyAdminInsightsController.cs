using System.Security.Claims;
using MediTrack.Api.Contracts;
using MediTrack.Api.Data;
using MediTrack.Api.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TaskEntity = MediTrack.Api.Models.Task;

namespace MediTrack.Api.Controllers;

[ApiController]
[Route("api/company-admin")]
[Authorize(Policy = "CompanyAdmin")]
public sealed class CompanyAdminInsightsController : ControllerBase
{
    private const int DefaultPageSize = 20;
    private const int MaximumPageSize = 100;
    private readonly ApplicationDbContext _context;

    public CompanyAdminInsightsController(ApplicationDbContext context)
    {
        _context = context;
    }

    [HttpGet("dashboard")]
    [Produces("application/json")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> GetDashboard(
        [FromQuery] DateTime? startDate = null,
        [FromQuery] DateTime? endDate = null)
    {
        var scopeResult = await GetCompanyAdminScopeAsync();
        if (scopeResult.Value is not CompanyAdminScope scope)
        {
            return scopeResult.Result!;
        }

        if (!TryGetDateRange(
                startDate,
                endDate,
                scope.TimeZone,
                defaultToCurrentMonth: true,
                out var range))
        {
            return InvalidDateRange();
        }

        var tasks = _context.Tasks.AsNoTracking()
            .Where(task =>
                task.CompanyId == scope.CompanyId
                && task.ScheduledDate >= range!.FromDate
                && task.ScheduledDate <= range.ToDate);
        var visits = _context.Visits.AsNoTracking()
            .Where(visit =>
                visit.CompanyId == scope.CompanyId
                && visit.StartedAtUtc >= range!.StartUtc
                && visit.StartedAtUtc < range.EndExclusiveUtc);
        var reports = _context.VisitReports.AsNoTracking()
            .Where(report =>
                report.CompanyId == scope.CompanyId
                && report.SubmittedAtUtc >= range!.StartUtc
                && report.SubmittedAtUtc < range.EndExclusiveUtc);

        var today = DateOnly.FromDateTime(
            TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, scope.TimeZone));
        var completedTaskCount = await (
            from visit in visits
            join task in _context.Tasks.AsNoTracking()
                on new { visit.CompanyId, TaskId = visit.TaskId }
                equals new { task.CompanyId, TaskId = task.Id }
            where visit.Status == "Completed"
                && task.ScheduledDate >= range!.FromDate
                && task.ScheduledDate <= range.ToDate
            select visit.TaskId)
            .Distinct()
            .CountAsync();

        return Ok(new
        {
            totalRepresentatives = await _context.Representatives.CountAsync(
                representative =>
                    representative.CompanyId == scope.CompanyId
                    && representative.Role == "Representative"),
            activeRepresentatives = await (
                from representative in _context.Representatives.AsNoTracking()
                join user in _context.Users.AsNoTracking()
                    on representative.UserId equals user.Id
                where representative.CompanyId == scope.CompanyId
                    && representative.Role == "Representative"
                    && representative.IsActive
                    && user.CompanyId == scope.CompanyId
                    && user.Role == "Representative"
                    && user.IsActive
                select representative.UserId)
                .CountAsync(),
            totalClients = await _context.Customers.CountAsync(
                client => client.CompanyId == scope.CompanyId),
            activeClients = await _context.Customers.CountAsync(
                client => client.CompanyId == scope.CompanyId && client.IsActive),
            totalMedicines = await _context.Medicines.CountAsync(
                medicine => medicine.CompanyId == scope.CompanyId),
            activeMedicines = await _context.Medicines.CountAsync(
                medicine => medicine.CompanyId == scope.CompanyId && medicine.IsActive),
            totalTasks = await tasks.CountAsync(),
            scheduledTasks = await tasks.CountAsync(task => task.Status == "Scheduled"),
            completedTasks = completedTaskCount,
            cancelledTasks = await tasks.CountAsync(task => task.Status == "Cancelled"),
            overdueTasks = await tasks.CountAsync(task =>
                task.Status == "Scheduled" && task.ScheduledDate < today),
            totalVisits = await visits.CountAsync(),
            inProgressVisits = await visits.CountAsync(visit => visit.Status == "InProgress"),
            completedVisits = await visits.CountAsync(visit => visit.Status == "Completed"),
            abandonedVisits = await visits.CountAsync(visit => visit.Status == "Abandoned"),
            pendingReports = await reports.CountAsync(report => report.Status == "PendingReview"),
            approvedReports = await reports.CountAsync(report => report.Status == "Approved"),
            revisionReports = await reports.CountAsync(report => report.Status == "RevisionRequested")
        });
    }

    [HttpGet("visits")]
    [Produces("application/json")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> GetVisits(
        [FromQuery] string? representativeId = null,
        [FromQuery] int? clientId = null,
        [FromQuery] DateTime? startDate = null,
        [FromQuery] DateTime? endDate = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = DefaultPageSize)
    {
        if (page < 1
            || pageSize < 1
            || pageSize > MaximumPageSize
            || page - 1 > int.MaxValue / pageSize
            || clientId is <= 0)
        {
            return BadRequest(new ApiErrorResponse(
                "INVALID_VISIT_QUERY",
                $"Page must be positive, pageSize must be between 1 and {MaximumPageSize}, and clientId must be positive."));
        }

        var scopeResult = await GetCompanyAdminScopeAsync();
        if (scopeResult.Value is not CompanyAdminScope scope)
        {
            return scopeResult.Result!;
        }

        if (!TryGetDateRange(
                startDate,
                endDate,
                scope.TimeZone,
                defaultToCurrentMonth: false,
                out var range))
        {
            return InvalidDateRange();
        }

        var query = BuildVisitQuery(scope.CompanyId);
        if (!string.IsNullOrWhiteSpace(representativeId))
        {
            query = query.Where(item => item.Visit.RepresentativeId == representativeId);
        }
        if (clientId.HasValue)
        {
            query = query.Where(item => item.Visit.CustomerId == clientId.Value);
        }
        if (range is not null)
        {
            query = query.Where(item =>
                item.Visit.StartedAtUtc >= range.StartUtc
                && item.Visit.StartedAtUtc < range.EndExclusiveUtc);
        }

        var totalCount = await query.CountAsync();
        var rows = await query
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(item => new
            {
                item.Visit.Id,
                TaskId = item.Visit.TaskId,
                RepresentativeId = item.Visit.RepresentativeId,
                RepresentativeName = item.User.FullName,
                ClientId = item.Visit.CustomerId,
                ClientName = item.Customer.Name,
                StartedAtUtc = item.Visit.StartedAtUtc,
                CompletedAtUtc = item.Visit.CompletedAtUtc,
                AbandonedAtUtc = item.Visit.AbandonedAtUtc,
                item.Visit.Status,
                item.Visit.AbandonReason
            })
            .ToListAsync();

        return Ok(new
        {
            items = rows.Select(row => new
            {
                row.Id,
                row.TaskId,
                row.RepresentativeId,
                row.RepresentativeName,
                row.ClientId,
                row.ClientName,
                row.StartedAtUtc,
                row.CompletedAtUtc,
                row.AbandonedAtUtc,
                row.Status,
                durationMinutes = row.CompletedAtUtc.HasValue
                    ? (int?)(row.CompletedAtUtc.Value - row.StartedAtUtc).TotalMinutes
                    : null,
                row.AbandonReason
            }),
            page,
            pageSize,
            totalCount
        });
    }

    [HttpGet("visits/{visitId:int}")]
    [Produces("application/json")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> GetVisit(int visitId)
    {
        if (visitId <= 0)
        {
            return BadRequest(new ApiErrorResponse(
                "INVALID_VISIT_ID",
                "Visit ID must be a positive integer."));
        }

        var scopeResult = await GetCompanyAdminScopeAsync();
        if (scopeResult.Value is not CompanyAdminScope scope)
        {
            return scopeResult.Result!;
        }

        var visit = await BuildVisitQuery(scope.CompanyId)
            .Where(item => item.Visit.Id == visitId)
            .Select(item => new
            {
                item.Visit.Id,
                TaskId = item.Visit.TaskId,
                RepresentativeId = item.Visit.RepresentativeId,
                RepresentativeName = item.User.FullName,
                ClientId = item.Visit.CustomerId,
                ClientName = item.Customer.Name,
                StartedAtUtc = item.Visit.StartedAtUtc,
                CompletedAtUtc = item.Visit.CompletedAtUtc,
                AbandonedAtUtc = item.Visit.AbandonedAtUtc,
                item.Visit.Status,
                item.Visit.AbandonReason
            })
            .SingleOrDefaultAsync();

        if (visit is null)
        {
            return NotFound(new ApiErrorResponse(
                "VISIT_NOT_FOUND",
                "Visit was not found."));
        }

        return Ok(new
        {
            visit.Id,
            visit.TaskId,
            visit.RepresentativeId,
            visit.RepresentativeName,
            visit.ClientId,
            visit.ClientName,
            visit.StartedAtUtc,
            visit.CompletedAtUtc,
            visit.AbandonedAtUtc,
            visit.Status,
            durationMinutes = visit.CompletedAtUtc.HasValue
                ? (int?)(visit.CompletedAtUtc.Value - visit.StartedAtUtc).TotalMinutes
                : null,
            visit.AbandonReason
        });
    }

    [HttpGet("performance")]
    [Microsoft.AspNetCore.Http.EndpointSummary("Get company performance metrics")]
    [Microsoft.AspNetCore.Http.EndpointDescription("Metrics are computed from persisted visits, report versions, and evaluations. Date bounds are inclusive company-local calendar dates; visits count as on time when they started on their task's scheduled local date.")]
    [Produces("application/json")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> GetPerformance(
        [FromQuery] DateTime? startDate = null,
        [FromQuery] DateTime? endDate = null)
    {
        var scopeResult = await GetCompanyAdminScopeAsync();
        if (scopeResult.Value is not CompanyAdminScope scope)
        {
            return scopeResult.Result!;
        }

        if (!TryGetDateRange(
                startDate,
                endDate,
                scope.TimeZone,
                defaultToCurrentMonth: true,
                out var range))
        {
            return InvalidDateRange();
        }

        var representatives = await (
            from representative in _context.Representatives.AsNoTracking()
            join user in _context.Users.AsNoTracking()
                on representative.UserId equals user.Id
            where representative.CompanyId == scope.CompanyId
                && representative.Role == "Representative"
                && user.CompanyId == scope.CompanyId
                && user.Role == "Representative"
            orderby user.FullName, user.Id
            select new { representative.UserId, user.FullName })
            .ToListAsync();

        var visitRows = await (
            from visit in _context.Visits.AsNoTracking()
            join task in _context.Tasks.AsNoTracking()
                on new { visit.CompanyId, TaskId = visit.TaskId }
                equals new { task.CompanyId, TaskId = task.Id }
            where visit.CompanyId == scope.CompanyId
                && visit.StartedAtUtc >= range!.StartUtc
                && visit.StartedAtUtc < range.EndExclusiveUtc
            select new
            {
                visit.RepresentativeId,
                visit.StartedAtUtc,
                task.ScheduledDate,
                visit.Status
            })
            .ToListAsync();

        var reportRows = await (
            from report in _context.VisitReports.AsNoTracking()
            join visit in _context.Visits.AsNoTracking()
                on new { report.CompanyId, VisitId = report.VisitId }
                equals new { visit.CompanyId, VisitId = visit.Id }
            where report.CompanyId == scope.CompanyId
                && report.SubmittedAtUtc >= range!.StartUtc
                && report.SubmittedAtUtc < range.EndExclusiveUtc
                && report.SubmittedByUserId == visit.RepresentativeId
            select new { visit.RepresentativeId, report.Status })
            .ToListAsync();

        var evaluationRows = await (
            from evaluation in _context.Evaluations.AsNoTracking()
            join visit in _context.Visits.AsNoTracking()
                on new { evaluation.CompanyId, VisitId = evaluation.VisitId }
                equals new { visit.CompanyId, VisitId = visit.Id }
            where evaluation.CompanyId == scope.CompanyId
                && evaluation.CreatedAtUtc >= range!.StartUtc
                && evaluation.CreatedAtUtc < range.EndExclusiveUtc
            select new
            {
                visit.RepresentativeId,
                evaluation.Score
            })
            .ToListAsync();

        var output = representatives.Select(representative =>
        {
            var visits = visitRows
                .Where(row => row.RepresentativeId == representative.UserId)
                .ToList();
            var onTimeVisits = visits.Count(row =>
                DateOnly.FromDateTime(
                    TimeZoneInfo.ConvertTimeFromUtc(row.StartedAtUtc, scope.TimeZone))
                == row.ScheduledDate);
            var evaluations = evaluationRows
                .Where(row => row.RepresentativeId == representative.UserId)
                .Select(row => (int)row.Score)
                .ToList();
            var reports = reportRows
                .Where(row => row.RepresentativeId == representative.UserId)
                .ToList();

            return new
            {
                representativeId = representative.UserId,
                representativeName = representative.FullName,
                totalVisits = visits.Count,
                completedVisits = visits.Count(row => row.Status == "Completed"),
                abandonedVisits = visits.Count(row => row.Status == "Abandoned"),
                onTimeRate = visits.Count == 0
                    ? 0d
                    : Math.Round((double)onTimeVisits / visits.Count * 100, 2),
                averageRating = evaluations.Count == 0
                    ? 0d
                    : Math.Round(evaluations.Average(), 2),
                pendingReports = reports.Count(row => row.Status == "PendingReview"),
                approvedReports = reports.Count(row => row.Status == "Approved")
            };
        }).ToList();

        return Ok(output);
    }

    [HttpGet("performance/trend")]
    [Produces("application/json")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> GetPerformanceTrend(
        [FromQuery] DateTime? startDate = null,
        [FromQuery] DateTime? endDate = null)
    {
        var scopeResult = await GetCompanyAdminScopeAsync();
        if (scopeResult.Value is not CompanyAdminScope scope)
        {
            return scopeResult.Result!;
        }

        if (!TryGetDateRange(
                startDate,
                endDate,
                scope.TimeZone,
                defaultToCurrentMonth: true,
                out var range))
        {
            return InvalidDateRange();
        }

        var visits = await (
            from visit in _context.Visits.AsNoTracking()
            join task in _context.Tasks.AsNoTracking()
                on new { visit.CompanyId, TaskId = visit.TaskId }
                equals new { task.CompanyId, TaskId = task.Id }
            where visit.CompanyId == scope.CompanyId
                && visit.StartedAtUtc >= range!.StartUtc
                && visit.StartedAtUtc < range.EndExclusiveUtc
            select new
            {
                visit.StartedAtUtc,
                task.ScheduledDate,
                visit.Status
            })
            .ToListAsync();

        var evaluations = await _context.Evaluations
            .AsNoTracking()
            .Where(evaluation =>
                evaluation.CompanyId == scope.CompanyId
                && evaluation.CreatedAtUtc >= range!.StartUtc
                && evaluation.CreatedAtUtc < range.EndExclusiveUtc)
            .Select(evaluation => new
            {
                evaluation.CreatedAtUtc,
                evaluation.Score
            })
            .ToListAsync();

        var trend = Enumerable.Range(0, range!.ToDate.DayNumber - range.FromDate.DayNumber + 1)
            .Select(offset =>
            {
                var date = range.FromDate.AddDays(offset);
                var dayVisits = visits.Where(visit =>
                    DateOnly.FromDateTime(
                        TimeZoneInfo.ConvertTimeFromUtc(
                            visit.StartedAtUtc,
                            scope.TimeZone)) == date)
                    .ToList();
                var dayEvaluations = evaluations
                    .Where(evaluation =>
                        DateOnly.FromDateTime(
                            TimeZoneInfo.ConvertTimeFromUtc(
                                evaluation.CreatedAtUtc,
                                scope.TimeZone)) == date)
                    .Select(evaluation => (int)evaluation.Score)
                    .ToList();

                return new
                {
                    date,
                    totalVisits = dayVisits.Count,
                    completedVisits = dayVisits.Count(visit => visit.Status == "Completed"),
                    onTimeVisits = dayVisits.Count(visit =>
                        DateOnly.FromDateTime(
                            TimeZoneInfo.ConvertTimeFromUtc(
                                visit.StartedAtUtc,
                                scope.TimeZone)) == visit.ScheduledDate),
                    averageRating = dayEvaluations.Count == 0
                        ? 0d
                        : Math.Round(dayEvaluations.Average(), 2)
                };
            })
            .ToList();

        return Ok(trend);
    }

    private IQueryable<VisitQueryItem> BuildVisitQuery(int companyId) =>
        from visit in _context.Visits.AsNoTracking()
        join task in _context.Tasks.AsNoTracking()
            on new { visit.CompanyId, TaskId = visit.TaskId }
            equals new { task.CompanyId, TaskId = task.Id }
        join customer in _context.Customers.AsNoTracking()
            on new { visit.CompanyId, CustomerId = visit.CustomerId }
            equals new { customer.CompanyId, CustomerId = customer.Id }
        join user in _context.Users.AsNoTracking()
            on visit.RepresentativeId equals user.Id
        where visit.CompanyId == companyId
            && task.CompanyId == companyId
            && customer.CompanyId == companyId
            && user.CompanyId == companyId
            && user.Role == "Representative"
        orderby visit.StartedAtUtc descending, visit.Id descending
        select new VisitQueryItem(visit, task, customer, user);

    private async Task<ActionResult<CompanyAdminScope>> GetCompanyAdminScopeAsync()
    {
        var userId = User.FindFirstValue("sub")
            ?? User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Unauthorized(new ApiErrorResponse(
                "UNAUTHENTICATED",
                "Authentication is required."));
        }

        var user = await _context.Users.AsNoTracking()
            .SingleOrDefaultAsync(candidate => candidate.Id == userId);
        if (user is null || !user.IsActive)
        {
            return Unauthorized(new ApiErrorResponse(
                "INACTIVE_USER",
                "The authenticated user is inactive."));
        }
        if (user.Role != "CompanyAdmin" || !user.CompanyId.HasValue)
        {
            return StatusCode(
                StatusCodes.Status403Forbidden,
                new ApiErrorResponse(
                    "FORBIDDEN",
                    "An active CompanyAdmin account is required."));
        }

        var company = await _context.Companies.AsNoTracking()
            .SingleOrDefaultAsync(candidate => candidate.Id == user.CompanyId.Value);
        if (company is null || !company.IsActive)
        {
            return StatusCode(
                StatusCodes.Status403Forbidden,
                new ApiErrorResponse(
                    "INACTIVE_COMPANY",
                    "The CompanyAdmin company is not active."));
        }

        try
        {
            var timeZone = TimeZoneInfo.FindSystemTimeZoneById(company.TimeZoneId);
            return new CompanyAdminScope(company.Id, timeZone);
        }
        catch (TimeZoneNotFoundException)
        {
            return StatusCode(
                StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(
                    "INVALID_COMPANY_TIME_ZONE",
                    "The company time zone is not configured correctly."));
        }
        catch (InvalidTimeZoneException)
        {
            return StatusCode(
                StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(
                    "INVALID_COMPANY_TIME_ZONE",
                    "The company time zone is not configured correctly."));
        }
    }

    private static bool TryGetDateRange(
        DateTime? startDate,
        DateTime? endDate,
        TimeZoneInfo timeZone,
        bool defaultToCurrentMonth,
        out DateRange? range)
    {
        range = null;
        if (!startDate.HasValue && !endDate.HasValue)
        {
            if (!defaultToCurrentMonth)
            {
                return true;
            }

            var localToday = DateOnly.FromDateTime(
                TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, timeZone));
            var monthStart = new DateOnly(localToday.Year, localToday.Month, 1);
            range = CreateDateRange(monthStart, localToday, timeZone);
            return true;
        }

        if (!startDate.HasValue || !endDate.HasValue)
        {
            return false;
        }

        var from = DateOnly.FromDateTime(startDate.Value);
        var to = DateOnly.FromDateTime(endDate.Value);
        var days = to.DayNumber - from.DayNumber + 1;
        if (days < 1 || days > 366 || to == DateOnly.MaxValue)
        {
            return false;
        }

        range = CreateDateRange(from, to, timeZone);
        return true;
    }

    private static DateRange CreateDateRange(
        DateOnly from,
        DateOnly to,
        TimeZoneInfo timeZone)
    {
        var localStart = DateTime.SpecifyKind(
            from.ToDateTime(TimeOnly.MinValue),
            DateTimeKind.Unspecified);
        var localEnd = DateTime.SpecifyKind(
            to.AddDays(1).ToDateTime(TimeOnly.MinValue),
            DateTimeKind.Unspecified);
        return new DateRange(
            from,
            to,
            TimeZoneInfo.ConvertTimeToUtc(localStart, timeZone),
            TimeZoneInfo.ConvertTimeToUtc(localEnd, timeZone));
    }

    private static BadRequestObjectResult InvalidDateRange() =>
        new(new ApiErrorResponse(
            "INVALID_DATE_RANGE",
            "Supply both dates in an ordered range no longer than 366 days."));

    private sealed record CompanyAdminScope(int CompanyId, TimeZoneInfo TimeZone);

    private sealed record DateRange(
        DateOnly FromDate,
        DateOnly ToDate,
        DateTime StartUtc,
        DateTime EndExclusiveUtc);

    private sealed record VisitQueryItem(
        Visit Visit,
        TaskEntity Task,
        Customer Customer,
        ApplicationUser User);
}

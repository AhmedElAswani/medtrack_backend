using System.Security.Claims;
using System.Text.RegularExpressions;
using MediTrack.Api.Contracts;
using MediTrack.Api.Contracts.SystemAdmin;
using MediTrack.Api.Data;
using ApplicationUser = MediTrack.Api.Models.ApplicationUser;
using AuditLog = MediTrack.Api.Models.AuditLog;
using Company = MediTrack.Api.Models.Company;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace MediTrack.Api.Controllers;

[ApiController]
[Route("api/system-admin")]
[Authorize(Policy = "SystemAdmin")]
public sealed class SystemAdminDataController : ControllerBase
{
    private const int DefaultPageSize = 25;
    private const int MaximumPageSize = 100;
    private static readonly Regex SensitiveDetailRegex = new(
        @"(?i)([""']?(?:password|token|secret|authorization|access[_-]?token|refresh[_-]?token|api[_-]?key)[""']?\s*[:=]\s*)(?:""[^""]*""|'[^']*'|[^,;}\r\n]+)",
        RegexOptions.Compiled);

    private readonly ApplicationDbContext _context;
    private readonly UserManager<ApplicationUser> _userManager;

    public SystemAdminDataController(
        ApplicationDbContext context,
        UserManager<ApplicationUser> userManager)
    {
        _context = context;
        _userManager = userManager;
    }

    [HttpGet("dashboard")]
    public async Task<IActionResult> GetDashboard()
    {
        if (await GetCurrentAdminAsync() is null)
        {
            return Unauthorized(new ApiErrorResponse(
                "UNAUTHENTICATED",
                "An active System Admin account is required."));
        }

        var totalCompanies = await _context.Companies.CountAsync();
        var activeCompanies = await _context.Companies.CountAsync(company => company.IsActive);
        var admins = _context.Users.Where(user => user.Role == "CompanyAdmin");
        var representatives = _context.Users.Where(user => user.Role == "Representative");
        var activity = await QueryActivity(null, null, null, null, null, null)
            .OrderByDescending(item => item.OccurredAtUtc)
            .Take(10)
            .ToListAsync();

        return Ok(new DashboardResponse(
            totalCompanies,
            activeCompanies,
            totalCompanies - activeCompanies,
            await admins.CountAsync(),
            await representatives.CountAsync(),
            await _context.Users.CountAsync(user => user.IsActive),
            activity.Select(ToActivityResponse).ToArray()));
    }

    [HttpGet("companies")]
    public async Task<IActionResult> GetCompanies(
        [FromQuery] string? search,
        [FromQuery] bool? isActive,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = DefaultPageSize)
    {
        if (await GetCurrentAdminAsync() is null)
        {
            return Unauthorized(new ApiErrorResponse(
                "UNAUTHENTICATED",
                "An active System Admin account is required."));
        }

        (page, pageSize) = NormalizePage(page, pageSize);
        var query = _context.Companies.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = $"%{search.Trim()}%";
            query = query.Where(company =>
                EF.Functions.ILike(company.Name, pattern)
                || _context.Users.Any(user =>
                    user.CompanyId == company.Id
                    && user.Role == "CompanyAdmin"
                    && user.Email != null
                    && EF.Functions.ILike(user.Email, pattern)));
        }
        if (isActive.HasValue)
        {
            query = query.Where(company => company.IsActive == isActive.Value);
        }

        var totalCount = await query.CountAsync();
        var items = await query
            .OrderBy(company => company.Name)
            .ThenBy(company => company.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(company => new CompanySummaryResponse(
                company.Id,
                company.Name,
                company.TimeZoneId,
                company.IsActive,
                company.CreatedAtUtc,
                _context.Users
                    .Where(user => user.CompanyId == company.Id && user.Role == "CompanyAdmin")
                    .OrderBy(user => user.CreatedAtUtc)
                    .Select(user => user.Email)
                    .FirstOrDefault(),
                _context.Users.Count(user =>
                    user.CompanyId == company.Id && user.Role == "CompanyAdmin"),
                _context.Users.Count(user =>
                    user.CompanyId == company.Id && user.Role == "Representative")))
            .ToListAsync();

        return Ok(new PageResponse<CompanySummaryResponse>(items, totalCount, page, pageSize));
    }

    [HttpGet("companies/{companyId:int}")]
    public async Task<IActionResult> GetCompany(int companyId)
    {
        if (await GetCurrentAdminAsync() is null)
        {
            return Unauthorized(new ApiErrorResponse(
                "UNAUTHENTICATED",
                "An active System Admin account is required."));
        }

        var company = await _context.Companies.AsNoTracking()
            .SingleOrDefaultAsync(candidate => candidate.Id == companyId);
        if (company is null)
        {
            return NotFound(new ApiErrorResponse("COMPANY_NOT_FOUND", "The company was not found."));
        }

        var admins = await _context.Users.AsNoTracking()
            .Where(user => user.CompanyId == companyId && user.Role == "CompanyAdmin")
            .OrderBy(user => user.FullName)
            .Select(user => new SystemAdminUserResponse(
                user.Id,
                user.FullName,
                user.Email,
                user.CompanyId,
                company.Name,
                user.IsActive,
                user.CreatedAtUtc))
            .ToListAsync();
        var representatives = await _context.Users.AsNoTracking()
            .Where(user => user.CompanyId == companyId && user.Role == "Representative")
            .OrderBy(user => user.FullName)
            .Select(user => new SystemAdminUserResponse(
                user.Id,
                user.FullName,
                user.Email,
                user.CompanyId,
                company.Name,
                user.IsActive,
                user.CreatedAtUtc,
                _context.Tasks.Count(task => task.RepresentativeId == user.Id),
                _context.Visits.Count(visit => visit.RepresentativeId == user.Id)))
            .ToListAsync();
        var recentActivity = await QueryActivity(companyId, null, null, null, null, null)
            .OrderByDescending(item => item.OccurredAtUtc)
            .Take(20)
            .ToListAsync();
        var primaryAdminEmail = await _context.Users.AsNoTracking()
            .Where(user => user.CompanyId == companyId && user.Role == "CompanyAdmin")
            .OrderBy(user => user.CreatedAtUtc)
            .Select(user => user.Email)
            .FirstOrDefaultAsync();
        var companyAdmins = admins.Count;
        var representativeCount = representatives.Count;
        var activeUserCount = admins.Count(user => user.IsActive)
            + representatives.Count(user => user.IsActive);

        var response = new CompanyDetailsResponse(
            company.Id,
            company.Name,
            company.TimeZoneId,
            company.IsActive,
            company.CreatedAtUtc,
            company.UpdatedAtUtc,
            primaryAdminEmail,
            new CompanyStatisticsResponse(
                companyAdmins,
                representativeCount,
                activeUserCount,
                await _context.Tasks.CountAsync(task => task.CompanyId == companyId),
                await _context.Visits.CountAsync(visit => visit.CompanyId == companyId)),
            admins,
            representatives,
            recentActivity.Select(ToActivityResponse).ToArray());
        return Ok(response);
    }

    [HttpPut("companies/{companyId:int}")]
    public async Task<IActionResult> UpdateCompany(
        int companyId,
        [FromBody] UpdateCompanyRequest? request)
    {
        var admin = await GetCurrentAdminAsync();
        if (admin is null)
        {
            return Unauthorized(new ApiErrorResponse(
                "UNAUTHENTICATED",
                "An active System Admin account is required."));
        }
        if (request is null || string.IsNullOrWhiteSpace(request.Name)
            || request.Name.Trim().Length > 200
            || string.IsNullOrWhiteSpace(request.TimeZoneId)
            || request.TimeZoneId.Trim().Length > 64)
        {
            return BadRequest(new ApiErrorResponse(
                "INVALID_COMPANY",
                "A company name and time zone within the supported lengths are required."));
        }

        var name = request.Name.Trim();
        var timeZoneId = request.TimeZoneId.Trim();
        await using var transaction = await _context.Database.BeginTransactionAsync();
        await _context.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({name.ToUpperInvariant()}, 0))");
        if (await _context.Companies.AnyAsync(candidate =>
            candidate.Id != companyId && candidate.Name.Trim().ToUpper() == name.ToUpper()))
        {
            await transaction.RollbackAsync();
            return Conflict(new ApiErrorResponse(
                "COMPANY_ALREADY_EXISTS",
                "A company with this name already exists."));
        }

        var company = await _context.Companies
            .SingleOrDefaultAsync(candidate => candidate.Id == companyId);
        if (company is null)
        {
            await transaction.RollbackAsync();
            return NotFound(new ApiErrorResponse("COMPANY_NOT_FOUND", "The company was not found."));
        }

        company.Name = name;
        company.TimeZoneId = timeZoneId;
        company.UpdatedAtUtc = DateTime.UtcNow;
        AddAudit(admin.Id, company.Id, "CompanyUpdated", "Company", company.Id.ToString());
        await _context.SaveChangesAsync();
        await transaction.CommitAsync();
        return Ok(new CompanySummaryResponse(
            company.Id,
            company.Name,
            company.TimeZoneId,
            company.IsActive,
            company.CreatedAtUtc,
            await _context.Users
                .Where(user => user.CompanyId == company.Id && user.Role == "CompanyAdmin")
                .OrderBy(user => user.CreatedAtUtc)
                .Select(user => user.Email)
                .FirstOrDefaultAsync(),
            await _context.Users.CountAsync(user =>
                user.CompanyId == company.Id && user.Role == "CompanyAdmin"),
            await _context.Users.CountAsync(user =>
                user.CompanyId == company.Id && user.Role == "Representative")));
    }

    [HttpPut("companies/{companyId:int}/status")]
    public async Task<IActionResult> SetCompanyStatus(
        int companyId,
        [FromBody] SetActiveRequest? request)
    {
        var admin = await GetCurrentAdminAsync();
        if (admin is null)
        {
            return Unauthorized(new ApiErrorResponse(
                "UNAUTHENTICATED",
                "An active System Admin account is required."));
        }
        if (request is null)
        {
            return BadRequest(new ApiErrorResponse("INVALID_REQUEST", "A status is required."));
        }

        var company = await _context.Companies
            .SingleOrDefaultAsync(candidate => candidate.Id == companyId);
        if (company is null)
        {
            return NotFound(new ApiErrorResponse("COMPANY_NOT_FOUND", "The company was not found."));
        }

        company.IsActive = request.IsActive;
        company.UpdatedAtUtc = DateTime.UtcNow;
        AddAudit(admin.Id, company.Id, request.IsActive ? "CompanyActivated" : "CompanyDeactivated",
            "Company", company.Id.ToString());
        await _context.SaveChangesAsync();
        return Ok(new { company.Id, company.IsActive, company.UpdatedAtUtc });
    }

    [HttpGet("company-admins")]
    public async Task<IActionResult> GetCompanyAdmins(
        [FromQuery] string? search,
        [FromQuery] int? companyId,
        [FromQuery] bool? isActive,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = DefaultPageSize)
    {
        if (await GetCurrentAdminAsync() is null)
        {
            return Unauthorized(new ApiErrorResponse(
                "UNAUTHENTICATED",
                "An active System Admin account is required."));
        }

        (page, pageSize) = NormalizePage(page, pageSize);
        var query = _context.Users.AsNoTracking().Where(user => user.Role == "CompanyAdmin");
        if (companyId.HasValue)
        {
            query = query.Where(user => user.CompanyId == companyId.Value);
        }
        if (isActive.HasValue)
        {
            query = query.Where(user => user.IsActive == isActive.Value);
        }
        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = $"%{search.Trim()}%";
            query = query.Where(user =>
                EF.Functions.ILike(user.FullName, pattern)
                || (user.Email != null && EF.Functions.ILike(user.Email, pattern)));
        }

        var totalCount = await query.CountAsync();
        var items = await query
            .OrderBy(user => user.FullName)
            .ThenBy(user => user.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(user => new SystemAdminUserResponse(
                user.Id,
                user.FullName,
                user.Email,
                user.CompanyId,
                _context.Companies
                    .Where(company => company.Id == user.CompanyId)
                    .Select(company => company.Name)
                    .FirstOrDefault(),
                user.IsActive,
                user.CreatedAtUtc))
            .ToListAsync();
        return Ok(new PageResponse<SystemAdminUserResponse>(items, totalCount, page, pageSize));
    }

    [HttpGet("company-admins/{userId}")]
    public async Task<IActionResult> GetCompanyAdmin(string userId)
    {
        if (await GetCurrentAdminAsync() is null)
        {
            return Unauthorized(new ApiErrorResponse(
                "UNAUTHENTICATED",
                "An active System Admin account is required."));
        }

        var user = await _context.Users.AsNoTracking()
            .SingleOrDefaultAsync(candidate =>
                candidate.Id == userId && candidate.Role == "CompanyAdmin");
        if (user is null)
        {
            return NotFound(new ApiErrorResponse("ADMIN_NOT_FOUND", "The Company Admin was not found."));
        }
        var companyName = await _context.Companies
            .Where(company => company.Id == user.CompanyId)
            .Select(company => company.Name)
            .SingleOrDefaultAsync();
        return Ok(ToUserResponse(user, companyName));
    }

    [HttpPost("company-admins")]
    public async Task<IActionResult> CreateCompanyAdmin(
        [FromBody] CreateCompanyAdminRequest? request)
    {
        var admin = await GetCurrentAdminAsync();
        if (admin is null)
        {
            return Unauthorized(new ApiErrorResponse(
                "UNAUTHENTICATED",
                "An active System Admin account is required."));
        }
        if (request is null
            || request.CompanyId <= 0
            || string.IsNullOrWhiteSpace(request.FullName)
            || request.FullName.Trim().Length > 150
            || string.IsNullOrWhiteSpace(request.Email)
            || request.Email.Trim().Length > 256
            || string.IsNullOrWhiteSpace(request.InitialPassword))
        {
            return BadRequest(new ApiErrorResponse(
                "INVALID_ADMIN",
                "Company, full name, email, and an initial password are required."));
        }

        var company = await _context.Companies
            .SingleOrDefaultAsync(candidate => candidate.Id == request.CompanyId);
        if (company is null || !company.IsActive)
        {
            return BadRequest(new ApiErrorResponse(
                "COMPANY_UNAVAILABLE",
                "Select an existing active company."));
        }

        var email = request.Email.Trim();
        if (await _userManager.FindByEmailAsync(email) is not null)
        {
            return Conflict(new ApiErrorResponse(
                "EMAIL_ALREADY_EXISTS",
                "An account with this email address already exists."));
        }

        var now = DateTime.UtcNow;
        var user = new ApplicationUser
        {
            UserName = email,
            Email = email,
            EmailConfirmed = true,
            FullName = request.FullName.Trim(),
            CompanyId = company.Id,
            Role = "CompanyAdmin",
            IsActive = true,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };

        await using var transaction = await _context.Database.BeginTransactionAsync();
        var createResult = await _userManager.CreateAsync(user, request.InitialPassword);
        if (!createResult.Succeeded)
        {
            await transaction.RollbackAsync();
            if (createResult.Errors.Any(error =>
                error.Code is "DuplicateEmail" or "DuplicateUserName"))
            {
                return Conflict(new ApiErrorResponse(
                    "EMAIL_ALREADY_EXISTS",
                    "An account with this email address already exists."));
            }
            return BadRequest(new ApiErrorResponse(
                "IDENTITY_VALIDATION_FAILED",
                string.Join(" ", createResult.Errors.Select(error => error.Description))));
        }

        AddAudit(admin.Id, company.Id, "CompanyAdminCreated", "ApplicationUser", user.Id);
        await _context.SaveChangesAsync();
        await transaction.CommitAsync();
        return CreatedAtAction(
            nameof(GetCompanyAdmin),
            new { userId = user.Id },
            ToUserResponse(user, company.Name));
    }

    [HttpPut("company-admins/{userId}/status")]
    public async Task<IActionResult> SetCompanyAdminStatus(
        string userId,
        [FromBody] SetActiveRequest? request)
    {
        var admin = await GetCurrentAdminAsync();
        if (admin is null)
        {
            return Unauthorized(new ApiErrorResponse(
                "UNAUTHENTICATED",
                "An active System Admin account is required."));
        }
        if (request is null)
        {
            return BadRequest(new ApiErrorResponse("INVALID_REQUEST", "A status is required."));
        }

        var user = await _context.Users
            .SingleOrDefaultAsync(candidate =>
                candidate.Id == userId && candidate.Role == "CompanyAdmin");
        if (user is null)
        {
            return NotFound(new ApiErrorResponse("ADMIN_NOT_FOUND", "The Company Admin was not found."));
        }
        user.IsActive = request.IsActive;
        user.UpdatedAtUtc = DateTime.UtcNow;
        AddAudit(admin.Id, user.CompanyId, request.IsActive ? "CompanyAdminActivated" : "CompanyAdminDeactivated",
            "ApplicationUser", user.Id);
        await _context.SaveChangesAsync();
        return Ok(new { user.Id, user.IsActive, user.UpdatedAtUtc });
    }

    [HttpGet("representatives")]
    public async Task<IActionResult> GetRepresentatives(
        [FromQuery] string? search,
        [FromQuery] int? companyId,
        [FromQuery] bool? isActive,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = DefaultPageSize)
    {
        if (await GetCurrentAdminAsync() is null)
        {
            return Unauthorized(new ApiErrorResponse(
                "UNAUTHENTICATED",
                "An active System Admin account is required."));
        }

        (page, pageSize) = NormalizePage(page, pageSize);
        var query = _context.Users.AsNoTracking().Where(user => user.Role == "Representative");
        if (companyId.HasValue)
        {
            query = query.Where(user => user.CompanyId == companyId.Value);
        }
        if (isActive.HasValue)
        {
            query = query.Where(user => user.IsActive == isActive.Value);
        }
        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = $"%{search.Trim()}%";
            query = query.Where(user =>
                EF.Functions.ILike(user.FullName, pattern)
                || (user.Email != null && EF.Functions.ILike(user.Email, pattern)));
        }

        var totalCount = await query.CountAsync();
        var items = await query
            .OrderBy(user => user.FullName)
            .ThenBy(user => user.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(user => new SystemAdminUserResponse(
                user.Id,
                user.FullName,
                user.Email,
                user.CompanyId,
                _context.Companies
                    .Where(company => company.Id == user.CompanyId)
                    .Select(company => company.Name)
                    .FirstOrDefault(),
                user.IsActive,
                user.CreatedAtUtc,
                _context.Tasks.Count(task => task.RepresentativeId == user.Id),
                _context.Visits.Count(visit => visit.RepresentativeId == user.Id)))
            .ToListAsync();
        return Ok(new PageResponse<SystemAdminUserResponse>(items, totalCount, page, pageSize));
    }

    [HttpGet("representatives/{userId}")]
    public async Task<IActionResult> GetRepresentative(string userId)
    {
        if (await GetCurrentAdminAsync() is null)
        {
            return Unauthorized(new ApiErrorResponse(
                "UNAUTHENTICATED",
                "An active System Admin account is required."));
        }

        var user = await _context.Users.AsNoTracking()
            .SingleOrDefaultAsync(candidate =>
                candidate.Id == userId && candidate.Role == "Representative");
        if (user is null)
        {
            return NotFound(new ApiErrorResponse(
                "REPRESENTATIVE_NOT_FOUND",
                "The Representative was not found."));
        }
        var companyName = await _context.Companies
            .Where(company => company.Id == user.CompanyId)
            .Select(company => company.Name)
            .SingleOrDefaultAsync();
        return Ok(new SystemAdminUserResponse(
            user.Id,
            user.FullName,
            user.Email,
            user.CompanyId,
            companyName,
            user.IsActive,
            user.CreatedAtUtc,
            await _context.Tasks.CountAsync(task => task.RepresentativeId == user.Id),
            await _context.Visits.CountAsync(visit => visit.RepresentativeId == user.Id)));
    }

    [HttpPut("representatives/{userId}/status")]
    public async Task<IActionResult> SetRepresentativeStatus(
        string userId,
        [FromBody] SetActiveRequest? request)
    {
        var admin = await GetCurrentAdminAsync();
        if (admin is null)
        {
            return Unauthorized(new ApiErrorResponse(
                "UNAUTHENTICATED",
                "An active System Admin account is required."));
        }
        if (request is null)
        {
            return BadRequest(new ApiErrorResponse("INVALID_REQUEST", "A status is required."));
        }

        var user = await _context.Users
            .SingleOrDefaultAsync(candidate =>
                candidate.Id == userId && candidate.Role == "Representative");
        if (user is null)
        {
            return NotFound(new ApiErrorResponse(
                "REPRESENTATIVE_NOT_FOUND",
                "The Representative was not found."));
        }

        user.IsActive = request.IsActive;
        user.UpdatedAtUtc = DateTime.UtcNow;
        var representative = await _context.Representatives
            .SingleOrDefaultAsync(candidate => candidate.UserId == userId);
        if (representative is not null)
        {
            representative.IsActive = request.IsActive;
            representative.UpdatedAtUtc = user.UpdatedAtUtc;
        }
        AddAudit(admin.Id, user.CompanyId,
            request.IsActive ? "RepresentativeActivated" : "RepresentativeDeactivated",
            "ApplicationUser", user.Id);
        await _context.SaveChangesAsync();
        return Ok(new { user.Id, user.IsActive, user.UpdatedAtUtc });
    }

    [HttpGet("analytics")]
    public async Task<IActionResult> GetAnalytics([FromQuery] int days = 30)
    {
        if (await GetCurrentAdminAsync() is null)
        {
            return Unauthorized(new ApiErrorResponse(
                "UNAUTHENTICATED",
                "An active System Admin account is required."));
        }
        if (days is not (7 or 30 or 90))
        {
            return BadRequest(new ApiErrorResponse(
                "INVALID_DATE_RANGE",
                "Choose a range of 7, 30, or 90 days."));
        }

        var today = DateTime.UtcNow.Date;
        var start = today.AddDays(-(days - 1));
        var companyCounts = await _context.Companies.AsNoTracking()
            .Where(company => company.CreatedAtUtc >= start)
            .GroupBy(company => company.CreatedAtUtc.Date)
            .Select(group => new { Date = group.Key, Count = group.Count() })
            .ToDictionaryAsync(item => item.Date, item => item.Count);
        var adminCounts = await _context.Users.AsNoTracking()
            .Where(user => user.Role == "CompanyAdmin" && user.CreatedAtUtc >= start)
            .GroupBy(user => user.CreatedAtUtc.Date)
            .Select(group => new { Date = group.Key, Count = group.Count() })
            .ToDictionaryAsync(item => item.Date, item => item.Count);
        var representativeCounts = await _context.Users.AsNoTracking()
            .Where(user => user.Role == "Representative" && user.CreatedAtUtc >= start)
            .GroupBy(user => user.CreatedAtUtc.Date)
            .Select(group => new { Date = group.Key, Count = group.Count() })
            .ToDictionaryAsync(item => item.Date, item => item.Count);
        var visitCounts = await _context.Visits.AsNoTracking()
            .Where(visit => visit.StartedAtUtc >= start)
            .GroupBy(visit => visit.StartedAtUtc.Date)
            .Select(group => new { Date = group.Key, Count = group.Count() })
            .ToDictionaryAsync(item => item.Date, item => item.Count);

        var dailyActivity = Enumerable.Range(0, days)
            .Select(offset =>
            {
                var date = start.AddDays(offset);
                return new AnalyticsDayResponse(
                    date,
                    companyCounts.GetValueOrDefault(date),
                    adminCounts.GetValueOrDefault(date),
                    representativeCounts.GetValueOrDefault(date),
                    visitCounts.GetValueOrDefault(date));
            })
            .ToArray();
        return Ok(new AnalyticsResponse(days, dailyActivity));
    }

    [HttpGet("audit-logs")]
    public async Task<IActionResult> GetAuditLogs(
        [FromQuery] string? search,
        [FromQuery] string? action,
        [FromQuery] int? companyId,
        [FromQuery] DateTime? fromUtc,
        [FromQuery] DateTime? toUtc,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = DefaultPageSize)
    {
        if (await GetCurrentAdminAsync() is null)
        {
            return Unauthorized(new ApiErrorResponse(
                "UNAUTHENTICATED",
                "An active System Admin account is required."));
        }
        (page, pageSize) = NormalizePage(page, pageSize);
        var query = QueryActivity(companyId, action, search, null, fromUtc, toUtc);
        var totalCount = await query.CountAsync();
        var items = await query
            .OrderByDescending(item => item.OccurredAtUtc)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();
        return Ok(new PageResponse<SystemAdminActivityResponse>(
            items.Select(ToActivityResponse).ToArray(),
            totalCount,
            page,
            pageSize));
    }

    [HttpGet("reports")]
    public async Task<IActionResult> GetReports(
        [FromQuery] string? search,
        [FromQuery] string? status,
        [FromQuery] int? companyId,
        [FromQuery] DateTime? fromUtc,
        [FromQuery] DateTime? toUtc,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = DefaultPageSize)
    {
        if (await GetCurrentAdminAsync() is null)
        {
            return Unauthorized(new ApiErrorResponse(
                "UNAUTHENTICATED",
                "An active System Admin account is required."));
        }
        (page, pageSize) = NormalizePage(page, pageSize);

        var query =
            from report in _context.VisitReports.AsNoTracking()
            join visit in _context.Visits.AsNoTracking()
                on new { report.CompanyId, report.VisitId }
                equals new { visit.CompanyId, VisitId = visit.Id }
            join company in _context.Companies.AsNoTracking()
                on report.CompanyId equals company.Id
            join representative in _context.Users.AsNoTracking()
                on report.SubmittedByUserId equals representative.Id
            join customer in _context.Customers.AsNoTracking()
                on new { report.CompanyId, visit.CustomerId }
                equals new { customer.CompanyId, CustomerId = customer.Id }
            select new { report, company, representative, customer };

        if (companyId.HasValue)
        {
            query = query.Where(item => item.report.CompanyId == companyId.Value);
        }
        if (!string.IsNullOrWhiteSpace(status))
        {
            query = query.Where(item =>
                EF.Functions.ILike(item.report.Status, status.Trim()));
        }
        if (fromUtc.HasValue)
        {
            query = query.Where(item => item.report.SubmittedAtUtc >= fromUtc.Value);
        }
        if (toUtc.HasValue)
        {
            query = query.Where(item => item.report.SubmittedAtUtc <= toUtc.Value);
        }
        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = $"%{search.Trim()}%";
            query = query.Where(item =>
                EF.Functions.ILike(item.company.Name, pattern)
                || EF.Functions.ILike(item.customer.Name, pattern)
                || EF.Functions.ILike(item.representative.FullName, pattern)
                || EF.Functions.ILike(item.report.Summary, pattern));
        }

        var totalCount = await query.CountAsync();
        var items = await query
            .OrderByDescending(item => item.report.SubmittedAtUtc)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(item => new SystemAdminReportResponse(
                item.report.Id,
                item.report.VisitId,
                item.report.CompanyId,
                item.company.Name,
                item.customer.Name,
                item.representative.FullName,
                item.report.Status,
                item.report.VersionNumber,
                item.report.SubmittedAtUtc,
                item.report.Summary,
                item.report.NextStep))
            .ToListAsync();

        return Ok(new PageResponse<SystemAdminReportResponse>(
            items,
            totalCount,
            page,
            pageSize));
    }

    [HttpPut("me")]
    public async Task<IActionResult> UpdateProfile(
        [FromBody] UpdateSystemAdminProfileRequest? request)
    {
        var admin = await GetCurrentAdminAsync();
        if (admin is null)
        {
            return Unauthorized(new ApiErrorResponse(
                "UNAUTHENTICATED",
                "An active System Admin account is required."));
        }
        if (request is null || string.IsNullOrWhiteSpace(request.FullName)
            || request.FullName.Trim().Length > 150)
        {
            return BadRequest(new ApiErrorResponse(
                "INVALID_PROFILE",
                "A full name of at most 150 characters is required."));
        }

        admin.FullName = request.FullName.Trim();
        admin.UpdatedAtUtc = DateTime.UtcNow;
        AddAudit(admin.Id, null, "SystemAdminProfileUpdated", "ApplicationUser", admin.Id);
        await _context.SaveChangesAsync();
        return Ok(new
        {
            admin.Id,
            admin.FullName,
            admin.Email,
            admin.Role,
            admin.IsActive
        });
    }

    [HttpPost("me/change-password")]
    public async Task<IActionResult> ChangePassword(
        [FromBody] ChangeSystemAdminPasswordRequest? request)
    {
        var admin = await GetCurrentAdminAsync();
        if (admin is null)
        {
            return Unauthorized(new ApiErrorResponse(
                "UNAUTHENTICATED",
                "An active System Admin account is required."));
        }
        if (request is null || string.IsNullOrEmpty(request.CurrentPassword)
            || string.IsNullOrEmpty(request.NewPassword))
        {
            return BadRequest(new ApiErrorResponse(
                "INVALID_PASSWORD_CHANGE",
                "Current and new passwords are required."));
        }

        await using var transaction = await _context.Database.BeginTransactionAsync();
        var result = await _userManager.ChangePasswordAsync(
            admin,
            request.CurrentPassword,
            request.NewPassword);
        if (!result.Succeeded)
        {
            await transaction.RollbackAsync();
            return BadRequest(new ApiErrorResponse(
                "PASSWORD_CHANGE_FAILED",
                "The current password is incorrect or the new password does not meet security requirements."));
        }

        admin.UpdatedAtUtc = DateTime.UtcNow;
        AddAudit(admin.Id, null, "SystemAdminPasswordChanged", "ApplicationUser", admin.Id);
        await _context.SaveChangesAsync();
        await transaction.CommitAsync();
        return NoContent();
    }

    private IQueryable<SystemAdminActivityResponse> QueryActivity(
        int? companyId,
        string? action,
        string? search,
        string? actorUserId,
        DateTime? fromUtc,
        DateTime? toUtc)
    {
        var query =
            from log in _context.AuditLogs.AsNoTracking()
            join actor in _context.Users.AsNoTracking() on log.ActorUserId equals actor.Id
            join company in _context.Companies.AsNoTracking()
                on log.CompanyId equals (int?)company.Id into companyGroup
            from company in companyGroup.DefaultIfEmpty()
            select new { log, actor, company };

        if (companyId.HasValue)
        {
            query = query.Where(item => item.log.CompanyId == companyId.Value);
        }
        if (!string.IsNullOrWhiteSpace(action))
        {
            query = query.Where(item => EF.Functions.ILike(item.log.Action, $"%{action.Trim()}%"));
        }
        if (!string.IsNullOrWhiteSpace(actorUserId))
        {
            query = query.Where(item => item.actor.Id == actorUserId);
        }
        if (fromUtc.HasValue)
        {
            query = query.Where(item => item.log.OccurredAtUtc >= fromUtc.Value);
        }
        if (toUtc.HasValue)
        {
            query = query.Where(item => item.log.OccurredAtUtc <= toUtc.Value);
        }
        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = $"%{search.Trim()}%";
            query = query.Where(item =>
                EF.Functions.ILike(item.actor.FullName, pattern)
                || (item.actor.Email != null && EF.Functions.ILike(item.actor.Email, pattern))
                || EF.Functions.ILike(item.log.Action, pattern)
                || EF.Functions.ILike(item.log.EntityType, pattern)
                || EF.Functions.ILike(item.log.EntityId, pattern)
                || (item.company != null && EF.Functions.ILike(item.company.Name, pattern)));
        }

        return query.Select(item => new SystemAdminActivityResponse(
            item.log.Id,
            item.log.OccurredAtUtc,
            item.actor.FullName,
            item.actor.Email ?? string.Empty,
            item.log.Action,
            item.log.EntityType,
            item.log.EntityId,
            item.log.CompanyId,
            item.company == null ? null : item.company.Name,
            item.log.Details));
    }

    private async Task<ApplicationUser?> GetCurrentAdminAsync()
    {
        var userId = User.FindFirstValue("sub")
            ?? User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return null;
        }

        var user = await _context.Users
            .SingleOrDefaultAsync(candidate => candidate.Id == userId);
        return user is { IsActive: true, Role: "SystemAdmin" } ? user : null;
    }

    private void AddAudit(
        string actorId,
        int? companyId,
        string action,
        string entityType,
        string entityId)
    {
        _context.AuditLogs.Add(new AuditLog
        {
            ActorUserId = actorId,
            CompanyId = companyId,
            Action = action,
            EntityType = entityType,
            EntityId = entityId,
            OccurredAtUtc = DateTime.UtcNow
        });
    }

    private static SystemAdminUserResponse ToUserResponse(
        ApplicationUser user,
        string? companyName) =>
        new(
            user.Id,
            user.FullName,
            user.Email,
            user.CompanyId,
            companyName,
            user.IsActive,
            user.CreatedAtUtc);

    private static SystemAdminActivityResponse ToActivityResponse(
        SystemAdminActivityResponse item) =>
        item with
        {
            Details = item.Details is null
                ? null
                : RedactSensitiveDetails(item.Details)
        };

    private static string RedactSensitiveDetails(string details) =>
        SensitiveDetailRegex.Replace(details, "$1\"[redacted]\"");

    private static (int Page, int PageSize) NormalizePage(int page, int pageSize) =>
        (Math.Max(page, 1), Math.Clamp(pageSize, 1, MaximumPageSize));
}

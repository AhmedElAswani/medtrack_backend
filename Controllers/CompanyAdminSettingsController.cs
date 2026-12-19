using System.Security.Claims;
using MediTrack.Api.Contracts;
using MediTrack.Api.Contracts.CompanyAdmin;
using MediTrack.Api.Data;
using MediTrack.Api.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace MediTrack.Api.Controllers;

[ApiController]
[Route("api/company-admin")]
[Authorize(Policy = "CompanyAdmin")]
public sealed class CompanyAdminSettingsController : ControllerBase
{
    private static readonly string[] SupportedLanguages =
        ["English", "Arabic", "French"];
    private static readonly string[] SupportedReportFormats =
        ["PDF", "CSV", "Excel"];

    private readonly ApplicationDbContext _context;
    private readonly ILogger<CompanyAdminSettingsController> _logger;

    public CompanyAdminSettingsController(
        ApplicationDbContext context,
        ILogger<CompanyAdminSettingsController> logger)
    {
        _context = context;
        _logger = logger;
    }

    [HttpGet("company/profile")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(CompanyProfileResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> GetCompanyProfile()
    {
        var adminResult = await GetCompanyAdminAsync();
        if (adminResult.Value is not CompanyAdminIdentity admin)
        {
            return adminResult.Result!;
        }

        var company = await _context.Companies
            .AsNoTracking()
            .SingleOrDefaultAsync(candidate => candidate.Id == admin.CompanyId);
        return company == null
            ? CompanyNotFound()
            : Ok(ToProfileResponse(company));
    }

    [HttpPut("company/profile")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(CompanyProfileResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> UpdateCompanyProfile(
        [FromBody] UpdateCompanyProfileRequest? request)
    {
        if (request == null || (request.Name == null && request.TimeZoneId == null))
        {
            return InvalidProfile();
        }

        var name = request.Name?.Trim();
        if (request.Name != null
            && (string.IsNullOrWhiteSpace(name) || name.Length > 200))
        {
            return InvalidProfile();
        }

        var timeZoneId = request.TimeZoneId?.Trim();
        if (request.TimeZoneId != null
            && !IsSupportedTimeZone(timeZoneId))
        {
            return BadRequest(new ApiErrorResponse(
                "INVALID_COMPANY_TIME_ZONE",
                "TimeZoneId must identify a supported time zone."));
        }

        var adminResult = await GetCompanyAdminAsync();
        if (adminResult.Value is not CompanyAdminIdentity admin)
        {
            return adminResult.Result!;
        }

        var company = await _context.Companies
            .SingleOrDefaultAsync(candidate => candidate.Id == admin.CompanyId);
        if (company == null)
        {
            return CompanyNotFound();
        }

        if (name != null)
        {
            company.Name = name;
        }

        if (timeZoneId != null)
        {
            company.TimeZoneId = timeZoneId;
        }

        company.UpdatedAtUtc = DateTime.UtcNow;
        try
        {
            await _context.SaveChangesAsync();
            return Ok(ToProfileResponse(company));
        }
        catch (DbUpdateException exception)
        {
            _logger.LogError(
                exception,
                "Failed to update the profile for company {CompanyId}.",
                admin.CompanyId);
            return StatusCode(
                StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(
                    "COMPANY_PROFILE_UPDATE_FAILED",
                    "The company profile could not be updated."));
        }
    }

    [HttpGet("preferences")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(CompanyPreferenceResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> GetPreferences()
    {
        var adminResult = await GetCompanyAdminAsync();
        if (adminResult.Value is not CompanyAdminIdentity admin)
        {
            return adminResult.Result!;
        }

        var preference = await _context.CompanyPreferences
            .AsNoTracking()
            .SingleOrDefaultAsync(candidate =>
                candidate.CompanyId == admin.CompanyId
                && candidate.UserId == admin.UserId);
        return Ok(preference == null
            ? DefaultPreferences()
            : ToPreferenceResponse(preference));
    }

    [HttpPut("preferences")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(CompanyPreferenceResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> UpdatePreferences(
        [FromBody] UpdateCompanyPreferenceRequest? request)
    {
        if (request == null
            || (request.Language == null
                && request.ReportFormat == null
                && request.EmailNotifications == null
                && request.TaskNotifications == null))
        {
            return BadRequest(new ApiErrorResponse(
                "EMPTY_PREFERENCE_UPDATE",
                "At least one preference must be provided."));
        }

        var language = NormalizeOption(
            request.Language,
            SupportedLanguages);
        if (request.Language != null && language == null)
        {
            return BadRequest(new ApiErrorResponse(
                "INVALID_PREFERENCE_LANGUAGE",
                "Language must be English, Arabic, or French."));
        }

        var reportFormat = NormalizeOption(
            request.ReportFormat,
            SupportedReportFormats);
        if (request.ReportFormat != null && reportFormat == null)
        {
            return BadRequest(new ApiErrorResponse(
                "INVALID_PREFERENCE_REPORT_FORMAT",
                "ReportFormat must be PDF, CSV, or Excel."));
        }

        var adminResult = await GetCompanyAdminAsync();
        if (adminResult.Value is not CompanyAdminIdentity admin)
        {
            return adminResult.Result!;
        }

        var preference = await _context.CompanyPreferences
            .SingleOrDefaultAsync(candidate =>
                candidate.CompanyId == admin.CompanyId
                && candidate.UserId == admin.UserId);
        var now = DateTime.UtcNow;
        if (preference == null)
        {
            preference = new CompanyPreference
            {
                CompanyId = admin.CompanyId,
                UserId = admin.UserId,
                Language = "English",
                ReportFormat = "PDF",
                EmailNotifications = true,
                TaskNotifications = true,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };
            _context.CompanyPreferences.Add(preference);
        }

        if (language != null)
        {
            preference.Language = language;
        }

        if (reportFormat != null)
        {
            preference.ReportFormat = reportFormat;
        }

        if (request.EmailNotifications.HasValue)
        {
            preference.EmailNotifications = request.EmailNotifications.Value;
        }

        if (request.TaskNotifications.HasValue)
        {
            preference.TaskNotifications = request.TaskNotifications.Value;
        }

        preference.UpdatedAtUtc = now;
        try
        {
            await _context.SaveChangesAsync();
            return Ok(ToPreferenceResponse(preference));
        }
        catch (DbUpdateException exception)
        {
            _logger.LogError(
                exception,
                "Failed to update preferences for company admin {UserId}.",
                admin.UserId);
            return StatusCode(
                StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(
                    "PREFERENCE_UPDATE_FAILED",
                    "The preferences could not be updated."));
        }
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
            return StatusCode(
                StatusCodes.Status403Forbidden,
                new ApiErrorResponse(
                    "FORBIDDEN",
                    "A CompanyAdmin account is required."));
        }

        if (!user.CompanyId.HasValue)
        {
            return StatusCode(
                StatusCodes.Status403Forbidden,
                new ApiErrorResponse(
                    "COMPANY_ADMIN_COMPANY_REQUIRED",
                    "The CompanyAdmin must belong to a company."));
        }

        var company = await _context.Companies
            .AsNoTracking()
            .SingleOrDefaultAsync(candidate => candidate.Id == user.CompanyId.Value);
        if (company == null || !company.IsActive)
        {
            return StatusCode(
                StatusCodes.Status403Forbidden,
                new ApiErrorResponse(
                    "INACTIVE_COMPANY",
                    "The CompanyAdmin company is not active."));
        }

        return new CompanyAdminIdentity(user.Id, company.Id);
    }

    private static string? NormalizeOption(
        string? value,
        IReadOnlyList<string> supportedValues)
    {
        var normalizedValue = value?.Trim();
        return supportedValues.FirstOrDefault(candidate =>
            string.Equals(
                candidate,
                normalizedValue,
                StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsSupportedTimeZone(string? timeZoneId)
    {
        if (string.IsNullOrWhiteSpace(timeZoneId) || timeZoneId.Length > 64)
        {
            return false;
        }

        try
        {
            _ = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
            return true;
        }
        catch (TimeZoneNotFoundException)
        {
            return false;
        }
        catch (InvalidTimeZoneException)
        {
            return false;
        }
    }

    private static CompanyProfileResponse ToProfileResponse(Company company) =>
        new(company.Id, company.Name, company.TimeZoneId, company.IsActive);

    private static CompanyPreferenceResponse DefaultPreferences() =>
        new("English", "PDF", true, true);

    private static CompanyPreferenceResponse ToPreferenceResponse(
        CompanyPreference preference) =>
        new(
            preference.Language,
            preference.ReportFormat,
            preference.EmailNotifications,
            preference.TaskNotifications);

    private static BadRequestObjectResult InvalidProfile() =>
        new(new ApiErrorResponse(
            "INVALID_COMPANY_PROFILE",
            "Provide a non-empty company name, time zone, or both. Names are limited to 200 characters."));

    private static NotFoundObjectResult CompanyNotFound() =>
        new(new ApiErrorResponse(
            "COMPANY_NOT_FOUND",
            "The company was not found."));

    private sealed record CompanyAdminIdentity(string UserId, int CompanyId);
}

using System.Globalization;
using System.Security.Claims;
using MediTrack.Api.Contracts;
using MediTrack.Api.Contracts.SystemAdmin;
using MediTrack.Api.Data;
using MediTrack.Api.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MediTrack.Api.Controllers;

[ApiController]
[Route("api/system-admin/companies")]
[Authorize(Policy = "SystemAdmin")]
public sealed class SystemAdminController : ControllerBase
{
    private readonly ApplicationDbContext _context;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<SystemAdminController> _logger;

    public SystemAdminController(
        ApplicationDbContext context,
        UserManager<ApplicationUser> userManager,
        ILogger<SystemAdminController> logger)
    {
        _context = context;
        _userManager = userManager;
        _logger = logger;
    }

    [HttpPost]
    [Produces("application/json")]
    [ProducesResponseType(typeof(CreateCompanyResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> CreateCompany([FromBody] CreateCompanyRequest? request)
    {
        var validationError = ValidateRequest(request, out var companyName, out var timeZoneId, out var adminEmail, out var adminFullName);
        if (validationError != null)
        {
            return validationError;
        }

        var adminResult = await GetSystemAdminAsync();
        if (adminResult.Value is not SystemAdminIdentity admin)
        {
            return adminResult.Result!;
        }

        await using var transaction = await _context.Database.BeginTransactionAsync();
        try
        {
            await _context.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended({companyName.ToUpperInvariant()}, 0))");
            if (await _context.Companies.AnyAsync(candidate =>
                candidate.Name.ToUpper() == companyName.ToUpper()))
            {
                await transaction.RollbackAsync();
                return Conflict(new ApiErrorResponse(
                    "COMPANY_ALREADY_EXISTS",
                    "A company with this name already exists."));
            }

            var now = DateTime.UtcNow;
            var company = new Company
            {
                Name = companyName,
                TimeZoneId = timeZoneId,
                IsActive = true,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };
            _context.Companies.Add(company);
            await _context.SaveChangesAsync();

            var user = new ApplicationUser
            {
                UserName = adminEmail,
                Email = adminEmail,
                EmailConfirmed = true,
                FullName = adminFullName,
                CompanyId = company.Id,
                Role = "CompanyAdmin",
                IsActive = true,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };

            var createResult = await _userManager.CreateAsync(user, request!.AdminInitialPassword!);
            if (!createResult.Succeeded)
            {
                await transaction.RollbackAsync();
                return MapIdentityErrors(createResult);
            }

            await transaction.CommitAsync();

            return StatusCode(
                StatusCodes.Status201Created,
                new CreateCompanyResponse(
                    company.Id,
                    company.Name,
                    company.TimeZoneId,
                    user.Id,
                    user.Email!,
                    user.FullName));
        }
        catch (DbUpdateException exception)
        {
            await transaction.RollbackAsync();
            _context.ChangeTracker.Clear();
            var postgresException = FindPostgresException(exception);
            if (postgresException?.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                if (IsEmailUniqueConstraint(postgresException.ConstraintName))
                {
                    return EmailConflict();
                }
            }

            _logger.LogError(
                exception,
                "Failed to create Company and CompanyAdmin for SystemAdmin {UserId}.",
                admin.UserId);
            return OperationFailed();
        }
    }

    private static IActionResult? ValidateRequest(
        CreateCompanyRequest? request,
        out string companyName,
        out string timeZoneId,
        out string adminEmail,
        out string adminFullName)
    {
        companyName = string.Empty;
        timeZoneId = string.Empty;
        adminEmail = string.Empty;
        adminFullName = string.Empty;

        if (request == null)
        {
            return new BadRequestObjectResult(new ApiErrorResponse(
                "INVALID_REQUEST",
                "Request body is required."));
        }

        companyName = request.CompanyName?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(companyName)
            || companyName.Length < 2
            || companyName.Length > 200)
        {
            return new BadRequestObjectResult(new ApiErrorResponse(
                "INVALID_COMPANY_NAME",
                "Company name must be between 2 and 200 characters."));
        }

        timeZoneId = request.TimeZoneId?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(timeZoneId))
        {
            return new BadRequestObjectResult(new ApiErrorResponse(
                "INVALID_TIME_ZONE_ID",
                "Time zone ID is required."));
        }

        try
        {
            TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        }
        catch (TimeZoneNotFoundException)
        {
            return new BadRequestObjectResult(new ApiErrorResponse(
                "INVALID_TIME_ZONE_ID",
                "The specified time zone ID is not recognized."));
        }
        catch (InvalidTimeZoneException)
        {
            return new BadRequestObjectResult(new ApiErrorResponse(
                "INVALID_TIME_ZONE_ID",
                "The specified time zone ID is invalid."));
        }

        adminEmail = request.AdminEmail?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(adminEmail) || adminEmail.Length > 256)
        {
            return new BadRequestObjectResult(new ApiErrorResponse(
                "INVALID_ADMIN_EMAIL",
                "Admin email is required and must be at most 256 characters."));
        }

        if (!IsValidEmail(adminEmail))
        {
            return new BadRequestObjectResult(new ApiErrorResponse(
                "INVALID_ADMIN_EMAIL",
                "Admin email is not a valid email address."));
        }

        adminFullName = request.AdminFullName?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(adminFullName) || adminFullName.Length > 150)
        {
            return new BadRequestObjectResult(new ApiErrorResponse(
                "INVALID_ADMIN_FULL_NAME",
                "Admin full name is required and must be at most 150 characters."));
        }

        if (string.IsNullOrWhiteSpace(request.AdminInitialPassword))
        {
            return new BadRequestObjectResult(new ApiErrorResponse(
                "INVALID_ADMIN_PASSWORD",
                "Admin initial password is required."));
        }

        return null;
    }

    private static bool IsValidEmail(string email)
    {
        try
        {
            var addr = new System.Net.Mail.MailAddress(email);
            return addr.Address == email;
        }
        catch
        {
            return false;
        }
    }

    private async Task<ActionResult<SystemAdminIdentity>> GetSystemAdminAsync()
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

        if (user.Role != "SystemAdmin")
        {
            return StatusCode(StatusCodes.Status403Forbidden,
                new ApiErrorResponse(
                    "FORBIDDEN",
                    "A SystemAdmin account is required."));
        }

        return new SystemAdminIdentity(user.Id);
    }

    private static IActionResult MapIdentityErrors(IdentityResult result)
    {
        var errors = result.Errors.ToArray();
        if (errors.Any(error => error.Code is "DuplicateEmail" or "DuplicateUserName"))
        {
            return EmailConflict();
        }

        var message = string.Join(" ", errors.Select(error => error.Description));
        return new BadRequestObjectResult(new ApiErrorResponse(
            "IDENTITY_VALIDATION_FAILED",
            string.IsNullOrWhiteSpace(message)
                ? "The account did not pass Identity validation."
                : message));
    }

    private static PostgresException? FindPostgresException(Exception exception)
    {
        for (Exception? current = exception; current != null; current = current.InnerException)
        {
            if (current is Npgsql.PostgresException postgresException)
            {
                return postgresException;
            }
        }

        return null;
    }

    private static bool IsEmailUniqueConstraint(string? constraintName) =>
        constraintName is "EmailIndex" or "UserNameIndex";

    private static ConflictObjectResult EmailConflict() =>
        new(new ApiErrorResponse(
            "EMAIL_ALREADY_EXISTS",
            "An account with this email address already exists."));

    private IActionResult OperationFailed() =>
        StatusCode(
            StatusCodes.Status500InternalServerError,
            new ApiErrorResponse(
                "COMPANY_CREATION_FAILED",
                "The company and admin could not be created."));

    private sealed record SystemAdminIdentity(string UserId);
}
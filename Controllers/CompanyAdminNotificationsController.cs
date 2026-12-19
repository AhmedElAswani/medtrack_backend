using System.Security.Claims;
using MediTrack.Api.Contracts;
using MediTrack.Api.Contracts.CompanyAdmin;
using MediTrack.Api.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace MediTrack.Api.Controllers;

[ApiController]
[Route("api/company-admin/notifications")]
[Authorize(Policy = "CompanyAdmin")]
public sealed class CompanyAdminNotificationsController : ControllerBase
{
    private readonly ApplicationDbContext _context;

    public CompanyAdminNotificationsController(ApplicationDbContext context)
    {
        _context = context;
    }

    [HttpGet]
    [Produces("application/json")]
    [ProducesResponseType(typeof(CompanyNotificationPageResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> ListNotifications(
        [FromQuery] bool? unread = null,
        [FromQuery] string? category = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20)
    {
        if (page < 1 || pageSize is < 1 or > 100)
        {
            return BadRequest(new ApiErrorResponse(
                "INVALID_NOTIFICATION_PAGE",
                "Page must be positive and PageSize must be between 1 and 100."));
        }

        var normalizedCategory = category?.Trim().ToLowerInvariant();
        if (normalizedCategory != null
            && normalizedCategory is not ("system" or "tasks"))
        {
            return BadRequest(new ApiErrorResponse(
                "INVALID_NOTIFICATION_CATEGORY",
                "Category must be system or tasks."));
        }

        var adminResult = await GetCompanyAdminAsync();
        if (adminResult.Value is not CompanyAdminIdentity admin)
        {
            return adminResult.Result!;
        }

        var userNotifications = _context.CompanyNotifications
            .AsNoTracking()
            .Where(notification =>
                notification.CompanyId == admin.CompanyId
                && notification.UserId == admin.UserId);
        var unreadCount = await userNotifications.CountAsync(
            notification => !notification.IsRead);
        var filteredNotifications = userNotifications;
        if (unread == true)
        {
            filteredNotifications = filteredNotifications.Where(
                notification => !notification.IsRead);
        }

        if (normalizedCategory != null)
        {
            filteredNotifications = filteredNotifications.Where(
                notification => notification.Category == normalizedCategory);
        }

        var totalCount = await filteredNotifications.CountAsync();
        var items = await filteredNotifications
            .OrderByDescending(notification => notification.CreatedAtUtc)
            .ThenByDescending(notification => notification.Id)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(notification => new CompanyNotificationResponse(
                notification.Id,
                notification.Title,
                notification.Message,
                notification.Category,
                notification.IsRead,
                notification.CreatedAtUtc))
            .ToListAsync();

        return Ok(new CompanyNotificationPageResponse(
            items,
            unreadCount,
            page,
            pageSize,
            totalCount));
    }

    [HttpPost("{notificationId:int}/read")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> MarkRead(int notificationId)
    {
        if (notificationId <= 0)
        {
            return BadRequest(new ApiErrorResponse(
                "INVALID_NOTIFICATION_ID",
                "Notification ID must be a positive integer."));
        }

        var adminResult = await GetCompanyAdminAsync();
        if (adminResult.Value is not CompanyAdminIdentity admin)
        {
            return adminResult.Result!;
        }

        var notification = await _context.CompanyNotifications
            .SingleOrDefaultAsync(candidate =>
                candidate.Id == notificationId
                && candidate.CompanyId == admin.CompanyId
                && candidate.UserId == admin.UserId);
        if (notification == null)
        {
            return NotFound(new ApiErrorResponse(
                "NOTIFICATION_NOT_FOUND",
                "Notification was not found."));
        }

        if (!notification.IsRead)
        {
            notification.IsRead = true;
            await _context.SaveChangesAsync();
        }

        return NoContent();
    }

    [HttpPost("read-all")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> MarkAllRead()
    {
        var adminResult = await GetCompanyAdminAsync();
        if (adminResult.Value is not CompanyAdminIdentity admin)
        {
            return adminResult.Result!;
        }

        await _context.CompanyNotifications
            .Where(notification =>
                notification.CompanyId == admin.CompanyId
                && notification.UserId == admin.UserId
                && !notification.IsRead)
            .ExecuteUpdateAsync(update => update
                .SetProperty(notification => notification.IsRead, true));

        return NoContent();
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

    private sealed record CompanyAdminIdentity(string UserId, int CompanyId);
}

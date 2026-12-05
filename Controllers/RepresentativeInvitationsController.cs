using System.Security.Claims;
using MediTrack.Api.Contracts;
using MediTrack.Api.Contracts.Invitations;
using MediTrack.Api.Data;
using MediTrack.Api.Models;
using MediTrack.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace MediTrack.Api.Controllers;

[ApiController]
[Route("api/invitations")]
[AllowAnonymous]
public sealed class RepresentativeInvitationsController(
    ApplicationDbContext context,
    UserManager<ApplicationUser> userManager) : ControllerBase
{
    [HttpPost("validate")]
    [ProducesResponseType(typeof(ValidateInvitationResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Validate(
        [FromBody] ValidateInvitationRequest? request)
    {
        Response.Headers.CacheControl = "no-store";
        var target = await FindValidInvitationAsync(request?.Token);
        if (target is null)
        {
            return InvalidInvitation();
        }

        var companyName = await context.Companies
            .AsNoTracking()
            .Where(company => company.Id == target.User.CompanyId)
            .Select(company => company.Name)
            .SingleOrDefaultAsync();
        if (companyName is null)
        {
            return InvalidInvitation();
        }

        return Ok(new ValidateInvitationResponse(
            target.User.FullName,
            companyName,
            target.ExpiresAtUtc));
    }

    [HttpPost("complete")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Complete(
        [FromBody] CompleteInvitationRequest? request)
    {
        Response.Headers.CacheControl = "no-store";
        if (string.IsNullOrWhiteSpace(request?.Password)
            || request.Password.Length > 256)
        {
            return BadRequest(new ApiErrorResponse(
                "INVALID_PASSWORD",
                "Enter a password that meets the account password requirements."));
        }

        if (!RepresentativeInvitationTokens.TryGetUserId(
                request.Token,
                out var userId))
        {
            return InvalidInvitation();
        }

        await using var transaction = await context.Database.BeginTransactionAsync();
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"""
            SELECT 1
            FROM "AspNetUsers"
            WHERE "Id" = {userId}
            FOR UPDATE
            """);

        var target = await FindValidInvitationAsync(request.Token);
        if (target is null)
        {
            await transaction.RollbackAsync();
            return InvalidInvitation();
        }

        var passwordResult = await userManager.AddPasswordAsync(
            target.User,
            request.Password);
        if (!passwordResult.Succeeded)
        {
            await transaction.RollbackAsync();
            return BadRequest(new ApiErrorResponse(
                "PASSWORD_POLICY",
                "Password does not meet the account password requirements."));
        }

        var now = DateTime.UtcNow;
        target.User.EmailConfirmed = true;
        target.User.IsActive = true;
        target.User.UpdatedAtUtc = now;
        target.Representative.IsActive = true;
        target.Representative.UpdatedAtUtc = now;

        var updateResult = await userManager.UpdateAsync(target.User);
        if (!updateResult.Succeeded)
        {
            await transaction.RollbackAsync();
            return StatusCode(
                StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(
                    "INVITATION_COMPLETION_FAILED",
                    "Account activation could not be completed."));
        }

        var tokenRemoval = await userManager.RemoveAuthenticationTokenAsync(
            target.User,
            RepresentativeInvitationTokens.Provider,
            RepresentativeInvitationTokens.Name);
        if (!tokenRemoval.Succeeded)
        {
            await transaction.RollbackAsync();
            return StatusCode(
                StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(
                    "INVITATION_COMPLETION_FAILED",
                    "Account activation could not be completed."));
        }

        await context.SaveChangesAsync();
        await transaction.CommitAsync();
        return NoContent();
    }

    private async Task<ValidInvitation?> FindValidInvitationAsync(string? token)
    {
        if (!RepresentativeInvitationTokens.TryGetUserId(token, out var userId))
        {
            return null;
        }

        var user = await context.Users.SingleOrDefaultAsync(candidate =>
            candidate.Id == userId
            && candidate.Role == "Representative"
            && candidate.CompanyId != null
            && !candidate.IsActive
            && !candidate.EmailConfirmed);
        if (user is null)
        {
            return null;
        }

        var profile = await context.Representatives.SingleOrDefaultAsync(
            candidate => candidate.UserId == user.Id
                && candidate.CompanyId == user.CompanyId
                && candidate.Role == "Representative"
                && !candidate.IsActive);
        if (profile is null)
        {
            return null;
        }

        var storedToken = await userManager.GetAuthenticationTokenAsync(
            user,
            RepresentativeInvitationTokens.Provider,
            RepresentativeInvitationTokens.Name);
        if (!RepresentativeInvitationTokens.Matches(
                token!,
                storedToken,
                DateTime.UtcNow,
                out var expiresAtUtc))
        {
            return null;
        }

        var companyIsActive = await context.Companies.AnyAsync(company =>
            company.Id == user.CompanyId && company.IsActive);
        return companyIsActive
            ? new ValidInvitation(user, profile, expiresAtUtc)
            : null;
    }

    private BadRequestObjectResult InvalidInvitation() =>
        BadRequest(new ApiErrorResponse(
            "INVALID_OR_EXPIRED_INVITATION",
            "This invitation is invalid, expired, or has already been used."));

    private sealed record ValidInvitation(
        ApplicationUser User,
        Representative Representative,
        DateTime ExpiresAtUtc);
}

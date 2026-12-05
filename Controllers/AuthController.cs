using System.Data;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using MediTrack.Api.Contracts.Auth;
using MediTrack.Api.Data;
using MediTrack.Api.Models;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.IdentityModel.Tokens;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using MediTrack.Api.Contracts;

namespace MediTrack.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public class AuthController : ControllerBase
{
    private const string RefreshTokenProvider = "MediTrack";
    private const string RefreshTokenName = "RefreshToken";
    private static readonly TimeSpan AccessTokenLifetime = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan RefreshTokenLifetime = TimeSpan.FromDays(30);

    private readonly UserManager<ApplicationUser> _userManager;
    private readonly IConfiguration _configuration;
    private readonly ApplicationDbContext _context;

    public AuthController(
        UserManager<ApplicationUser> userManager,
        IConfiguration configuration,
        ApplicationDbContext context)
    {
        _userManager = userManager;
        _configuration = configuration;
        _context = context;
    }

    [HttpPost("login")]
    [Microsoft.AspNetCore.Http.EndpointSummary("Log in")]
    [Microsoft.AspNetCore.Http.EndpointDescription("Authenticates an active, confirmed MediTrack user and returns a 15-minute access token with a rotating 30-day refresh token.")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(LoginResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(LoginErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> Login(LoginRequest request)
    {
        var user = await _userManager.FindByEmailAsync(request.Email);

        if (user == null)
            return Unauthorized(new { message = "Invalid email or password." });

        if (user.Role == "Representative" && !user.EmailConfirmed)
        {
            return StatusCode(
                StatusCodes.Status403Forbidden,
                new ApiErrorResponse(
                    "ACCOUNT_PENDING_ACTIVATION",
                    "Accept your invitation and set a password before signing in."));
        }

        if (!user.IsActive)
            return Unauthorized(new { message = "Invalid email or password." });

        if (!user.EmailConfirmed)
            return Unauthorized(new { message = "Invalid email or password." });

        if (await _userManager.IsLockedOutAsync(user))
            return Unauthorized(new { message = "Invalid email or password." });

        var validPassword = await _userManager.CheckPasswordAsync(
            user, request.Password);

        if (!validPassword)
        {
            await _userManager.AccessFailedAsync(user);
            return Unauthorized(new { message = "Invalid email or password." });
        }

        await _userManager.ResetAccessFailedCountAsync(user);

        return Ok(await CreateTokenPairAsync(user));
    }

    [AllowAnonymous]
    [HttpPost("refresh")]
    [Microsoft.AspNetCore.Http.EndpointSummary("Refresh the access and refresh tokens")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(LoginResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    public async Task<IActionResult> Refresh(
        [FromBody] RefreshTokenRequest? request)
    {
        if (!TryGetRefreshTokenUserId(request?.RefreshToken, out var userId))
        {
            return InvalidRefreshToken();
        }

        var user = await _userManager.FindByIdAsync(userId);
        if (user is null)
        {
            return InvalidRefreshToken();
        }

        await using var transaction = await _context.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted);
        await LockRefreshTokenAsync(user.Id);

        var storedToken = await GetStoredRefreshTokenAsync(user.Id);
        if (storedToken?.Value is null
            || !TryReadRefreshToken(storedToken.Value, out var storedHash, out var expiresAt)
            || !HashesMatch(storedHash, HashToken(request!.RefreshToken!))
            || expiresAt <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
        {
            await transaction.RollbackAsync();
            return InvalidRefreshToken();
        }

        if (!user.IsActive
            || !user.EmailConfirmed
            || await _userManager.IsLockedOutAsync(user))
        {
            var removal = await _userManager.RemoveAuthenticationTokenAsync(
                user,
                RefreshTokenProvider,
                RefreshTokenName);
            if (!removal.Succeeded)
            {
                await transaction.RollbackAsync();
                return StatusCode(
                    StatusCodes.Status500InternalServerError,
                    new ApiErrorResponse(
                        "REFRESH_TOKEN_REVOCATION_FAILED",
                        "The refresh token could not be revoked."));
            }

            await transaction.CommitAsync();
            return InvalidRefreshToken();
        }

        var tokenPair = await CreateTokenPairAsync(user);
        await transaction.CommitAsync();
        return Ok(tokenPair);
    }

    [AllowAnonymous]
    [HttpPost("logout")]
    [Microsoft.AspNetCore.Http.EndpointSummary("Revoke the current refresh token")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    public async Task<IActionResult> Logout(
        [FromBody] RefreshTokenRequest? request)
    {
        if (!TryGetRefreshTokenUserId(request?.RefreshToken, out var userId))
        {
            return NoContent();
        }

        var user = await _userManager.FindByIdAsync(userId);
        if (user is null)
        {
            return NoContent();
        }

        await using var transaction = await _context.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted);
        await LockRefreshTokenAsync(user.Id);

        var storedToken = await GetStoredRefreshTokenAsync(user.Id);
        if (storedToken?.Value is not null
            && TryReadRefreshToken(storedToken.Value, out var storedHash, out _)
            && HashesMatch(storedHash, HashToken(request!.RefreshToken!)))
        {
            var result = await _userManager.RemoveAuthenticationTokenAsync(
                user,
                RefreshTokenProvider,
                RefreshTokenName);
            if (!result.Succeeded)
            {
                await transaction.RollbackAsync();
                return StatusCode(
                    StatusCodes.Status500InternalServerError,
                    new ApiErrorResponse(
                        "LOGOUT_FAILED",
                        "The refresh token could not be revoked."));
            }
        }

        await transaction.CommitAsync();
        return NoContent();
    }

    [Authorize]
    [HttpGet("/api/me")]
    [Microsoft.AspNetCore.Http.EndpointSummary("Get the authenticated user")]
    [Microsoft.AspNetCore.Http.EndpointDescription("Returns the current authenticated user by the JWT subject claim.")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(CurrentUserResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Me()
    {
        var userId = User.FindFirstValue("sub")
            ?? User.FindFirstValue(ClaimTypes.NameIdentifier);

        if (string.IsNullOrWhiteSpace(userId))
        {
            return Unauthorized(new ApiErrorResponse(
                "UNAUTHENTICATED",
                "Authentication is required."));
        }

        var user = await _userManager.Users
            .AsNoTracking()
            .SingleOrDefaultAsync(candidate => candidate.Id == userId);

        if (user == null)
        {
            return NotFound(new ApiErrorResponse(
                "CURRENT_USER_NOT_FOUND",
                "The authenticated user could not be found."));
        }

        if (!user.IsActive)
        {
            return Unauthorized(new ApiErrorResponse(
                "INACTIVE_USER",
                "The authenticated user is inactive."));
        }

        return Ok(new CurrentUserResponse(
            user.Id,
            user.Email,
            user.FullName,
            user.Role,
            user.CompanyId,
            user.IsActive));
    }

    private async Task<LoginResponse> CreateTokenPairAsync(ApplicationUser user)
    {
        var refreshToken = $"{user.Id}.{WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(64))}";
        var refreshTokenExpiresAt = DateTimeOffset.UtcNow.Add(RefreshTokenLifetime);
        var storedValue =
            $"{HashToken(refreshToken)}|{refreshTokenExpiresAt.ToUnixTimeSeconds()}";
        var result = await _userManager.SetAuthenticationTokenAsync(
            user,
            RefreshTokenProvider,
            RefreshTokenName,
            storedValue);
        if (!result.Succeeded)
        {
            throw new InvalidOperationException(
                "The refresh token could not be persisted.");
        }

        var key = _configuration["Jwt:SigningKey"]
            ?? throw new InvalidOperationException("JWT SigningKey is missing.");
        var claims = new[]
        {
            new Claim(JwtRegisteredClaimNames.Sub, user.Id),
            new Claim(JwtRegisteredClaimNames.Email, user.Email!),
            new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
            new Claim(ClaimTypes.Role, user.Role)
        };
        var credentials = new SigningCredentials(
            new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)),
            SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken(
            issuer: "MediTrack.Api",
            audience: "MediTrack.Mobile",
            claims: claims,
            expires: DateTime.UtcNow.Add(AccessTokenLifetime),
            signingCredentials: credentials);

        return new LoginResponse(
            new JwtSecurityTokenHandler().WriteToken(token),
            "Bearer",
            (int)AccessTokenLifetime.TotalSeconds,
            refreshToken,
            (int)RefreshTokenLifetime.TotalSeconds);
    }

    private async System.Threading.Tasks.Task LockRefreshTokenAsync(string userId)
    {
        await _context.Database.ExecuteSqlInterpolatedAsync(
            $"""
            SELECT 1
            FROM "AspNetUserTokens"
            WHERE "UserId" = {userId}
              AND "LoginProvider" = {RefreshTokenProvider}
              AND "Name" = {RefreshTokenName}
            FOR UPDATE
            """);
    }

    private System.Threading.Tasks.Task<IdentityUserToken<string>?> GetStoredRefreshTokenAsync(
        string userId) =>
        _context.Set<IdentityUserToken<string>>()
            .AsNoTracking()
            .SingleOrDefaultAsync(token =>
                token.UserId == userId
                && token.LoginProvider == RefreshTokenProvider
                && token.Name == RefreshTokenName);

    private static bool TryGetRefreshTokenUserId(
        string? refreshToken,
        out string userId)
    {
        userId = string.Empty;
        if (string.IsNullOrWhiteSpace(refreshToken) || refreshToken.Length > 512)
        {
            return false;
        }

        var separator = refreshToken.LastIndexOf('.');
        if (separator <= 0 || separator == refreshToken.Length - 1)
        {
            return false;
        }

        userId = refreshToken[..separator];
        return true;
    }

    private static string HashToken(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static bool TryReadRefreshToken(
        string value,
        out string tokenHash,
        out long expiresAt)
    {
        tokenHash = string.Empty;
        expiresAt = 0;
        var separator = value.IndexOf('|');
        if (separator != 64
            || !long.TryParse(value[(separator + 1)..], out expiresAt))
        {
            return false;
        }

        tokenHash = value[..separator];
        return true;
    }

    private static bool HashesMatch(string storedHash, string actualHash) =>
        storedHash.Length == actualHash.Length
        && CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(storedHash),
            Encoding.ASCII.GetBytes(actualHash));

    private static UnauthorizedObjectResult InvalidRefreshToken() =>
        new(new ApiErrorResponse(
            "INVALID_REFRESH_TOKEN",
            "The refresh token is invalid or expired."));
}
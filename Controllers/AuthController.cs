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
        if (!string.IsNullOrWhiteSpace(request.TwoFactorCode)
            && !string.IsNullOrWhiteSpace(request.RecoveryCode))
        {
            return BadRequest(new ApiErrorResponse(
                "INVALID_TWO_FACTOR_REQUEST",
                "Provide an authenticator code or a recovery code, not both."));
        }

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

        if (user.TwoFactorEnabled)
        {
            if (string.IsNullOrWhiteSpace(request.TwoFactorCode)
                && string.IsNullOrWhiteSpace(request.RecoveryCode))
            {
                return Unauthorized(new ApiErrorResponse(
                    "TWO_FACTOR_REQUIRED",
                    "Enter an authenticator code or a recovery code."));
            }

            var validTwoFactorCode = !string.IsNullOrWhiteSpace(request.RecoveryCode)
                ? (await _userManager.RedeemTwoFactorRecoveryCodeAsync(
                    user,
                    request.RecoveryCode.Trim())).Succeeded
                : await _userManager.VerifyTwoFactorTokenAsync(
                    user,
                    TokenOptions.DefaultAuthenticatorProvider,
                    NormalizeAuthenticatorCode(request.TwoFactorCode!));
            if (!validTwoFactorCode)
            {
                await _userManager.AccessFailedAsync(user);
                return Unauthorized(new ApiErrorResponse(
                    "INVALID_TWO_FACTOR_CODE",
                    "The verification code is invalid."));
            }
        }
        else if (!string.IsNullOrWhiteSpace(request.TwoFactorCode)
            || !string.IsNullOrWhiteSpace(request.RecoveryCode))
        {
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
    [HttpPost("change-password")]
    [Microsoft.AspNetCore.Http.EndpointSummary("Change the authenticated user's password")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(LoginResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> ChangePassword(
        [FromBody] ChangePasswordRequest? request)
    {
        if (string.IsNullOrWhiteSpace(request?.CurrentPassword)
            || string.IsNullOrWhiteSpace(request.NewPassword))
        {
            return BadRequest(new ApiErrorResponse(
                "INVALID_PASSWORD_CHANGE",
                "CurrentPassword and NewPassword are required."));
        }

        var userResult = await GetAuthenticatedActiveUserAsync();
        if (userResult.Value is not ApplicationUser user)
        {
            return userResult.Result!;
        }

        await using var transaction = await _context.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted);
        await LockRefreshTokenAsync(user.Id);

        var changeResult = await _userManager.ChangePasswordAsync(
            user,
            request.CurrentPassword,
            request.NewPassword);
        if (!changeResult.Succeeded)
        {
            await transaction.RollbackAsync();
            return BadRequest(new ApiErrorResponse(
                "PASSWORD_CHANGE_FAILED",
                string.Join(" ", changeResult.Errors.Select(error => error.Description))));
        }

        var tokenPair = await CreateTokenPairAsync(user);
        await transaction.CommitAsync();
        return Ok(tokenPair);
    }

    [Authorize]
    [HttpPost("2fa/enroll")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(TwoFactorEnrollmentResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> EnrollTwoFactor()
    {
        var userResult = await GetAuthenticatedActiveUserAsync();
        if (userResult.Value is not ApplicationUser user)
        {
            return userResult.Result!;
        }

        if (user.TwoFactorEnabled)
        {
            return Conflict(new ApiErrorResponse(
                "TWO_FACTOR_ALREADY_ENABLED",
                "Two-factor authentication is already enabled."));
        }

        var secret = await _userManager.GetAuthenticatorKeyAsync(user);
        if (string.IsNullOrWhiteSpace(secret))
        {
            var resetResult = await _userManager.ResetAuthenticatorKeyAsync(user);
            if (!resetResult.Succeeded)
            {
                return StatusCode(
                    StatusCodes.Status500InternalServerError,
                    new ApiErrorResponse(
                        "TWO_FACTOR_ENROLLMENT_FAILED",
                        "An authenticator key could not be created."));
            }

            secret = await _userManager.GetAuthenticatorKeyAsync(user);
        }

        if (string.IsNullOrWhiteSpace(secret))
        {
            return StatusCode(
                StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(
                    "TWO_FACTOR_ENROLLMENT_FAILED",
                    "An authenticator key could not be created."));
        }

        var accountName = user.Email ?? user.UserName ?? user.Id;
        var label = Uri.EscapeDataString($"MedTrack:{accountName}");
        var issuer = Uri.EscapeDataString("MedTrack");
        var otpauthUri =
            $"otpauth://totp/{label}?secret={secret}&issuer={issuer}&digits=6";
        return Ok(new TwoFactorEnrollmentResponse(secret, otpauthUri));
    }

    [Authorize]
    [HttpPost("2fa/verify")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(TwoFactorRecoveryCodesResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> VerifyTwoFactor(
        [FromBody] TwoFactorCodeRequest? request)
    {
        if (string.IsNullOrWhiteSpace(request?.Code))
        {
            return BadRequest(new ApiErrorResponse(
                "INVALID_TWO_FACTOR_CODE",
                "An authenticator code is required."));
        }

        var userResult = await GetAuthenticatedActiveUserAsync();
        if (userResult.Value is not ApplicationUser user)
        {
            return userResult.Result!;
        }

        if (user.TwoFactorEnabled)
        {
            return Conflict(new ApiErrorResponse(
                "TWO_FACTOR_ALREADY_ENABLED",
                "Two-factor authentication is already enabled."));
        }

        await using var transaction = await _context.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted);
        var validCode = await _userManager.VerifyTwoFactorTokenAsync(
            user,
            TokenOptions.DefaultAuthenticatorProvider,
            NormalizeAuthenticatorCode(request.Code));
        if (!validCode)
        {
            await transaction.RollbackAsync();
            return Unauthorized(new ApiErrorResponse(
                "INVALID_TWO_FACTOR_CODE",
                "The authenticator code is invalid."));
        }

        var enableResult = await _userManager.SetTwoFactorEnabledAsync(user, true);
        if (!enableResult.Succeeded)
        {
            await transaction.RollbackAsync();
            return StatusCode(
                StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(
                    "TWO_FACTOR_ENABLE_FAILED",
                    "Two-factor authentication could not be enabled."));
        }

        var recoveryCodes = await _userManager.GenerateNewTwoFactorRecoveryCodesAsync(
            user,
            10);
        if (recoveryCodes == null)
        {
            await transaction.RollbackAsync();
            return StatusCode(
                StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(
                    "RECOVERY_CODES_GENERATION_FAILED",
                    "Recovery codes could not be generated."));
        }

        await transaction.CommitAsync();
        return Ok(new TwoFactorRecoveryCodesResponse(recoveryCodes.ToArray()));
    }

    [Authorize]
    [HttpPost("2fa/recovery-codes/regenerate")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(TwoFactorRecoveryCodesResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> RegenerateTwoFactorRecoveryCodes(
        [FromBody] TwoFactorCodeRequest? request)
    {
        if (string.IsNullOrWhiteSpace(request?.Code))
        {
            return BadRequest(new ApiErrorResponse(
                "INVALID_TWO_FACTOR_CODE",
                "An authenticator code is required."));
        }

        var userResult = await GetAuthenticatedActiveUserAsync();
        if (userResult.Value is not ApplicationUser user)
        {
            return userResult.Result!;
        }

        if (!user.TwoFactorEnabled)
        {
            return Conflict(new ApiErrorResponse(
                "TWO_FACTOR_NOT_ENABLED",
                "Two-factor authentication is not enabled."));
        }

        if (!await VerifyAuthenticatorCodeAsync(user, request.Code))
        {
            return Unauthorized(new ApiErrorResponse(
                "INVALID_TWO_FACTOR_CODE",
                "The authenticator code is invalid."));
        }

        var recoveryCodes = await _userManager.GenerateNewTwoFactorRecoveryCodesAsync(
            user,
            10);
        return recoveryCodes == null
            ? StatusCode(
                StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(
                    "RECOVERY_CODES_GENERATION_FAILED",
                    "Recovery codes could not be generated."))
            : Ok(new TwoFactorRecoveryCodesResponse(recoveryCodes.ToArray()));
    }

    [Authorize]
    [HttpPost("2fa/disable")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> DisableTwoFactor(
        [FromBody] TwoFactorCodeRequest? request)
    {
        if (string.IsNullOrWhiteSpace(request?.Code))
        {
            return BadRequest(new ApiErrorResponse(
                "INVALID_TWO_FACTOR_CODE",
                "An authenticator or recovery code is required."));
        }

        var userResult = await GetAuthenticatedActiveUserAsync();
        if (userResult.Value is not ApplicationUser user)
        {
            return userResult.Result!;
        }

        if (!user.TwoFactorEnabled)
        {
            return Conflict(new ApiErrorResponse(
                "TWO_FACTOR_NOT_ENABLED",
                "Two-factor authentication is not enabled."));
        }

        await using var transaction = await _context.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted);
        var normalizedCode = NormalizeAuthenticatorCode(request.Code);
        var validCode = await _userManager.VerifyTwoFactorTokenAsync(
            user,
            TokenOptions.DefaultAuthenticatorProvider,
            normalizedCode);
        if (!validCode)
        {
            validCode = (await _userManager.RedeemTwoFactorRecoveryCodeAsync(
                user,
                request.Code.Trim())).Succeeded;
        }

        if (!validCode)
        {
            await transaction.RollbackAsync();
            return Unauthorized(new ApiErrorResponse(
                "INVALID_TWO_FACTOR_CODE",
                "The verification code is invalid."));
        }

        var disableResult = await _userManager.SetTwoFactorEnabledAsync(user, false);
        if (!disableResult.Succeeded)
        {
            await transaction.RollbackAsync();
            return StatusCode(
                StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(
                    "TWO_FACTOR_DISABLE_FAILED",
                    "Two-factor authentication could not be disabled."));
        }

        var resetResult = await _userManager.ResetAuthenticatorKeyAsync(user);
        if (!resetResult.Succeeded)
        {
            await transaction.RollbackAsync();
            return StatusCode(
                StatusCodes.Status500InternalServerError,
                new ApiErrorResponse(
                    "TWO_FACTOR_DISABLE_FAILED",
                    "The authenticator key could not be reset."));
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
            user.IsActive,
            user.TwoFactorEnabled));
    }

    private async Task<ActionResult<ApplicationUser>>
        GetAuthenticatedActiveUserAsync()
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
            .SingleOrDefaultAsync(candidate => candidate.Id == userId);
        if (user == null || !user.IsActive)
        {
            return Unauthorized(new ApiErrorResponse(
                "UNAUTHENTICATED",
                "Authentication is required."));
        }

        return user;
    }

    private async Task<bool> VerifyAuthenticatorCodeAsync(
        ApplicationUser user,
        string code) =>
        await _userManager.VerifyTwoFactorTokenAsync(
            user,
            TokenOptions.DefaultAuthenticatorProvider,
            NormalizeAuthenticatorCode(code));

    private static string NormalizeAuthenticatorCode(string code) =>
        new(code.Where(character =>
            character is >= '0' and <= '9').ToArray());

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
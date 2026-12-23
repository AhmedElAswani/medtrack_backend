using System.Net;
using System.Text;
using MediTrack.Api.Data;
using MediTrack.Api.Models;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

namespace MediTrack.Api.Services;

internal static class DevelopmentDemoDatabaseGuard
{
    internal static void Validate(
        ApplicationDbContext context,
        IHostEnvironment environment)
    {
        if (!environment.IsDevelopment())
        {
            throw new InvalidOperationException(
                "Development demo operations are only available in Development.");
        }

        var connection = new NpgsqlConnectionStringBuilder(
            context.Database.GetConnectionString());
        var isLoopback = string.Equals(
            connection.Host,
            "localhost",
            StringComparison.OrdinalIgnoreCase)
            || (IPAddress.TryParse(connection.Host, out var address)
                && IPAddress.IsLoopback(address));
        if (!isLoopback
            || connection.Port != 5434
            || !string.Equals(
                connection.Database,
                "medtrack_local_dev_20261204",
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Development demo operations are restricted to the existing local database.");
        }
    }
}

public sealed class DevelopmentDemoAccountVerifier(
    ApplicationDbContext context,
    UserManager<ApplicationUser> userManager,
    IPasswordHasher<ApplicationUser> passwordHasher,
    IConfiguration configuration,
    IHostEnvironment environment)
{
    private static readonly (string Name, string Role)[] Accounts =
    [
        ("SystemAdmin", "SystemAdmin"),
        ("CompanyAdmin", "CompanyAdmin"),
        ("RepresentativeOne", "Representative"),
        ("RepresentativeTwo", "Representative")
    ];

    public async System.Threading.Tasks.Task VerifyAsync(
        CancellationToken cancellationToken = default)
    {
        DevelopmentDemoDatabaseGuard.Validate(context, environment);
        if ((await context.Database.GetPendingMigrationsAsync(cancellationToken)).Any())
        {
            throw new InvalidOperationException(
                "Apply all migrations before verifying Development demo accounts.");
        }

        var jwtKey = configuration["Jwt:SigningKey"];
        var jwtSigningConfigured = false;
        if (!string.IsNullOrWhiteSpace(jwtKey))
        {
            var signingKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey));
            _ = new SigningCredentials(signingKey, SecurityAlgorithms.HmacSha256);
            jwtSigningConfigured = true;
        }

        Console.WriteLine($"JWT signing configuration usable: {jwtSigningConfigured}.");
        foreach (var (name, expectedRole) in Accounts)
        {
            var roleUsers = context.Users
                .AsNoTracking()
                .Where(user => user.Role == expectedRole);
            var roleCount = await roleUsers.CountAsync(cancellationToken);
            var activeRoleCount = await roleUsers.CountAsync(
                user => user.IsActive,
                cancellationToken);
            var confirmedRoleCount = await roleUsers.CountAsync(
                user => user.EmailConfirmed,
                cancellationToken);
            var email = configuration[$"DemoAccounts:{name}:Email"];
            var password = configuration[$"DemoAccounts:{name}:Password"];
            if (string.IsNullOrWhiteSpace(email)
                || string.IsNullOrWhiteSpace(password))
            {
                Console.WriteLine(
                    $"{name}: credentials configured=false; database role count={roleCount}; "
                    + $"active={activeRoleCount}; confirmed={confirmedRoleCount}.");
                continue;
            }

            var user = await userManager.FindByEmailAsync(email);
            if (user is null)
            {
                var roleUsersWithHashes = await roleUsers
                    .AsNoTracking()
                    .Where(candidate => candidate.PasswordHash != null)
                    .ToListAsync(cancellationToken);
                var passwordMatches = roleUsersWithHashes.Count(candidate =>
                {
                    var result = passwordHasher.VerifyHashedPassword(
                        candidate,
                        candidate.PasswordHash!,
                        password);
                    return result is PasswordVerificationResult.Success
                        or PasswordVerificationResult.SuccessRehashNeeded;
                });
                Console.WriteLine(
                    $"{name}: configured account found=false; database role count={roleCount}; "
                    + $"active={activeRoleCount}; confirmed={confirmedRoleCount}; "
                    + $"same-role password hash matches={passwordMatches}.");
                continue;
            }

            var hashStatus = user.PasswordHash is null
                ? PasswordVerificationResult.Failed
                : passwordHasher.VerifyHashedPassword(
                    user,
                    user.PasswordHash,
                    password);
            var companyRelationshipValid = user.Role == "SystemAdmin"
                ? !user.CompanyId.HasValue
                : user.CompanyId.HasValue
                    && await context.Companies.AnyAsync(
                        company =>
                            company.Id == user.CompanyId.Value
                            && company.IsActive,
                        cancellationToken);
            var representativeProfileMatches = true;
            if (user.Role == "Representative")
            {
                representativeProfileMatches = await context.Representatives
                    .AnyAsync(representative =>
                        representative.UserId == user.Id
                        && representative.CompanyId == user.CompanyId
                        && representative.Role == "Representative"
                        && representative.IsActive,
                        cancellationToken);
            }

            var isLockedOut = await userManager.IsLockedOutAsync(user);
            Console.WriteLine(
                $"{name}: account found=true; password match="
                    + $"{hashStatus is PasswordVerificationResult.Success or PasswordVerificationResult.SuccessRehashNeeded}; "
                    + $"role matches={user.Role == expectedRole}; active={user.IsActive}; "
                    + $"email confirmed={user.EmailConfirmed}; locked out={isLockedOut}; "
                    + $"company relationship valid={companyRelationshipValid}; representative profile valid="
                    + $"{representativeProfileMatches}; 2FA enabled={user.TwoFactorEnabled}; "
                    + $"failed attempts={user.AccessFailedCount}.");
        }
    }
}

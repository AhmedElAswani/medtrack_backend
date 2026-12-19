using System.Collections.Concurrent;
using System.Data.Common;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Security.Claims;
using MediTrack.Api.Contracts;
using MediTrack.Api.Contracts.Auth;
using MediTrack.Api.Contracts.CompanyAdmin;
using MediTrack.Api.Contracts.Invitations;
using MediTrack.Api.Controllers;
using MediTrack.Api.Data;
using MediTrack.Api.Models;
using MediTrack.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace MediTrack.Api.Tests;

public sealed class CompanyAdminRepresentativeManagementTests
{
    [Fact]
    public async Task LoginRequiresAValidAuthenticatorCodeWhenTwoFactorIsEnabled()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        await using var admin = CreateAdminSession(scenario);
        var user = await admin.UserManager.FindByIdAsync(scenario.CreatorId);
        Assert.NotNull(user);
        const string password = "CompanyAdminPassword123";
        Assert.True((await admin.UserManager.AddPasswordAsync(user, password)).Succeeded);
        Assert.True((await admin.UserManager.ResetAuthenticatorKeyAsync(user)).Succeeded);
        Assert.True((await admin.UserManager.SetTwoFactorEnabledAsync(user, true)).Succeeded);
        var auth = CreateAuthController(admin, scenario.CreatorId);

        var challenge = await auth.Login(new LoginRequest(user.Email!, password));

        Assert.Equal(
            "TWO_FACTOR_REQUIRED",
            Assert.IsType<ApiErrorResponse>(
                Assert.IsType<UnauthorizedObjectResult>(challenge).Value).Code);

        var code = await admin.UserManager.GenerateTwoFactorTokenAsync(
            user,
            TokenOptions.DefaultAuthenticatorProvider);
        var login = await auth.Login(new LoginRequest(
            user.Email!,
            password,
            TwoFactorCode: code));

        Assert.IsType<LoginResponse>(Assert.IsType<OkObjectResult>(login).Value);
    }

    [Fact]
    public async Task RecoveryCodesAreSingleUseDuringLogin()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        await using var admin = CreateAdminSession(scenario);
        var user = await admin.UserManager.FindByIdAsync(scenario.CreatorId);
        Assert.NotNull(user);
        const string password = "CompanyAdminPassword123";
        Assert.True((await admin.UserManager.AddPasswordAsync(user, password)).Succeeded);
        Assert.True((await admin.UserManager.ResetAuthenticatorKeyAsync(user)).Succeeded);
        Assert.True((await admin.UserManager.SetTwoFactorEnabledAsync(user, true)).Succeeded);
        var codes = await admin.UserManager.GenerateNewTwoFactorRecoveryCodesAsync(
            user,
            10);
        Assert.NotNull(codes);
        var auth = CreateAuthController(admin, scenario.CreatorId);
        var request = new LoginRequest(
            user.Email!,
            password,
            RecoveryCode: codes.First());

        Assert.IsType<LoginResponse>(
            Assert.IsType<OkObjectResult>(await auth.Login(request)).Value);
        Assert.Equal(
            StatusCodes.Status401Unauthorized,
            Assert.IsType<UnauthorizedObjectResult>(
                await auth.Login(request)).StatusCode);
    }

    [Fact]
    public async Task PasswordChangeValidatesCurrentPasswordAndReturnsRotatedSession()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        await using var admin = CreateAdminSession(scenario);
        var user = await admin.UserManager.FindByIdAsync(scenario.CreatorId);
        Assert.NotNull(user);
        const string currentPassword = "CompanyAdminPassword123";
        const string newPassword = "CompanyAdminReplacement123";
        Assert.True(
            (await admin.UserManager.AddPasswordAsync(user, currentPassword)).Succeeded);
        var auth = CreateAuthController(admin, scenario.CreatorId);

        var changed = await auth.ChangePassword(new ChangePasswordRequest(
            currentPassword,
            newPassword));

        Assert.IsType<LoginResponse>(Assert.IsType<OkObjectResult>(changed).Value);
        Assert.Equal(
            StatusCodes.Status401Unauthorized,
            Assert.IsType<UnauthorizedObjectResult>(
                await auth.Login(new LoginRequest(user.Email!, currentPassword)))
                .StatusCode);
        Assert.IsType<LoginResponse>(
            Assert.IsType<OkObjectResult>(
                await auth.Login(new LoginRequest(user.Email!, newPassword))).Value);
    }

    [Fact]
    public async Task ListReturnsActiveAndInactiveRepresentativesFromTheAdminsCompany()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        await using var admin = CreateAdminSession(scenario);
        var foreignRepresentativeId = await CreateForeignRepresentativeAsync(scenario);

        await using (var db = scenario.CreateDbContext())
        {
            var inactiveUser = await db.Users.SingleAsync(
                user => user.Id == scenario.SecondaryRepresentativeId);
            var inactiveProfile = await db.Representatives.SingleAsync(
                representative => representative.UserId == scenario.SecondaryRepresentativeId);
            inactiveUser.IsActive = false;
            inactiveProfile.IsActive = false;
            await db.SaveChangesAsync();
        }

        var result = await admin.Controller.ListRepresentatives();

        var response = Assert.IsType<OkObjectResult>(result);
        var representatives = Assert.IsAssignableFrom<IEnumerable<CompanyAdminRepresentativeResponse>>(
            response.Value);
        var representativeRecords = representatives.ToArray();
        Assert.Equal(2, representativeRecords.Length);
        var activeRepresentative = Assert.Single(
            representativeRecords,
            candidate => candidate.UserId == scenario.RepresentativeId);
        Assert.True(activeRepresentative.IsActive);
        var inactiveRepresentative = Assert.Single(
            representativeRecords,
            candidate => candidate.UserId == scenario.SecondaryRepresentativeId);
        Assert.False(inactiveRepresentative.IsActive);
        Assert.DoesNotContain(representatives, candidate => candidate.UserId == foreignRepresentativeId);
    }

    [Fact]
    public async Task ListReturnsInactiveRepresentativesWhenNoActiveRepresentativesRemain()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        await using var admin = CreateAdminSession(scenario);

        await using (var db = scenario.CreateDbContext())
        {
            var users = await db.Users
                .Where(user => user.Id == scenario.RepresentativeId
                    || user.Id == scenario.SecondaryRepresentativeId)
                .ToListAsync();
            var profiles = await db.Representatives
                .Where(representative => representative.CompanyId == scenario.CompanyId)
                .ToListAsync();
            foreach (var user in users)
            {
                user.IsActive = false;
            }

            foreach (var profile in profiles)
            {
                profile.IsActive = false;
            }

            await db.SaveChangesAsync();
        }

        var result = await admin.Controller.ListRepresentatives();

        var response = Assert.IsType<OkObjectResult>(result);
        var representatives = Assert.IsAssignableFrom<IEnumerable<CompanyAdminRepresentativeResponse>>(
            response.Value);
        Assert.Equal(2, representatives.Count());
        Assert.All(representatives, representative => Assert.False(representative.IsActive));
    }

    [Fact]
    public async Task ListRejectsARequestWithoutAnAuthenticatedUser()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        await using var session = CreateAdminSession(scenario, userId: "");

        var result = await session.Controller.ListRepresentatives();

        var response = Assert.IsType<UnauthorizedObjectResult>(result);
        Assert.Equal(
            "UNAUTHENTICATED",
            Assert.IsType<ApiErrorResponse>(response.Value).Code);
    }

    [Fact]
    public async Task RepresentativeCannotListCompanyRepresentatives()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        await using var session = CreateAdminSession(
            scenario,
            userId: scenario.RepresentativeId,
            roleClaim: "Representative");

        var result = await session.Controller.ListRepresentatives();

        var response = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status403Forbidden, response.StatusCode);
        Assert.Equal("FORBIDDEN", Assert.IsType<ApiErrorResponse>(response.Value).Code);
    }

    [Fact]
    public async Task ListRejectsAnInactiveCompanyAdmin()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        await scenario.SetUserActiveAsync(scenario.CreatorId, false);
        await using var admin = CreateAdminSession(scenario);

        var result = await admin.Controller.ListRepresentatives();

        var response = Assert.IsType<UnauthorizedObjectResult>(result);
        Assert.Equal("INACTIVE_USER", Assert.IsType<ApiErrorResponse>(response.Value).Code);
    }

    [Fact]
    public async Task ListRejectsAnInactiveCompany()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        await scenario.SetCompanyActiveAsync(false);
        await using var admin = CreateAdminSession(scenario);

        var result = await admin.Controller.ListRepresentatives();

        var response = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status403Forbidden, response.StatusCode);
        Assert.Equal("INACTIVE_COMPANY", Assert.IsType<ApiErrorResponse>(response.Value).Code);
    }

    [Fact]
    public async Task CompanyAdminCannotBePersistedWithoutACompany()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        await using (var db = scenario.CreateDbContext())
        {
            var adminUser = await db.Users.SingleAsync(user => user.Id == scenario.CreatorId);
            adminUser.CompanyId = null;
            var exception = await Assert.ThrowsAsync<DbUpdateException>(
                () => db.SaveChangesAsync());
            var postgresException = Assert.IsType<PostgresException>(
                exception.InnerException);
            Assert.Equal(PostgresErrorCodes.CheckViolation, postgresException.SqlState);
            Assert.Equal(
                "CK_AspNetUsers_Role_CompanyId",
                postgresException.ConstraintName);
        }
    }

    [Fact]
    public void ListEndpointDeclaresCompanyAdminOpenApiMetadata()
    {
        var controllerType = typeof(CompanyAdminRepresentativesController);
        var authorize = controllerType.GetCustomAttribute<AuthorizeAttribute>();
        var route = controllerType.GetCustomAttribute<RouteAttribute>();
        var action = controllerType.GetMethod(nameof(CompanyAdminRepresentativesController.ListRepresentatives));

        Assert.Equal("CompanyAdmin", authorize?.Policy);
        Assert.Equal("api/company-admin/representatives", route?.Template);
        Assert.NotNull(action?.GetCustomAttribute<HttpGetAttribute>());
        var responses = action!.GetCustomAttributes<ProducesResponseTypeAttribute>();
        Assert.Contains(
            responses,
            response => response.StatusCode == StatusCodes.Status200OK
                && response.Type == typeof(IReadOnlyList<CompanyAdminRepresentativeResponse>));
        Assert.Contains(responses, response => response.StatusCode == StatusCodes.Status401Unauthorized);
        Assert.Contains(responses, response => response.StatusCode == StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task AddCreatesPendingRepresentativeAndStoresOnlyInvitationHash()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        await using var admin = CreateAdminSession(scenario);
        var uniqueId = Guid.NewGuid().ToString("N");

        var result = await admin.Controller.AddRepresentative(
            new AddRepresentativeRequest(
                $"  new-representative-{uniqueId}@example.test ",
                "  New Representative ",
                " 555-0101 ",
                $" EMP-{uniqueId} "));

        var response = Assert.IsType<RepresentativeInvitationResponse>(
            Assert.IsType<ObjectResult>(result).Value);
        Assert.Equal(StatusCodes.Status201Created, Assert.IsType<ObjectResult>(result).StatusCode);
        Assert.Equal($"new-representative-{uniqueId}@example.test", response.Email);
        Assert.Equal("New Representative", response.FullName);
        Assert.Equal("555-0101", response.PhoneNumber);
        Assert.Equal($"EMP-{uniqueId}", response.EmployeeCode);
        Assert.False(response.IsActive);
        Assert.True(response.IsInvitationPending);
        Assert.Equal("manualRequired", response.DeliveryStatus);
        Assert.Null(response.ManualInvitationUrl);

        admin.Context.ChangeTracker.Clear();
        var user = await admin.Context.Users.SingleAsync(candidate => candidate.Id == response.UserId);
        var profile = await admin.Context.Representatives.SingleAsync(
            candidate => candidate.UserId == response.UserId);
        Assert.Equal("Representative", user.Role);
        Assert.Equal("Representative", profile.Role);
        Assert.Equal(scenario.CompanyId, user.CompanyId);
        Assert.Equal(scenario.CompanyId, profile.CompanyId);
        Assert.False(user.IsActive);
        Assert.False(profile.IsActive);
        Assert.False(user.EmailConfirmed);
        Assert.Null(user.PasswordHash);
        var storedInvitation = await admin.UserManager.GetAuthenticationTokenAsync(
            user,
            RepresentativeInvitationTokens.Provider,
            RepresentativeInvitationTokens.Name);
        Assert.NotNull(storedInvitation);
        Assert.Matches("^[A-F0-9]{64}\\|[0-9]+$", storedInvitation);
    }

    [Fact]
    public async Task AddRejectsDuplicateEmailAndEmployeeCode()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        await using var admin = CreateAdminSession(scenario);
        var existingEmail = await admin.Context.Users
            .Where(user => user.Id == scenario.RepresentativeId)
            .Select(user => user.Email)
            .SingleAsync();
        var uniqueId = Guid.NewGuid().ToString("N");

        var duplicateEmail = await admin.Controller.AddRepresentative(
            new AddRepresentativeRequest(
                existingEmail,
                "Duplicate Email",
                null,
                null));
        AssertConflict(duplicateEmail, "EMAIL_ALREADY_EXISTS");

        var first = await admin.Controller.AddRepresentative(
            new AddRepresentativeRequest(
                $"first-code-{uniqueId}@example.test",
                "First Code",
                null,
                $"EMP-{uniqueId}"));
        Assert.Equal(StatusCodes.Status201Created, Assert.IsType<ObjectResult>(first).StatusCode);

        var duplicateCode = await admin.Controller.AddRepresentative(
            new AddRepresentativeRequest(
                $"second-code-{uniqueId}@example.test",
                "Second Code",
                null,
                $"EMP-{uniqueId}"));
        AssertConflict(duplicateCode, "EMPLOYEE_CODE_ALREADY_EXISTS");
    }

    [Fact]
    public async Task AddRejectsMalformedEmail()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        await using var admin = CreateAdminSession(scenario);

        var result = await admin.Controller.AddRepresentative(
            new AddRepresentativeRequest(
                "not-an-email",
                "Invalid Email",
                null,
                null));

        AssertBadRequest(result, "INVALID_EMAIL");
        Assert.False(await admin.Context.Users.AnyAsync(
            user => user.Email == "not-an-email"));
    }

    [Fact]
    public async Task InvitationCanBeValidatedUsedOnceAndActivatesLogin()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        await using var admin = CreateAdminSession(scenario);
        var email = $"invite-{Guid.NewGuid():N}@example.test";
        var created = await admin.Controller.AddRepresentative(
            new AddRepresentativeRequest(email, "Invited Representative", null, null));
        var invitation = Assert.IsType<RepresentativeInvitationResponse>(
            Assert.IsType<ObjectResult>(created).Value);
        Assert.NotNull(invitation.ManualInvitationUrl);

        var token = new Uri(invitation.ManualInvitationUrl!).Fragment[1..];
        var publicController = new RepresentativeInvitationsController(
            admin.Context,
            admin.UserManager)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            }
        };
        var auth = new AuthController(
            admin.UserManager,
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Jwt:SigningKey"] = new string('k', 64)
                })
                .Build(),
            admin.Context)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            }
        };
        var pendingLogin = await auth.Login(new LoginRequest(email, "not-yet-set"));
        Assert.Equal(
            StatusCodes.Status403Forbidden,
            Assert.IsType<ObjectResult>(pendingLogin).StatusCode);
        Assert.Equal(
            "ACCOUNT_PENDING_ACTIVATION",
            Assert.IsType<ApiErrorResponse>(
                Assert.IsType<ObjectResult>(pendingLogin).Value).Code);
        AssertConflict(
            await admin.Controller.ActivateRepresentative(invitation.UserId),
            "INVITATION_PENDING");

        var validation = await publicController.Validate(
            new ValidateInvitationRequest(token));
        Assert.Equal(
            "Invited Representative",
            Assert.IsType<ValidateInvitationResponse>(
                Assert.IsType<OkObjectResult>(validation).Value).FullName);

        const string password = "RepresentativeSetupPass123";
        var completion = await publicController.Complete(
            new CompleteInvitationRequest(token, password));
        Assert.IsType<NoContentResult>(completion);

        admin.Context.ChangeTracker.Clear();
        var user = await admin.Context.Users.SingleAsync(
            candidate => candidate.Id == invitation.UserId);
        var profile = await admin.Context.Representatives.SingleAsync(
            candidate => candidate.UserId == invitation.UserId);
        Assert.True(user.EmailConfirmed);
        Assert.True(user.IsActive);
        Assert.True(profile.IsActive);
        Assert.True(await admin.UserManager.CheckPasswordAsync(user, password));
        Assert.Null(await admin.UserManager.GetAuthenticationTokenAsync(
            user,
            RepresentativeInvitationTokens.Provider,
            RepresentativeInvitationTokens.Name));

        AssertBadRequest(
            await publicController.Validate(new ValidateInvitationRequest(token)),
            "INVALID_OR_EXPIRED_INVITATION");

        Assert.IsType<OkObjectResult>(
            await auth.Login(new LoginRequest(email, password)));
    }

    [Fact]
    public async Task ExpiredInvitationIsRejectedAndCannotBeResentAcrossCompanies()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        await using var admin = CreateAdminSession(scenario);
        var email = $"expired-{Guid.NewGuid():N}@example.test";
        var created = await admin.Controller.AddRepresentative(
            new AddRepresentativeRequest(email, "Expired Representative", null, null));
        var invitation = Assert.IsType<RepresentativeInvitationResponse>(
            Assert.IsType<ObjectResult>(created).Value);
        var token = new Uri(invitation.ManualInvitationUrl!).Fragment[1..];
        var user = await admin.UserManager.FindByIdAsync(invitation.UserId);
        Assert.NotNull(user);
        await admin.UserManager.SetAuthenticationTokenAsync(
            user!,
            RepresentativeInvitationTokens.Provider,
            RepresentativeInvitationTokens.Name,
            RepresentativeInvitationTokens.Store(token, DateTime.UtcNow.AddMinutes(-1)));

        var publicController = new RepresentativeInvitationsController(
            admin.Context,
            admin.UserManager)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext()
            }
        };
        AssertBadRequest(
            await publicController.Validate(new ValidateInvitationRequest(token)),
            "INVALID_OR_EXPIRED_INVITATION");

        var resent = Assert.IsType<RepresentativeInvitationResponse>(
            Assert.IsType<OkObjectResult>(
                await admin.Controller.ResendInvitation(invitation.UserId)).Value);
        Assert.Equal("manualRequired", resent.DeliveryStatus);
        Assert.NotNull(resent.ManualInvitationUrl);
        var resentToken = new Uri(resent.ManualInvitationUrl!).Fragment[1..];
        Assert.NotEqual(token, resentToken);
        Assert.IsType<OkObjectResult>(
            await publicController.Validate(new ValidateInvitationRequest(resentToken)));

        var foreignId = await CreateForeignRepresentativeAsync(scenario);
        AssertNotFound(
            await admin.Controller.ResendInvitation(foreignId),
            "REPRESENTATIVE_NOT_FOUND");
    }

    [Fact]
    public async Task UpdateChangesOnlyAllowedFieldsAndKeepsEmailImmutable()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        await using var admin = CreateAdminSession(scenario);
        var originalUser = await admin.Context.Users.AsNoTracking()
            .SingleAsync(user => user.Id == scenario.RepresentativeId);
        var originalProfile = await admin.Context.Representatives.AsNoTracking()
            .SingleAsync(profile => profile.UserId == scenario.RepresentativeId);

        var result = await admin.Controller.UpdateRepresentative(
            scenario.RepresentativeId,
            new UpdateRepresentativeRequest(
                "Updated Representative",
                "555-0199",
                "EMP-UPDATED"));

        var response = Assert.IsType<OkObjectResult>(result);
        var updated = Assert.IsType<CompanyAdminRepresentativeResponse>(response.Value);
        Assert.Equal(originalUser.Email, updated.Email);
        Assert.Equal("Updated Representative", updated.FullName);
        Assert.Equal("555-0199", updated.PhoneNumber);
        Assert.Equal("EMP-UPDATED", updated.EmployeeCode);
        Assert.True(updated.IsActive);

        admin.Context.ChangeTracker.Clear();
        var user = await admin.Context.Users.SingleAsync(
            candidate => candidate.Id == scenario.RepresentativeId);
        var profile = await admin.Context.Representatives.SingleAsync(
            candidate => candidate.UserId == scenario.RepresentativeId);
        Assert.Equal(originalUser.Email, user.Email);
        Assert.Equal(originalUser.CompanyId, user.CompanyId);
        Assert.Equal(originalUser.Role, user.Role);
        Assert.Equal(originalUser.Id, user.Id);
        Assert.Equal(originalProfile.CompanyId, profile.CompanyId);
        Assert.Equal(originalProfile.Role, profile.Role);
        Assert.True(user.IsActive);
        Assert.True(profile.IsActive);
        Assert.True(user.UpdatedAtUtc > originalUser.UpdatedAtUtc);
        Assert.Equal(user.UpdatedAtUtc, profile.UpdatedAtUtc);
    }

    [Fact]
    public async Task UpdateAndDeactivateCannotAccessForeignCompanyRepresentative()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        var foreignRepresentativeId = await CreateForeignRepresentativeAsync(scenario);
        await using var admin = CreateAdminSession(scenario);

        var update = await admin.Controller.UpdateRepresentative(
            foreignRepresentativeId,
            new UpdateRepresentativeRequest("Attempted Update", null, null));
        var deactivate = await admin.Controller.DeactivateRepresentative(foreignRepresentativeId);

        AssertNotFound(update, "REPRESENTATIVE_NOT_FOUND");
        AssertNotFound(deactivate, "REPRESENTATIVE_NOT_FOUND");
        admin.Context.ChangeTracker.Clear();
        var unchanged = await admin.Context.Users.SingleAsync(
            candidate => candidate.Id == foreignRepresentativeId);
        Assert.Equal("Foreign Representative", unchanged.FullName);
        Assert.True(unchanged.IsActive);
    }

    [Fact]
    public async Task RepresentativeCannotManageOtherRepresentatives()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        await using var representative = CreateAdminSession(
            scenario,
            scenario.RepresentativeId,
            "Representative");

        var result = await representative.Controller.AddRepresentative(
            new AddRepresentativeRequest(
                "forbidden@example.test",
                "Forbidden",
                null,
                null));

        var response = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status403Forbidden, response.StatusCode);
        Assert.Equal(
            "FORBIDDEN",
            Assert.IsType<ApiErrorResponse>(response.Value).Code);
    }

    [Fact]
    public async Task DeactivateRejectsRepresentativeWithInProgressVisit()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        var visitId = await scenario.CreateInProgressVisitAsync();
        await using var admin = CreateAdminSession(scenario);

        var result = await admin.Controller.DeactivateRepresentative(scenario.RepresentativeId);

        AssertConflict(result, "REPRESENTATIVE_HAS_ACTIVE_VISIT");
        admin.Context.ChangeTracker.Clear();
        Assert.True((await admin.Context.Users.SingleAsync(
            user => user.Id == scenario.RepresentativeId)).IsActive);
        Assert.True((await admin.Context.Representatives.SingleAsync(
            profile => profile.UserId == scenario.RepresentativeId)).IsActive);
        Assert.Equal("InProgress", (await admin.Context.Visits.SingleAsync(
            visit => visit.Id == visitId)).Status);
    }

    [Fact]
    public async Task DeactivateAllowsScheduledTasksAndPreservesHistory()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        var completedVisitId = await scenario.CreateCompletedVisitAsync();
        var reportId = await scenario.CreateReviewReportAsync(
            completedVisitId,
            1,
            "PendingReview",
            DateTime.UtcNow.AddMinutes(-1));
        await using var admin = CreateAdminSession(scenario);
        var taskStatusBefore = await admin.Context.Tasks
            .Where(task => task.RepresentativeId == scenario.RepresentativeId)
            .Select(task => new { task.Id, task.Status })
            .OrderBy(task => task.Id)
            .ToListAsync();

        var result = await admin.Controller.DeactivateRepresentative(scenario.RepresentativeId);

        Assert.IsType<NoContentResult>(result);
        admin.Context.ChangeTracker.Clear();
        var user = await admin.Context.Users.SingleAsync(
            candidate => candidate.Id == scenario.RepresentativeId);
        var profile = await admin.Context.Representatives.SingleAsync(
            candidate => candidate.UserId == scenario.RepresentativeId);
        Assert.False(user.IsActive);
        Assert.False(profile.IsActive);
        var taskStatusAfter = await admin.Context.Tasks
            .Where(task => task.RepresentativeId == scenario.RepresentativeId)
            .Select(task => new { task.Id, task.Status })
            .OrderBy(task => task.Id)
            .ToListAsync();
        Assert.Equal(
            taskStatusBefore.Select(task => (task.Id, task.Status)),
            taskStatusAfter.Select(task => (task.Id, task.Status)));
        Assert.Equal("Completed", (await admin.Context.Visits.SingleAsync(
            visit => visit.Id == completedVisitId)).Status);
        Assert.Equal("PendingReview", (await admin.Context.VisitReports.SingleAsync(
            report => report.Id == reportId)).Status);
    }

    [Fact]
    public async Task DeactivationSerializesWithVisitStartOnRepresentativeRow()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        var barrier = new RepresentativeLockBarrierInterceptor();
        await using var admin = CreateAdminSession(scenario, interceptor: barrier);
        var deactivationTask = admin.Controller.DeactivateRepresentative(
            scenario.RepresentativeId);
        Task<IActionResult>? startTask = null;
        IActionResult? deactivationResult = null;
        IActionResult? startResult = null;
        Exception? synchronizationFailure = null;
        Exception? operationFailure = null;
        Task<IActionResult[]>? operations = null;

        try
        {
            var deactivationBackendId = await barrier.FirstLockAcquired.Task
                .WaitAsync(TimeSpan.FromSeconds(10));
            startTask = scenario.StartVisitAsync("deactivation-race", barrier);
            var startBackendId = await barrier.SecondLockAttempted.Task
                .WaitAsync(TimeSpan.FromSeconds(10));
            await scenario.WaitUntilBackendBlockedByAsync(
                startBackendId,
                deactivationBackendId);
        }
        catch (Exception exception)
        {
            synchronizationFailure = exception;
        }
        finally
        {
            barrier.ReleaseFirstLock();

            try
            {
                operations = startTask == null
                    ? Task.WhenAll(deactivationTask)
                    : Task.WhenAll(deactivationTask, startTask);
                var results = await operations;
                deactivationResult = results[0];
                if (startTask != null)
                {
                    startResult = results[1];
                }
            }
            catch (Exception exception)
            {
                operationFailure = operations?.Exception?.Flatten()
                    ?? exception;
            }
        }

        if (synchronizationFailure != null && operationFailure != null)
        {
            throw new AggregateException(
                "The lock synchronization and one or more operations failed.",
                synchronizationFailure,
                operationFailure);
        }

        if (synchronizationFailure != null)
        {
            ExceptionDispatchInfo.Capture(synchronizationFailure).Throw();
        }

        if (operationFailure != null)
        {
            ExceptionDispatchInfo.Capture(operationFailure).Throw();
        }

        Assert.IsType<NoContentResult>(deactivationResult);
        var unauthorized = Assert.IsType<UnauthorizedObjectResult>(startResult);
        Assert.Equal(
            "INACTIVE_REPRESENTATIVE",
            Assert.IsType<ApiErrorResponse>(unauthorized.Value).Code);

        admin.Context.ChangeTracker.Clear();
        Assert.False((await admin.Context.Users.SingleAsync(
            user => user.Id == scenario.RepresentativeId)).IsActive);
        Assert.False((await admin.Context.Representatives.SingleAsync(
            profile => profile.UserId == scenario.RepresentativeId)).IsActive);
        Assert.Empty(await admin.Context.Visits.Where(visit =>
            visit.CompanyId == scenario.CompanyId
            && visit.TaskId == scenario.TaskId).ToListAsync());
    }

    [Fact]
    public async Task RepresentativeMedicineAssignmentsAreTenantScopedAndRemainVisibleWhenInactive()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        await using var admin = CreateAdminSession(scenario);
        var now = DateTime.UtcNow;
        var medicine = NewMedicine(scenario.CompanyId, "Assigned medicine", now);
        admin.Context.Medicines.Add(medicine);
        await admin.Context.SaveChangesAsync();

        var foreignRepresentativeId = await CreateForeignRepresentativeAsync(scenario);
        var foreignCompanyId = await admin.Context.Representatives
            .Where(candidate => candidate.UserId == foreignRepresentativeId)
            .Select(candidate => candidate.CompanyId)
            .SingleAsync();
        var foreignMedicine = NewMedicine(foreignCompanyId, "Foreign medicine", now);
        admin.Context.Medicines.Add(foreignMedicine);
        await admin.Context.SaveChangesAsync();
        admin.Context.RepresentativeMedicines.AddRange(
            new RepresentativeMedicine
            {
                CompanyId = scenario.CompanyId,
                RepresentativeId = scenario.RepresentativeId,
                MedicineId = medicine.Id,
                AssignedAtUtc = now
            },
            new RepresentativeMedicine
            {
                CompanyId = foreignCompanyId,
                RepresentativeId = foreignRepresentativeId,
                MedicineId = foreignMedicine.Id,
                AssignedAtUtc = now
            });
        await admin.Context.SaveChangesAsync();

        AssertNotFound(
            await admin.Controller.AssignMedicine(foreignRepresentativeId, medicine.Id),
            "REPRESENTATIVE_NOT_FOUND");
        AssertNotFound(
            await admin.Controller.AssignMedicine(scenario.RepresentativeId, foreignMedicine.Id),
            "MEDICINE_NOT_FOUND");
        AssertNotFound(
            await admin.Controller.ListRepresentativeMedicines(foreignRepresentativeId),
            "REPRESENTATIVE_NOT_FOUND");

        var representative = await admin.Context.Representatives.SingleAsync(
            candidate => candidate.UserId == scenario.RepresentativeId);
        var user = await admin.Context.Users.SingleAsync(
            candidate => candidate.Id == scenario.RepresentativeId);
        representative.IsActive = false;
        user.IsActive = false;
        medicine.IsActive = false;
        await admin.Context.SaveChangesAsync();

        var listResult = Assert.IsType<OkObjectResult>(
            await admin.Controller.ListRepresentativeMedicines(scenario.RepresentativeId));
        var assignments = Assert.IsAssignableFrom<
            IEnumerable<CompanyAdminRepresentativeMedicineResponse>>(listResult.Value);
        var listedAssignment = Assert.Single(assignments);
        Assert.Equal(medicine.Id, listedAssignment.MedicineId);
        Assert.False(listedAssignment.IsActive);
        PostgreSqlTestAssertions.EqualTimestamp(now, listedAssignment.AssignedAtUtc);
    }

    [Fact]
    public async Task RepresentativeMedicineAssignmentRejectsInvalidIds()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        await using var admin = CreateAdminSession(scenario);

        AssertBadRequest(
            await admin.Controller.ListRepresentativeMedicines(" "),
            "INVALID_REPRESENTATIVE_ID");
        AssertBadRequest(
            await admin.Controller.AssignMedicine(scenario.RepresentativeId, 0),
            "INVALID_MEDICINE_ID");
        AssertBadRequest(
            await admin.Controller.RemoveMedicineAssignment(
                scenario.RepresentativeId,
                -1),
            "INVALID_MEDICINE_ID");
    }

    [Fact]
    public async Task DuplicateRepresentativeMedicineAssignmentReturnsConflict()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        await using var admin = CreateAdminSession(scenario);
        var medicine = NewMedicine(scenario.CompanyId, "Duplicate test medicine");
        var concurrentMedicine = NewMedicine(
            scenario.CompanyId,
            "Concurrent duplicate test medicine");
        admin.Context.Medicines.Add(medicine);
        admin.Context.Medicines.Add(concurrentMedicine);
        await admin.Context.SaveChangesAsync();

        var firstResult = await admin.Controller.AssignMedicine(
            scenario.RepresentativeId,
            medicine.Id);
        var firstResponse = Assert.IsType<CompanyAdminRepresentativeMedicineResponse>(
            Assert.IsType<ObjectResult>(firstResult).Value);
        Assert.Equal(StatusCodes.Status201Created, Assert.IsType<ObjectResult>(firstResult).StatusCode);
        Assert.Equal(medicine.Id, firstResponse.MedicineId);

        AssertConflict(
            await admin.Controller.AssignMedicine(scenario.RepresentativeId, medicine.Id),
            "REPRESENTATIVE_MEDICINE_ALREADY_ASSIGNED");

        await using var concurrentAdmin = CreateAdminSession(scenario);
        var concurrentResults = await Task.WhenAll(
            admin.Controller.AssignMedicine(
                scenario.RepresentativeId,
                concurrentMedicine.Id),
            concurrentAdmin.Controller.AssignMedicine(
                scenario.RepresentativeId,
                concurrentMedicine.Id));
        Assert.Single(
            concurrentResults,
            result => result is ObjectResult { StatusCode: StatusCodes.Status201Created });
        Assert.Single(concurrentResults, result => result is ConflictObjectResult);
        Assert.Equal(2, await admin.Context.RepresentativeMedicines.CountAsync(
            assignment => assignment.RepresentativeId == scenario.RepresentativeId
                && (assignment.MedicineId == medicine.Id
                    || assignment.MedicineId == concurrentMedicine.Id)));
    }

    [Fact]
    public async Task InactiveRepresentativeOrMedicineCannotReceiveNewAssignments()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        await using var admin = CreateAdminSession(scenario);
        var medicine = NewMedicine(scenario.CompanyId, "Inactive test medicine");
        admin.Context.Medicines.Add(medicine);
        var representative = await admin.Context.Representatives.SingleAsync(
            candidate => candidate.UserId == scenario.RepresentativeId);
        var user = await admin.Context.Users.SingleAsync(
            candidate => candidate.Id == scenario.RepresentativeId);

        representative.IsActive = false;
        user.IsActive = false;
        await admin.Context.SaveChangesAsync();
        AssertConflict(
            await admin.Controller.AssignMedicine(scenario.RepresentativeId, medicine.Id),
            "REPRESENTATIVE_INACTIVE");

        representative.IsActive = true;
        user.IsActive = true;
        medicine.IsActive = false;
        await admin.Context.SaveChangesAsync();
        AssertConflict(
            await admin.Controller.AssignMedicine(scenario.RepresentativeId, medicine.Id),
            "MEDICINE_INACTIVE");

        Assert.Empty(await admin.Context.RepresentativeMedicines
            .Where(assignment => assignment.RepresentativeId == scenario.RepresentativeId
                && assignment.MedicineId == medicine.Id)
            .ToListAsync());
    }

    [Fact]
    public async Task RemovingAssignmentPreservesTaskAndVisitHistory()
    {
        await using var scenario = await VisitStartScenario.CreateAsync();
        await using var admin = CreateAdminSession(scenario);
        var medicine = NewMedicine(scenario.CompanyId, "History medicine");
        admin.Context.Medicines.Add(medicine);
        await admin.Context.SaveChangesAsync();
        var assigned = await admin.Controller.AssignMedicine(
            scenario.RepresentativeId,
            medicine.Id);
        Assert.Equal(StatusCodes.Status201Created, Assert.IsType<ObjectResult>(assigned).StatusCode);
        admin.Context.TaskMedicines.Add(new TaskMedicine
        {
            CompanyId = scenario.CompanyId,
            TaskId = scenario.TaskId,
            MedicineId = medicine.Id
        });
        var visitId = await scenario.CreateCompletedVisitAsync();
        var now = DateTime.UtcNow;
        admin.Context.VisitMedicines.Add(new VisitMedicine
        {
            CompanyId = scenario.CompanyId,
            VisitId = visitId,
            MedicineId = medicine.Id,
            MedicineName = "Visit-time medicine name",
            Strength = "10 mg",
            DosageForm = "Tablet",
            Description = "Visit-time details"
        });
        admin.Context.VisitReports.Add(new VisitReport
        {
            CompanyId = scenario.CompanyId,
            VisitId = visitId,
            VersionNumber = 1,
            Summary = "Historical report",
            SubmittedByUserId = scenario.RepresentativeId,
            SubmittedAtUtc = now,
            Status = "PendingReview"
        });
        await admin.Context.SaveChangesAsync();

        Assert.IsType<NoContentResult>(
            await admin.Controller.RemoveMedicineAssignment(
                scenario.RepresentativeId,
                medicine.Id));
        AssertNotFound(
            await admin.Controller.RemoveMedicineAssignment(
                scenario.RepresentativeId,
                medicine.Id),
            "REPRESENTATIVE_MEDICINE_ASSIGNMENT_NOT_FOUND");

        admin.Context.ChangeTracker.Clear();
        Assert.False(await admin.Context.RepresentativeMedicines.AnyAsync(
            assignment => assignment.RepresentativeId == scenario.RepresentativeId
                && assignment.MedicineId == medicine.Id));
        Assert.True(await admin.Context.TaskMedicines.AnyAsync(taskMedicine =>
            taskMedicine.CompanyId == scenario.CompanyId
            && taskMedicine.TaskId == scenario.TaskId
            && taskMedicine.MedicineId == medicine.Id));
        Assert.Equal("Completed", (await admin.Context.Visits.SingleAsync(
            visit => visit.Id == visitId)).Status);
        var visitMedicine = await admin.Context.VisitMedicines.SingleAsync(
            snapshot => snapshot.VisitId == visitId
                && snapshot.MedicineId == medicine.Id);
        Assert.Equal("Visit-time medicine name", visitMedicine.MedicineName);
        Assert.Equal("PendingReview", (await admin.Context.VisitReports.SingleAsync(
            report => report.VisitId == visitId)).Status);
    }

    private static Medicine NewMedicine(
        int companyId,
        string name,
        DateTime? now = null)
    {
        var timestamp = now ?? DateTime.UtcNow;
        return new Medicine
        {
            CompanyId = companyId,
            Name = name,
            IsActive = true,
            CreatedAtUtc = timestamp,
            UpdatedAtUtc = timestamp
        };
    }

    private static AdminSession CreateAdminSession(
        VisitStartScenario scenario,
        string? userId = null,
        string roleClaim = "CompanyAdmin",
        IInterceptor? interceptor = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped<ApplicationDbContext>(_ => interceptor == null
            ? scenario.CreateDbContext()
            : scenario.CreateDbContext(interceptor));
        services
            .AddIdentityCore<ApplicationUser>(options =>
            {
                options.User.RequireUniqueEmail = true;
                options.Password.RequiredLength = 10;
                options.Password.RequireDigit = false;
                options.Password.RequireUppercase = false;
                options.Password.RequireLowercase = false;
                options.Password.RequireNonAlphanumeric = false;
            })
            .AddEntityFrameworkStores<ApplicationDbContext>()
            .AddDefaultTokenProviders();
        var provider = services.BuildServiceProvider();
        var scope = provider.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var controller = new CompanyAdminRepresentativesController(
            context,
            userManager,
            NullLogger<CompanyAdminRepresentativesController>.Instance,
            environment: new TestHostEnvironment())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                    [
                        new Claim("sub", userId ?? scenario.CreatorId),
                        new Claim(ClaimTypes.Role, roleClaim)
                    ],
                    "test"))
                }
            }
        };

        return new AdminSession(provider, scope, context, userManager, controller);
    }

    private static AuthController CreateAuthController(
        AdminSession admin,
        string userId)
    {
        var controller = new AuthController(
            admin.UserManager,
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Jwt:SigningKey"] = new string('k', 64)
                })
                .Build(),
            admin.Context)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                    [
                        new Claim("sub", userId)
                    ], "test"))
                }
            }
        };
        return controller;
    }

    private static async Task<string> CreateForeignRepresentativeAsync(
        VisitStartScenario scenario)
    {
        await using var db = scenario.CreateDbContext();
        var now = DateTime.UtcNow;
        var company = new Company
        {
            Name = $"Foreign representative test {Guid.NewGuid():N}",
            TimeZoneId = "UTC",
            IsActive = true,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };
        db.Companies.Add(company);
        await db.SaveChangesAsync();

        var email = $"foreign-representative-{Guid.NewGuid():N}@example.test";
        var user = new ApplicationUser
        {
            Id = Guid.NewGuid().ToString(),
            UserName = email,
            NormalizedUserName = email.ToUpperInvariant(),
            Email = email,
            NormalizedEmail = email.ToUpperInvariant(),
            EmailConfirmed = true,
            FullName = "Foreign Representative",
            CompanyId = company.Id,
            Role = "Representative",
            IsActive = true,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        };
        db.Users.Add(user);
        await db.SaveChangesAsync();
        db.Representatives.Add(new Representative
        {
            UserId = user.Id,
            CompanyId = company.Id,
            Role = "Representative",
            IsActive = true,
            CreatedAtUtc = now,
            UpdatedAtUtc = now
        });
        await db.SaveChangesAsync();
        return user.Id;
    }

    private static void AssertConflict(IActionResult result, string code)
    {
        var response = Assert.IsType<ConflictObjectResult>(result);
        Assert.Equal(code, Assert.IsType<ApiErrorResponse>(response.Value).Code);
    }

    private static void AssertBadRequest(IActionResult result, string code)
    {
        var response = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal(code, Assert.IsType<ApiErrorResponse>(response.Value).Code);
    }

    private static void AssertNotFound(IActionResult result, string code)
    {
        var response = Assert.IsType<NotFoundObjectResult>(result);
        Assert.Equal(code, Assert.IsType<ApiErrorResponse>(response.Value).Code);
    }

    private sealed class RepresentativeLockBarrierInterceptor : DbCommandInterceptor
    {
        private readonly ConcurrentDictionary<DbCommand, int> _lockCommands = new();
        private readonly TaskCompletionSource<int> _firstLockAcquired =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<int> _secondLockAttempted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _releaseFirstLock =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _attemptCount;
        private int _firstBackendId;

        public TaskCompletionSource<int> FirstLockAcquired => _firstLockAcquired;

        public TaskCompletionSource<int> SecondLockAttempted => _secondLockAttempted;

        public void ReleaseFirstLock() => _releaseFirstLock.TrySetResult(true);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (IsRepresentativeLock(command.CommandText))
            {
                var attempt = Interlocked.Increment(ref _attemptCount);
                _lockCommands[command] = attempt;
                if (eventData.Connection is not NpgsqlConnection connection)
                {
                    throw new InvalidOperationException(
                        "Representative-lock test interception expected an Npgsql connection.");
                }

                if (attempt == 1)
                {
                    _firstBackendId = connection.ProcessID;
                }
                else if (attempt == 2)
                {
                    _secondLockAttempted.TrySetResult(connection.ProcessID);
                }
            }

            return base.NonQueryExecutingAsync(
                command,
                eventData,
                result,
                cancellationToken);
        }

        public override async ValueTask<int> NonQueryExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            int result,
            CancellationToken cancellationToken = default)
        {
            if (_lockCommands.TryGetValue(command, out var attempt) && attempt == 1)
            {
                _firstLockAcquired.TrySetResult(_firstBackendId);
                await _releaseFirstLock.Task.WaitAsync(cancellationToken);
            }

            return await base.NonQueryExecutedAsync(
                command,
                eventData,
                result,
                cancellationToken);
        }

        private static bool IsRepresentativeLock(string commandText) =>
            commandText.Contains("\"Representatives\"", StringComparison.Ordinal)
            && commandText.Contains("FOR UPDATE", StringComparison.OrdinalIgnoreCase);
    }

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "MediTrack.Api.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } =
            new NullFileProvider();
    }

    private sealed class AdminSession : IAsyncDisposable
    {
        private readonly ServiceProvider _provider;
        private readonly AsyncServiceScope _scope;

        public AdminSession(
            ServiceProvider provider,
            AsyncServiceScope scope,
            ApplicationDbContext context,
            UserManager<ApplicationUser> userManager,
            CompanyAdminRepresentativesController controller)
        {
            _provider = provider;
            _scope = scope;
            Context = context;
            UserManager = userManager;
            Controller = controller;
        }

        public ApplicationDbContext Context { get; }

        public UserManager<ApplicationUser> UserManager { get; }

        public CompanyAdminRepresentativesController Controller { get; }

        public async ValueTask DisposeAsync()
        {
            await _scope.DisposeAsync();
            await _provider.DisposeAsync();
        }
    }
}

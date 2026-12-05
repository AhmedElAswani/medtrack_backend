using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using MediTrack.Api.Contracts;
using MediTrack.Api.Contracts.CompanyAdmin;
using MediTrack.Api.Data;
using MediTrack.Api.Models;
using MediTrack.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Npgsql;
using System.Net.Mail;

namespace MediTrack.Api.Controllers;

[ApiController]
[Route("api/company-admin/representatives")]
[Authorize(Policy = "CompanyAdmin")]
public sealed class CompanyAdminRepresentativesController : ControllerBase
{
    private readonly ApplicationDbContext _context;
    private readonly UserManager<ApplicationUser> _userManager;
    private readonly ILogger<CompanyAdminRepresentativesController> _logger;
    private readonly IRepresentativeInvitationEmailSender? _emailSender;
    private readonly IConfiguration? _configuration;
    private readonly IHostEnvironment? _environment;
    private static readonly TimeSpan InvitationLifetime = TimeSpan.FromHours(48);

    public CompanyAdminRepresentativesController(
        ApplicationDbContext context,
        UserManager<ApplicationUser> userManager,
        ILogger<CompanyAdminRepresentativesController> logger,
        IRepresentativeInvitationEmailSender? emailSender = null,
        IConfiguration? configuration = null,
        IHostEnvironment? environment = null)
    {
        _context = context;
        _userManager = userManager;
        _logger = logger;
        _emailSender = emailSender;
        _configuration = configuration;
        _environment = environment;
    }

    [HttpGet]
    [Produces("application/json")]
    [ProducesResponseType(typeof(IReadOnlyList<CompanyAdminRepresentativeResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
    public async Task<IActionResult> ListRepresentatives()
    {
        var adminResult = await GetCompanyAdminAsync();
        if (adminResult.Value is not CompanyAdminIdentity admin)
        {
            return adminResult.Result!;
        }

        var representatives = await (
            from representative in _context.Representatives.AsNoTracking()
            join user in _context.Users.AsNoTracking()
                on representative.UserId equals user.Id
            where representative.CompanyId == admin.CompanyId
                && representative.Role == "Representative"
                && user.CompanyId == admin.CompanyId
                && user.Role == "Representative"
            orderby user.FullName, user.Id
            select new CompanyAdminRepresentativeResponse(
                user.Id,
                user.Email,
                user.FullName,
                user.PhoneNumber,
                representative.EmployeeCode,
                user.IsActive,
                !user.EmailConfirmed))
            .ToListAsync();

        return Ok(representatives);
    }

    [HttpPost]
    [Produces("application/json")]
    [ProducesResponseType(typeof(RepresentativeInvitationResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> AddRepresentative(
        [FromBody] AddRepresentativeRequest? request)
    {
        var validationError = ValidateAddRequest(request);
        if (validationError != null)
        {
            return validationError;
        }

        var adminResult = await GetCompanyAdminAsync();
        if (adminResult.Value is not CompanyAdminIdentity admin)
        {
            return adminResult.Result!;
        }

        var validRequest = request!;
        var email = validRequest.Email!.Trim();
        var fullName = validRequest.FullName!.Trim();
        var phoneNumber = NormalizeOptionalText(validRequest.PhoneNumber);
        var employeeCode = NormalizeOptionalText(validRequest.EmployeeCode);
        if (employeeCode?.Length > 50)
        {
            return BadRequest(new ApiErrorResponse(
                "INVALID_EMPLOYEE_CODE",
                "EmployeeCode must be at most 50 characters."));
        }

        if (employeeCode != null && await _context.Representatives.AnyAsync(candidate =>
            candidate.CompanyId == admin.CompanyId
            && candidate.EmployeeCode == employeeCode))
        {
            return EmployeeCodeConflict();
        }

        await using var transaction = await _context.Database.BeginTransactionAsync();
        try
        {
            var now = DateTime.UtcNow;
            var user = new ApplicationUser
            {
                UserName = email,
                Email = email,
                EmailConfirmed = false,
                PhoneNumber = phoneNumber,
                FullName = fullName,
                CompanyId = admin.CompanyId,
                Role = "Representative",
                IsActive = false,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };

            var createResult = await _userManager.CreateAsync(user);
            if (!createResult.Succeeded)
            {
                await transaction.RollbackAsync();
                return MapIdentityErrors(createResult);
            }

            var representative = new Representative
            {
                UserId = user.Id,
                CompanyId = admin.CompanyId,
                Role = "Representative",
                EmployeeCode = employeeCode,
                IsActive = false,
                CreatedAtUtc = now,
                UpdatedAtUtc = now
            };
            _context.Representatives.Add(representative);
            await _context.SaveChangesAsync();

            var token = RepresentativeInvitationTokens.Create(user.Id);
            var expiresAtUtc = DateTime.UtcNow.Add(InvitationLifetime);
            var tokenResult = await _userManager.SetAuthenticationTokenAsync(
                user,
                RepresentativeInvitationTokens.Provider,
                RepresentativeInvitationTokens.Name,
                RepresentativeInvitationTokens.Store(token, expiresAtUtc));
            if (!tokenResult.Succeeded)
            {
                await transaction.RollbackAsync();
                return OperationFailed();
            }

            await transaction.CommitAsync();

            var (deliveryStatus, manualInvitationUrl) =
                await DeliverInvitationAsync(user, token);
            return StatusCode(StatusCodes.Status201Created,
                new RepresentativeInvitationResponse(
                    user.Id,
                    user.Email,
                    user.FullName,
                    user.PhoneNumber,
                    representative.EmployeeCode,
                    user.IsActive,
                    true,
                    deliveryStatus,
                    manualInvitationUrl,
                    expiresAtUtc));
        }
        catch (DbUpdateException exception)
        {
            await transaction.RollbackAsync();
            _context.ChangeTracker.Clear();
            var postgresException = FindPostgresException(exception);
            if (postgresException?.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                if (postgresException.ConstraintName == "IX_Representatives_CompanyId_EmployeeCode")
                {
                    return EmployeeCodeConflict();
                }

                if (IsEmailUniqueConstraint(postgresException.ConstraintName))
                {
                    return EmailConflict();
                }
            }

            _logger.LogError(
                exception,
                "Failed to create a Representative for company {CompanyId}.",
                admin.CompanyId);
            return OperationFailed();
        }
    }

    [HttpPost("{userId}/invitation")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(RepresentativeInvitationResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> ResendInvitation(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return InvalidRepresentativeId();
        }

        var adminResult = await GetCompanyAdminAsync();
        if (adminResult.Value is not CompanyAdminIdentity admin)
        {
            return adminResult.Result!;
        }

        await using var transaction = await _context.Database.BeginTransactionAsync();
        try
        {
            await _context.Database.ExecuteSqlInterpolatedAsync(
                $"""
                SELECT 1
                FROM "AspNetUsers"
                WHERE "Id" = {userId}
                FOR UPDATE
                """);

            var target = await FindRepresentativeAsync(userId, admin.CompanyId);
            if (target is null)
            {
                await transaction.RollbackAsync();
                return RepresentativeNotFound();
            }

            if (target.User.EmailConfirmed || target.User.IsActive)
            {
                await transaction.RollbackAsync();
                return Conflict(new ApiErrorResponse(
                    "INVITATION_NOT_PENDING",
                    "Only a pending Representative invitation can be resent."));
            }

            var token = RepresentativeInvitationTokens.Create(target.User.Id);
            var expiresAtUtc = DateTime.UtcNow.Add(InvitationLifetime);
            var tokenResult = await _userManager.SetAuthenticationTokenAsync(
                target.User,
                RepresentativeInvitationTokens.Provider,
                RepresentativeInvitationTokens.Name,
                RepresentativeInvitationTokens.Store(token, expiresAtUtc));
            if (!tokenResult.Succeeded)
            {
                await transaction.RollbackAsync();
                return OperationFailed();
            }

            await transaction.CommitAsync();
            var (deliveryStatus, manualInvitationUrl) =
                await DeliverInvitationAsync(target.User, token);
            return Ok(new RepresentativeInvitationResponse(
                target.User.Id,
                target.User.Email,
                target.User.FullName,
                target.User.PhoneNumber,
                target.Representative.EmployeeCode,
                target.User.IsActive,
                true,
                deliveryStatus,
                manualInvitationUrl,
                expiresAtUtc));
        }
        catch (DbUpdateException exception)
        {
            await transaction.RollbackAsync();
            _context.ChangeTracker.Clear();
            _logger.LogError(
                exception,
                "Failed to resend a Representative invitation for {UserId}.",
                userId);
            return OperationFailed();
        }
    }

    [HttpPut("{userId}")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(CompanyAdminRepresentativeResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> UpdateRepresentative(
        string userId,
        [FromBody] UpdateRepresentativeRequest? request)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return BadRequest(new ApiErrorResponse(
                "INVALID_REPRESENTATIVE_ID",
                "Representative ID is required."));
        }

        var validationError = ValidateUpdateRequest(request);
        if (validationError != null)
        {
            return validationError;
        }

        var adminResult = await GetCompanyAdminAsync();
        if (adminResult.Value is not CompanyAdminIdentity admin)
        {
            return adminResult.Result!;
        }

        var target = await FindRepresentativeAsync(userId, admin.CompanyId);
        if (target == null)
        {
            return RepresentativeNotFound();
        }

        var validRequest = request!;
        var fullName = validRequest.FullName!.Trim();
        var phoneNumber = NormalizeOptionalText(validRequest.PhoneNumber);
        var employeeCode = NormalizeOptionalText(validRequest.EmployeeCode);
        if (employeeCode?.Length > 50)
        {
            return BadRequest(new ApiErrorResponse(
                "INVALID_EMPLOYEE_CODE",
                "EmployeeCode must be at most 50 characters."));
        }

        if (employeeCode != null && await _context.Representatives.AnyAsync(candidate =>
            candidate.CompanyId == admin.CompanyId
            && candidate.UserId != userId
            && candidate.EmployeeCode == employeeCode))
        {
            return EmployeeCodeConflict();
        }

        await using var transaction = await _context.Database.BeginTransactionAsync();
        try
        {
            target.User.FullName = fullName;
            target.User.PhoneNumber = phoneNumber;
            target.User.UpdatedAtUtc = DateTime.UtcNow;
            target.Representative.EmployeeCode = employeeCode;
            target.Representative.UpdatedAtUtc = target.User.UpdatedAtUtc;

            var updateResult = await _userManager.UpdateAsync(target.User);
            if (!updateResult.Succeeded)
            {
                await transaction.RollbackAsync();
                return MapIdentityErrors(updateResult);
            }

            await _context.SaveChangesAsync();
            await transaction.CommitAsync();
            return Ok(ToResponse(target.User, target.Representative));
        }
        catch (DbUpdateException exception)
        {
            await transaction.RollbackAsync();
            _context.ChangeTracker.Clear();
            var postgresException = FindPostgresException(exception);
            if (postgresException?.SqlState == PostgresErrorCodes.UniqueViolation
                && postgresException.ConstraintName
                    == "IX_Representatives_CompanyId_EmployeeCode")
            {
                return EmployeeCodeConflict();
            }

            _logger.LogError(
                exception,
                "Failed to update Representative {UserId}.",
                userId);
            return OperationFailed();
        }
    }

    [HttpPost("{userId}/deactivate")]
    [Produces("application/json")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> DeactivateRepresentative(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return BadRequest(new ApiErrorResponse(
                "INVALID_REPRESENTATIVE_ID",
                "Representative ID is required."));
        }

        var adminResult = await GetCompanyAdminAsync();
        if (adminResult.Value is not CompanyAdminIdentity admin)
        {
            return adminResult.Result!;
        }

        await using var transaction = await _context.Database.BeginTransactionAsync();
        try
        {
            await _context.Database.ExecuteSqlInterpolatedAsync(
                $"""
                SELECT 1
                FROM "Representatives"
                WHERE "UserId" = {userId}
                  AND "CompanyId" = {admin.CompanyId}
                  AND "Role" = 'Representative'
                FOR UPDATE
                """);

            var target = await FindRepresentativeAsync(userId, admin.CompanyId);
            if (target == null)
            {
                await transaction.RollbackAsync();
                return RepresentativeNotFound();
            }

            var hasActiveVisit = await _context.Visits.AnyAsync(visit =>
                visit.CompanyId == admin.CompanyId
                && visit.RepresentativeId == userId
                && visit.Status == "InProgress");
            if (hasActiveVisit)
            {
                await transaction.RollbackAsync();
                return Conflict(new ApiErrorResponse(
                    "REPRESENTATIVE_HAS_ACTIVE_VISIT",
                    "A Representative with an InProgress visit cannot be deactivated."));
            }

            var now = DateTime.UtcNow;
            target.User.IsActive = false;
            target.User.UpdatedAtUtc = now;
            target.Representative.IsActive = false;
            target.Representative.UpdatedAtUtc = now;

            var updateResult = await _userManager.UpdateAsync(target.User);
            if (!updateResult.Succeeded)
            {
                await transaction.RollbackAsync();
                return MapIdentityErrors(updateResult);
            }

            var revokeResult = await _userManager.RemoveAuthenticationTokenAsync(
                target.User,
                "MediTrack",
                "RefreshToken");
            if (!revokeResult.Succeeded)
            {
                await transaction.RollbackAsync();
                return OperationFailed();
            }

            await _context.SaveChangesAsync();
            await transaction.CommitAsync();
            return NoContent();
        }
        catch (DbUpdateException exception)
        {
            await transaction.RollbackAsync();
            _context.ChangeTracker.Clear();
            _logger.LogError(
                exception,
                "Failed to deactivate Representative {UserId}.",
                userId);
            return OperationFailed();
        }
    }

    [HttpPost("{userId}/activate")]
    [Produces("application/json")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> ActivateRepresentative(string userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
        {
            return BadRequest(new ApiErrorResponse(
                "INVALID_REPRESENTATIVE_ID",
                "Representative ID is required."));
        }

        var adminResult = await GetCompanyAdminAsync();
        if (adminResult.Value is not CompanyAdminIdentity admin)
        {
            return adminResult.Result!;
        }

        await using var transaction = await _context.Database.BeginTransactionAsync();
        try
        {
            await _context.Database.ExecuteSqlInterpolatedAsync(
                $"""
                SELECT 1
                FROM "Representatives"
                WHERE "UserId" = {userId}
                  AND "CompanyId" = {admin.CompanyId}
                  AND "Role" = 'Representative'
                FOR UPDATE
                """);

            var target = await FindRepresentativeAsync(userId, admin.CompanyId);
            if (target is null)
            {
                await transaction.RollbackAsync();
                return RepresentativeNotFound();
            }

            if (!target.User.EmailConfirmed)
            {
                await transaction.RollbackAsync();
                return Conflict(new ApiErrorResponse(
                    "INVITATION_PENDING",
                    "A Representative must complete password setup before activation."));
            }

            var now = DateTime.UtcNow;
            target.User.IsActive = true;
            target.User.UpdatedAtUtc = now;
            target.Representative.IsActive = true;
            target.Representative.UpdatedAtUtc = now;

            var updateResult = await _userManager.UpdateAsync(target.User);
            if (!updateResult.Succeeded)
            {
                await transaction.RollbackAsync();
                return MapIdentityErrors(updateResult);
            }

            await _context.SaveChangesAsync();
            await transaction.CommitAsync();
            return NoContent();
        }
        catch (DbUpdateException exception)
        {
            await transaction.RollbackAsync();
            _context.ChangeTracker.Clear();
            _logger.LogError(
                exception,
                "Failed to activate Representative {UserId}.",
                userId);
            return OperationFailed();
        }
    }

    [HttpGet("{representativeId}/medicines")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(IReadOnlyList<CompanyAdminRepresentativeMedicineResponse>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> ListRepresentativeMedicines(string representativeId)
    {
        if (string.IsNullOrWhiteSpace(representativeId))
        {
            return InvalidRepresentativeId();
        }

        var adminResult = await GetCompanyAdminAsync();
        if (adminResult.Value is not CompanyAdminIdentity admin)
        {
            return adminResult.Result!;
        }

        if (await FindRepresentativeAsync(representativeId, admin.CompanyId) == null)
        {
            return RepresentativeNotFound();
        }

        var medicines = await (
            from assignment in _context.RepresentativeMedicines.AsNoTracking()
            join medicine in _context.Medicines.AsNoTracking()
                on assignment.MedicineId equals medicine.Id
            where assignment.CompanyId == admin.CompanyId
                && assignment.RepresentativeId == representativeId
                && medicine.CompanyId == admin.CompanyId
            orderby medicine.Id
            select new CompanyAdminRepresentativeMedicineResponse(
                medicine.Id,
                medicine.Name,
                medicine.Strength,
                medicine.DosageForm,
                medicine.Description,
                medicine.IsActive,
                assignment.AssignedAtUtc))
            .ToListAsync();

        return Ok(medicines);
    }

    [HttpPost("{representativeId}/medicines/{medicineId:int}")]
    [Produces("application/json")]
    [ProducesResponseType(typeof(CompanyAdminRepresentativeMedicineResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> AssignMedicine(
        string representativeId,
        int medicineId)
    {
        if (string.IsNullOrWhiteSpace(representativeId))
        {
            return InvalidRepresentativeId();
        }

        if (medicineId <= 0)
        {
            return InvalidMedicineId();
        }

        var adminResult = await GetCompanyAdminAsync();
        if (adminResult.Value is not CompanyAdminIdentity admin)
        {
            return adminResult.Result!;
        }

        await using var transaction = await _context.Database.BeginTransactionAsync();
        try
        {
            await LockRepresentativeAndMedicineAsync(
                representativeId,
                medicineId,
                admin.CompanyId);

            var target = await FindRepresentativeAsync(
                representativeId,
                admin.CompanyId);
            if (target == null)
            {
                await transaction.RollbackAsync();
                return RepresentativeNotFound();
            }

            var medicine = await FindMedicineAsync(medicineId, admin.CompanyId);
            if (medicine == null)
            {
                await transaction.RollbackAsync();
                return MedicineNotFound();
            }

            if (!target.Representative.IsActive || !target.User.IsActive)
            {
                await transaction.RollbackAsync();
                return Conflict(new ApiErrorResponse(
                    "REPRESENTATIVE_INACTIVE",
                    "An inactive Representative cannot be assigned Medicines."));
            }

            if (!medicine.IsActive)
            {
                await transaction.RollbackAsync();
                return Conflict(new ApiErrorResponse(
                    "MEDICINE_INACTIVE",
                    "An inactive Medicine cannot be assigned."));
            }

            var alreadyAssigned = await _context.RepresentativeMedicines.AnyAsync(
                assignment =>
                    assignment.CompanyId == admin.CompanyId
                    && assignment.RepresentativeId == representativeId
                    && assignment.MedicineId == medicineId);
            if (alreadyAssigned)
            {
                await transaction.RollbackAsync();
                return AssignmentConflict();
            }

            var assignment = new RepresentativeMedicine
            {
                CompanyId = admin.CompanyId,
                RepresentativeId = representativeId,
                MedicineId = medicineId,
                AssignedAtUtc = DateTime.UtcNow
            };
            _context.RepresentativeMedicines.Add(assignment);
            await _context.SaveChangesAsync();
            await transaction.CommitAsync();

            return StatusCode(
                StatusCodes.Status201Created,
                ToResponse(medicine, assignment));
        }
        catch (DbUpdateException exception)
        {
            await transaction.RollbackAsync();
            _context.ChangeTracker.Clear();
            var postgresException = FindPostgresException(exception);
            if (postgresException?.SqlState == PostgresErrorCodes.UniqueViolation
                && postgresException.ConstraintName
                    == "IX_RepresentativeMedicines_RepresentativeId_MedicineId")
            {
                return AssignmentConflict();
            }

            _logger.LogError(
                exception,
                "Failed to assign Medicine {MedicineId} to Representative {RepresentativeId} for company {CompanyId}.",
                medicineId,
                representativeId,
                admin.CompanyId);
            return OperationFailed();
        }
    }

    [HttpDelete("{representativeId}/medicines/{medicineId:int}")]
    [Produces("application/json")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ApiErrorResponse), StatusCodes.Status500InternalServerError)]
    public async Task<IActionResult> RemoveMedicineAssignment(
        string representativeId,
        int medicineId)
    {
        if (string.IsNullOrWhiteSpace(representativeId))
        {
            return InvalidRepresentativeId();
        }

        if (medicineId <= 0)
        {
            return InvalidMedicineId();
        }

        var adminResult = await GetCompanyAdminAsync();
        if (adminResult.Value is not CompanyAdminIdentity admin)
        {
            return adminResult.Result!;
        }

        await using var transaction = await _context.Database.BeginTransactionAsync();
        try
        {
            await LockRepresentativeAndMedicineAsync(
                representativeId,
                medicineId,
                admin.CompanyId);

            if (await FindRepresentativeAsync(representativeId, admin.CompanyId) == null)
            {
                await transaction.RollbackAsync();
                return RepresentativeNotFound();
            }

            if (await FindMedicineAsync(medicineId, admin.CompanyId) == null)
            {
                await transaction.RollbackAsync();
                return MedicineNotFound();
            }

            var assignment = await _context.RepresentativeMedicines
                .SingleOrDefaultAsync(candidate =>
                    candidate.CompanyId == admin.CompanyId
                    && candidate.RepresentativeId == representativeId
                    && candidate.MedicineId == medicineId);
            if (assignment == null)
            {
                await transaction.RollbackAsync();
                return AssignmentNotFound();
            }

            _context.RepresentativeMedicines.Remove(assignment);
            await _context.SaveChangesAsync();
            await transaction.CommitAsync();
            return NoContent();
        }
        catch (DbUpdateException exception)
        {
            await transaction.RollbackAsync();
            _context.ChangeTracker.Clear();
            _logger.LogError(
                exception,
                "Failed to remove Medicine {MedicineId} from Representative {RepresentativeId} for company {CompanyId}.",
                medicineId,
                representativeId,
                admin.CompanyId);
            return OperationFailed();
        }
    }

    private async Task<TargetRepresentative?> FindRepresentativeAsync(
        string userId,
        int companyId)
    {
        var representative = await _context.Representatives
            .SingleOrDefaultAsync(candidate =>
                candidate.UserId == userId
                && candidate.CompanyId == companyId
                && candidate.Role == "Representative");
        if (representative == null)
        {
            return null;
        }

        var user = await _context.Users.SingleOrDefaultAsync(candidate =>
            candidate.Id == userId
            && candidate.CompanyId == companyId
            && candidate.Role == "Representative");
        return user == null ? null : new TargetRepresentative(user, representative);
    }

    private async Task<Medicine?> FindMedicineAsync(int medicineId, int companyId) =>
        await _context.Medicines.SingleOrDefaultAsync(medicine =>
            medicine.Id == medicineId
            && medicine.CompanyId == companyId);

    private async System.Threading.Tasks.Task LockRepresentativeAndMedicineAsync(
        string representativeId,
        int medicineId,
        int companyId)
    {
        await _context.Database.ExecuteSqlInterpolatedAsync(
            $"""
            SELECT 1
            FROM "Representatives"
            WHERE "UserId" = {representativeId}
              AND "CompanyId" = {companyId}
              AND "Role" = 'Representative'
            FOR UPDATE
            """);

        await _context.Database.ExecuteSqlInterpolatedAsync(
            $"""
            SELECT 1
            FROM "Medicines"
            WHERE "Id" = {medicineId}
              AND "CompanyId" = {companyId}
            FOR UPDATE
            """);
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
            return StatusCode(StatusCodes.Status403Forbidden,
                new ApiErrorResponse(
                    "FORBIDDEN",
                    "A CompanyAdmin account is required."));
        }

        if (!user.CompanyId.HasValue)
        {
            return StatusCode(StatusCodes.Status403Forbidden,
                new ApiErrorResponse(
                    "COMPANY_ADMIN_COMPANY_REQUIRED",
                    "The CompanyAdmin must belong to a company."));
        }

        var company = await _context.Companies
            .AsNoTracking()
            .SingleOrDefaultAsync(candidate => candidate.Id == user.CompanyId.Value);
        if (company == null || !company.IsActive)
        {
            return StatusCode(StatusCodes.Status403Forbidden,
                new ApiErrorResponse(
                    "INACTIVE_COMPANY",
                    "The CompanyAdmin company is not active."));
        }

        return new CompanyAdminIdentity(user.Id, company.Id);
    }

    private static IActionResult? ValidateAddRequest(AddRepresentativeRequest? request)
    {
        if (request == null)
        {
            return new BadRequestObjectResult(new ApiErrorResponse(
                "INVALID_REPRESENTATIVE",
                "Representative details are required."));
        }

        if (string.IsNullOrWhiteSpace(request.Email) || request.Email.Trim().Length > 256)
        {
            return new BadRequestObjectResult(new ApiErrorResponse(
                "INVALID_EMAIL",
                "A valid email address of at most 256 characters is required."));
        }

        try
        {
            if (new MailAddress(request.Email.Trim()).Address != request.Email.Trim())
            {
                throw new FormatException();
            }
        }
        catch (FormatException)
        {
            return new BadRequestObjectResult(new ApiErrorResponse(
                "INVALID_EMAIL",
                "A valid email address of at most 256 characters is required."));
        }
        catch (ArgumentException)
        {
            return new BadRequestObjectResult(new ApiErrorResponse(
                "INVALID_EMAIL",
                "A valid email address of at most 256 characters is required."));
        }

        if (string.IsNullOrWhiteSpace(request.FullName) || request.FullName.Trim().Length > 150)
        {
            return new BadRequestObjectResult(new ApiErrorResponse(
                "INVALID_FULL_NAME",
                "A non-empty full name of at most 150 characters is required."));
        }

        return null;
    }

    private async Task<(string DeliveryStatus, string? ManualInvitationUrl)>
        DeliverInvitationAsync(ApplicationUser user, string token)
    {
        var invitationUrl = BuildInvitationUrl(token);
        var manualUrl = _environment?.IsDevelopment() == true
            ? invitationUrl
            : null;

        if (_emailSender is null || !_emailSender.IsConfigured)
        {
            return ("manualRequired", manualUrl);
        }

        if (invitationUrl is null)
        {
            _logger.LogWarning(
                "Invitation email could not be delivered for Representative {UserId}: invitation base URL is not configured.",
                user.Id);
            return ("failed", null);
        }

        try
        {
            await _emailSender.SendInvitationAsync(
                user.Email!,
                user.FullName,
                invitationUrl,
                HttpContext.RequestAborted);
            return ("sent", null);
        }
        catch (SmtpException)
        {
            _logger.LogWarning(
                "Invitation email delivery failed for Representative {UserId}.",
                user.Id);
            return ("failed", manualUrl);
        }
        catch (InvalidOperationException)
        {
            _logger.LogWarning(
                "Invitation email delivery is unavailable for Representative {UserId}.",
                user.Id);
            return ("failed", manualUrl);
        }
    }

    private string? BuildInvitationUrl(string token)
    {
        var baseUrl = _configuration?["InvitationEmail:BaseUrl"];
        if (string.IsNullOrWhiteSpace(baseUrl)
            && _environment?.IsDevelopment() == true)
        {
            baseUrl = "http://127.0.0.1:5098/invitation";
        }

        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
            || !string.IsNullOrEmpty(uri.Query)
            || !string.IsNullOrEmpty(uri.Fragment)
            || (_environment?.IsDevelopment() != true
                && uri.Scheme != Uri.UriSchemeHttps))
        {
            return null;
        }

        return new UriBuilder(uri) { Fragment = token }.Uri.AbsoluteUri;
    }

    private static IActionResult? ValidateUpdateRequest(UpdateRepresentativeRequest? request)
    {
        if (request == null)
        {
            return new BadRequestObjectResult(new ApiErrorResponse(
                "INVALID_REPRESENTATIVE",
                "Representative details are required."));
        }

        if (string.IsNullOrWhiteSpace(request.FullName) || request.FullName.Trim().Length > 150)
        {
            return new BadRequestObjectResult(new ApiErrorResponse(
                "INVALID_FULL_NAME",
                "A non-empty full name of at most 150 characters is required."));
        }

        return null;
    }

    private static IActionResult MapIdentityErrors(IdentityResult result)
    {
        var errors = result.Errors.ToArray();
        if (errors.Any(error =>
            error.Code is "DuplicateEmail" or "DuplicateUserName"))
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

    private static CompanyAdminRepresentativeResponse ToResponse(
        ApplicationUser user,
        Representative representative) =>
        new(
            user.Id,
            user.Email,
            user.FullName,
            user.PhoneNumber,
            representative.EmployeeCode,
            user.IsActive,
            !user.EmailConfirmed);

    private static string? NormalizeOptionalText(string? value)
    {
        var normalized = value?.Trim();
        return string.IsNullOrWhiteSpace(normalized) ? null : normalized;
    }

    private static bool IsEmailUniqueConstraint(string? constraintName) =>
        constraintName is "EmailIndex" or "UserNameIndex";

    private static PostgresException? FindPostgresException(Exception exception)
    {
        for (Exception? current = exception; current != null; current = current.InnerException)
        {
            if (current is PostgresException postgresException)
            {
                return postgresException;
            }
        }

        return null;
    }

    private static ConflictObjectResult EmailConflict() =>
        new(new ApiErrorResponse(
            "EMAIL_ALREADY_EXISTS",
            "An account with this email address already exists."));

    private static ConflictObjectResult EmployeeCodeConflict() =>
        new(new ApiErrorResponse(
            "EMPLOYEE_CODE_ALREADY_EXISTS",
            "A Representative with this employee code already exists in the company."));

    private static NotFoundObjectResult RepresentativeNotFound() =>
        new(new ApiErrorResponse(
            "REPRESENTATIVE_NOT_FOUND",
            "Representative was not found."));

    private static BadRequestObjectResult InvalidRepresentativeId() =>
        new(new ApiErrorResponse(
            "INVALID_REPRESENTATIVE_ID",
            "Representative ID is required."));

    private static BadRequestObjectResult InvalidMedicineId() =>
        new(new ApiErrorResponse(
            "INVALID_MEDICINE_ID",
            "Medicine ID must be a positive integer."));

    private static NotFoundObjectResult MedicineNotFound() =>
        new(new ApiErrorResponse(
            "MEDICINE_NOT_FOUND",
            "Medicine was not found."));

    private static ConflictObjectResult AssignmentConflict() =>
        new(new ApiErrorResponse(
            "REPRESENTATIVE_MEDICINE_ALREADY_ASSIGNED",
            "The Medicine is already assigned to this Representative."));

    private static NotFoundObjectResult AssignmentNotFound() =>
        new(new ApiErrorResponse(
            "REPRESENTATIVE_MEDICINE_ASSIGNMENT_NOT_FOUND",
            "The Medicine assignment was not found."));

    private static CompanyAdminRepresentativeMedicineResponse ToResponse(
        Medicine medicine,
        RepresentativeMedicine assignment) =>
        new(
            medicine.Id,
            medicine.Name,
            medicine.Strength,
            medicine.DosageForm,
            medicine.Description,
            medicine.IsActive,
            assignment.AssignedAtUtc);

    private IActionResult OperationFailed() =>
        StatusCode(StatusCodes.Status500InternalServerError,
            new ApiErrorResponse(
                "REPRESENTATIVE_OPERATION_FAILED",
                "The Representative operation could not be completed."));

    private sealed record CompanyAdminIdentity(string UserId, int CompanyId);

    private sealed record TargetRepresentative(
        ApplicationUser User,
        Representative Representative);
}

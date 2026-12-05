namespace MediTrack.Api.Contracts.CompanyAdmin;

public sealed record CompanyAdminRepresentativeResponse(
    string UserId,
    string? Email,
    string FullName,
    string? PhoneNumber,
    string? EmployeeCode,
    bool IsActive,
    bool IsInvitationPending = false);

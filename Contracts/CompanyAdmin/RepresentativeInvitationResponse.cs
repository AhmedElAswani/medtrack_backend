namespace MediTrack.Api.Contracts.CompanyAdmin;

public sealed record RepresentativeInvitationResponse(
    string UserId,
    string? Email,
    string FullName,
    string? PhoneNumber,
    string? EmployeeCode,
    bool IsActive,
    bool IsInvitationPending,
    string DeliveryStatus,
    string? ManualInvitationUrl,
    DateTime ExpiresAtUtc);

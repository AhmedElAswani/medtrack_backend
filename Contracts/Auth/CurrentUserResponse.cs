namespace MediTrack.Api.Contracts.Auth;

public record CurrentUserResponse(
    string Id,
    string? Email,
    string FullName,
    string Role,
    int? CompanyId,
    bool IsActive,
    bool TwoFactorEnabled);

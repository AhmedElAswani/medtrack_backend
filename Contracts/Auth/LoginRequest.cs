namespace MediTrack.Api.Contracts.Auth;

public record LoginRequest(
    string Email,
    string Password,
    string? TwoFactorCode = null,
    string? RecoveryCode = null);

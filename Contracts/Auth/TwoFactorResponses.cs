namespace MediTrack.Api.Contracts.Auth;

public sealed record TwoFactorEnrollmentResponse(
    string Secret,
    string OtpauthUri);

public sealed record TwoFactorRecoveryCodesResponse(
    IReadOnlyList<string> RecoveryCodes);

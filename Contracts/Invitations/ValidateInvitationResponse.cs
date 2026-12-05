namespace MediTrack.Api.Contracts.Invitations;

public sealed record ValidateInvitationResponse(
    string FullName,
    string CompanyName,
    DateTime ExpiresAtUtc);

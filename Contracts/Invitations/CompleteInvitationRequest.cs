namespace MediTrack.Api.Contracts.Invitations;

public sealed record CompleteInvitationRequest(string? Token, string? Password);

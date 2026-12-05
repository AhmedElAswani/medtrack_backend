namespace MediTrack.Api.Services;

public interface IRepresentativeInvitationEmailSender
{
    bool IsConfigured { get; }

    Task SendInvitationAsync(
        string email,
        string fullName,
        string invitationUrl,
        CancellationToken cancellationToken);
}

using System.Net;
using System.Net.Mail;
using System.Text.Encodings.Web;

namespace MediTrack.Api.Services;

public sealed class SmtpRepresentativeInvitationEmailSender(
    IConfiguration configuration) : IRepresentativeInvitationEmailSender
{
    private string? Host => configuration["InvitationEmail:Smtp:Host"];
    private string? FromAddress => configuration["InvitationEmail:FromAddress"];

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(Host)
        && !string.IsNullOrWhiteSpace(FromAddress);

    public async Task SendInvitationAsync(
        string email,
        string fullName,
        string invitationUrl,
        CancellationToken cancellationToken)
    {
        var host = Host;
        var fromAddress = FromAddress;
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(fromAddress))
        {
            throw new InvalidOperationException(
                "Representative invitation email is not configured.");
        }

        var port = configuration.GetValue("InvitationEmail:Smtp:Port", 587);
        var userName = configuration["InvitationEmail:Smtp:UserName"];
        var password = configuration["InvitationEmail:Smtp:Password"];
        var fromName = configuration["InvitationEmail:FromName"] ?? "MedTrack";
        var enableSsl = configuration.GetValue("InvitationEmail:Smtp:EnableSsl", true);
        if (!enableSsl && !string.IsNullOrWhiteSpace(userName))
        {
            throw new InvalidOperationException(
                "SMTP authentication requires TLS.");
        }

        using var message = new MailMessage
        {
            From = new MailAddress(fromAddress, fromName),
            Subject = "Set up your MedTrack Representative account",
            IsBodyHtml = true,
            Body = $"""
                <p>Hello {HtmlEncoder.Default.Encode(fullName)},</p>
                <p>Your company invited you to MedTrack. Use the secure link below
                to set your password. The link expires in 48 hours and can only be used once.</p>
                <p><a href="{HtmlEncoder.Default.Encode(invitationUrl)}">Set up your account</a></p>
                """
        };
        message.To.Add(new MailAddress(email));

        using var client = new SmtpClient(host, port)
        {
            EnableSsl = enableSsl,
            DeliveryMethod = SmtpDeliveryMethod.Network
        };
        if (!string.IsNullOrWhiteSpace(userName))
        {
            client.Credentials = new NetworkCredential(userName, password);
        }

        await client.SendMailAsync(message, cancellationToken);
    }
}

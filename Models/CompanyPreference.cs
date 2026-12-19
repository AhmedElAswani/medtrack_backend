namespace MediTrack.Api.Models;

public class CompanyPreference
{
    public int Id { get; set; }

    public int CompanyId { get; set; }

    public required string UserId { get; set; }

    public required string Language { get; set; }

    public required string ReportFormat { get; set; }

    public bool EmailNotifications { get; set; } = true;

    public bool TaskNotifications { get; set; } = true;

    public DateTime CreatedAtUtc { get; set; }

    public DateTime UpdatedAtUtc { get; set; }
}

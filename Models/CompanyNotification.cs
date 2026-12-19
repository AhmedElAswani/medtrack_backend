namespace MediTrack.Api.Models;

public class CompanyNotification
{
    public int Id { get; set; }

    public int CompanyId { get; set; }

    public required string UserId { get; set; }

    public required string Title { get; set; }

    public required string Message { get; set; }

    public required string Category { get; set; }

    public bool IsRead { get; set; }

    public DateTime CreatedAtUtc { get; set; }
}

namespace MediTrack.Api.Contracts.Representative;

public record RepresentativeTaskListItem(
    int Id,
    DateOnly ScheduledDate,
    bool IsToday,
    string Status,
    RepresentativeTaskCustomerSummary Customer);

public record RepresentativeTaskCustomerSummary(
    int Id,
    string Name,
    string? Address,
    string? Phone);

public record RepresentativeTaskDetail(
    int Id,
    DateOnly ScheduledDate,
    string Status,
    RepresentativeTaskCustomerDetail Customer,
    IReadOnlyList<RepresentativeTaskMedicine> Medicines,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc);

public record RepresentativeTaskCustomerDetail(
    int Id,
    string Name,
    string? Address,
    string? Phone,
    decimal Latitude,
    decimal Longitude);

public record RepresentativeTaskMedicine(
    int MedicineId,
    string Name,
    string? Strength,
    string? DosageForm,
    string? Description);

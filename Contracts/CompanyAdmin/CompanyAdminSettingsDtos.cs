namespace MediTrack.Api.Contracts.CompanyAdmin;

public sealed record CompanyProfileResponse(
    int Id,
    string Name,
    string TimeZoneId,
    bool IsActive);

public sealed record UpdateCompanyProfileRequest(
    string? Name,
    string? TimeZoneId);

public sealed record CompanyPreferenceResponse(
    string Language,
    string ReportFormat,
    bool EmailNotifications,
    bool TaskNotifications);

public sealed record UpdateCompanyPreferenceRequest(
    string? Language,
    string? ReportFormat,
    bool? EmailNotifications,
    bool? TaskNotifications);

public sealed record CompanyNotificationResponse(
    int Id,
    string Title,
    string Message,
    string Category,
    bool IsRead,
    DateTime CreatedAtUtc);

public sealed record CompanyNotificationPageResponse(
    IReadOnlyList<CompanyNotificationResponse> Items,
    int UnreadCount,
    int Page,
    int PageSize,
    int TotalCount);

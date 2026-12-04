namespace MediTrack.Api.Contracts.SystemAdmin;

public sealed record PageResponse<T>(
    IReadOnlyList<T> Items,
    int TotalCount,
    int Page,
    int PageSize);

public sealed record DashboardResponse(
    int TotalCompanies,
    int ActiveCompanies,
    int InactiveCompanies,
    int TotalCompanyAdmins,
    int TotalRepresentatives,
    int ActiveUsers,
    IReadOnlyList<SystemAdminActivityResponse> RecentActivity);

public sealed record CompanySummaryResponse(
    int Id,
    string Name,
    string TimeZoneId,
    bool IsActive,
    DateTime CreatedAtUtc,
    string? PrimaryAdminEmail,
    int CompanyAdminCount,
    int RepresentativeCount);

public sealed record SystemAdminUserResponse(
    string Id,
    string FullName,
    string? Email,
    int? CompanyId,
    string? CompanyName,
    bool IsActive,
    DateTime CreatedAtUtc,
    int? TaskCount = null,
    int? VisitCount = null);

public sealed record CompanyStatisticsResponse(
    int CompanyAdminCount,
    int RepresentativeCount,
    int ActiveUserCount,
    int TaskCount,
    int VisitCount);

public sealed record CompanyDetailsResponse(
    int Id,
    string Name,
    string TimeZoneId,
    bool IsActive,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc,
    string? PrimaryAdminEmail,
    CompanyStatisticsResponse Statistics,
    IReadOnlyList<SystemAdminUserResponse> CompanyAdmins,
    IReadOnlyList<SystemAdminUserResponse> Representatives,
    IReadOnlyList<SystemAdminActivityResponse> RecentActivity);

public sealed record SystemAdminActivityResponse(
    long Id,
    DateTime OccurredAtUtc,
    string ActorName,
    string ActorEmail,
    string Action,
    string EntityType,
    string EntityId,
    int? CompanyId,
    string? CompanyName,
    string? Details);

public sealed record AnalyticsDayResponse(
    DateTime DateUtc,
    int CompanyCount,
    int CompanyAdminCount,
    int RepresentativeCount,
    int VisitCount);

public sealed record AnalyticsResponse(
    int Days,
    IReadOnlyList<AnalyticsDayResponse> DailyActivity);

public sealed record SystemAdminReportResponse(
    int Id,
    int VisitId,
    int CompanyId,
    string CompanyName,
    string CustomerName,
    string RepresentativeName,
    string Status,
    int VersionNumber,
    DateTime SubmittedAtUtc,
    string Summary,
    string? NextStep);

public sealed record UpdateCompanyRequest(string? Name, string? TimeZoneId);

public sealed record SetActiveRequest(bool IsActive);

public sealed record CreateCompanyAdminRequest(
    int CompanyId,
    string? FullName,
    string? Email,
    string? InitialPassword);

public sealed record UpdateSystemAdminProfileRequest(string? FullName);

public sealed record ChangeSystemAdminPasswordRequest(
    string? CurrentPassword,
    string? NewPassword);

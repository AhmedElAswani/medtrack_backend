namespace MediTrack.Api.Contracts.CompanyAdmin;

public sealed record AddRepresentativeRequest(
    string? Email,
    string? FullName,
    string? PhoneNumber,
    string? EmployeeCode);

using MediTrack.Api.Data;
using MediTrack.Api.Models;
using Microsoft.EntityFrameworkCore;
using Task = System.Threading.Tasks.Task;

namespace MediTrack.Api.Services;

public static class CompanyAdminNotificationWriter
{
    private const string ReportSubmittedTitle = "Visit report submitted";

    public static async Task AddTaskNotificationAsync(
        ApplicationDbContext context,
        int companyId,
        string title,
        string message,
        CancellationToken cancellationToken = default)
    {
        var recipientIds = await context.Users
            .AsNoTracking()
            .Where(user =>
                user.CompanyId == companyId
                && user.Role == "CompanyAdmin"
                && user.IsActive)
            .Select(user => user.Id)
            .ToListAsync(cancellationToken);
        if (recipientIds.Count == 0)
        {
            return;
        }

        var taskNotificationsDisabledFor = await context.CompanyPreferences
            .AsNoTracking()
            .Where(preference =>
                preference.CompanyId == companyId
                && !preference.TaskNotifications
                && recipientIds.Contains(preference.UserId))
            .Select(preference => preference.UserId)
            .ToListAsync(cancellationToken);
        var disabledRecipients = taskNotificationsDisabledFor.ToHashSet(
            StringComparer.Ordinal);
        var createdAtUtc = DateTime.UtcNow;

        context.CompanyNotifications.AddRange(recipientIds
            .Where(userId => !disabledRecipients.Contains(userId))
            .Select(userId => new CompanyNotification
            {
                CompanyId = companyId,
                UserId = userId,
                Title = title,
                Message = message,
                Category = "tasks",
                IsRead = false,
                CreatedAtUtc = createdAtUtc
            }));
    }

    public static async Task AddReportSubmittedNotificationAsync(
        ApplicationDbContext context,
        int companyId,
        int reportId,
        CancellationToken cancellationToken = default)
    {
        var recipientIds = await context.Users
            .AsNoTracking()
            .Where(user =>
                user.CompanyId == companyId
                && user.Role == "CompanyAdmin"
                && user.IsActive)
            .Select(user => user.Id)
            .ToListAsync(cancellationToken);
        if (recipientIds.Count == 0)
        {
            return;
        }

        var message = $"Visit report {reportId} was submitted for review.";
        var existingNotifications = await context.CompanyNotifications
            .Where(notification =>
                notification.CompanyId == companyId
                && recipientIds.Contains(notification.UserId)
                && notification.Title == ReportSubmittedTitle
                && notification.Message == message)
            .ToListAsync(cancellationToken);
        var existingRecipientIds = existingNotifications
            .Select(notification => notification.UserId)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var notification in existingNotifications)
        {
            notification.Category = "system";
        }

        var createdAtUtc = DateTime.UtcNow;
        context.CompanyNotifications.AddRange(recipientIds
            .Where(userId => !existingRecipientIds.Contains(userId))
            .Select(userId => new CompanyNotification
            {
                CompanyId = companyId,
                UserId = userId,
                Title = ReportSubmittedTitle,
                Message = message,
                Category = "system",
                IsRead = false,
                CreatedAtUtc = createdAtUtc
            }));
    }
}

using MediTrack.Api.Data;
using MediTrack.Api.Models;
using Microsoft.EntityFrameworkCore;
using Task = System.Threading.Tasks.Task;

namespace MediTrack.Api.Services;

public static class CompanyAdminNotificationWriter
{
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
}

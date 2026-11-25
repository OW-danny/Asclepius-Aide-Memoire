using MedReminder.Data;
using Plugin.LocalNotification;
using Plugin.LocalNotification.Core.Models;

namespace Asclepius.App.Services;

public class NotificationService
{
    private readonly AppDatabase _database;

    public NotificationService(AppDatabase database)
    {
        _database = database;
    }

    // 1. Check & Ask Permission (Required on Android 13+ and iOS)
    public async Task<bool> EnsurePermissionAsync()
    {
        try
        {
            if (!await LocalNotificationCenter.Current.AreNotificationsEnabled())
            {
                return await LocalNotificationCenter.Current.RequestNotificationPermission();
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    // 2. Quick 5-Second Test Alarm (To verify your device works right now!)
    public async Task<(bool Ok, string Message)> SendTestAlarmAsync()
    {
        try
        {
            var granted = await EnsurePermissionAsync();
            if (!granted)
                return (false, "Notification permission was denied.");

            var request = new NotificationRequest
            {
                NotificationId = 9999,
                Title = "⚕️ Asclepius Reminder Test",
                Subtitle = "Time for your medicine",
                Description = "Amoxicillin 500mg - Take 1 tablet after food",
                Schedule = new NotificationRequestSchedule
                {
                    NotifyTime = DateTime.Now.AddSeconds(5)
                }
            };

            await LocalNotificationCenter.Current.Show(request);
            return (true, "Test alarm scheduled! Wait 5 seconds (or minimize the app) to see it pop up!");
        }
        catch (Exception ex)
        {
            return (false, $"Could not schedule notification: {ex.Message}");
        }
    }
    public async Task SendLowStockAlertAsync(string medicineName, string remainingDisplay)
    {
        try
        {
            if (!await EnsurePermissionAsync()) return;

            var request = new NotificationRequest
            {
                NotificationId = Math.Abs($"low_{medicineName}".GetHashCode()),
                Title = "⚠️ Low Medicine Supply!",
                Subtitle = medicineName,
                Description = $"You are running low on {medicineName} ({remainingDisplay} left). Time to refill!",
                Schedule = new NotificationRequestSchedule
                {
                    NotifyTime = DateTime.Now.AddSeconds(1)
                }
            };

            await LocalNotificationCenter.Current.Show(request);
        }
        catch
        {
            // Ignore on unsupported desktop targets
        }
    }

    // 3. Schedule Next Pending DoseLogs (Respects iOS 64-Notification Limit!)
    public async Task RefreshUpcomingAlarmsAsync()
    {
        var settings = await (await _database.GetAsync()).FindAsync<UserSettings>(1);
        if (settings != null && !settings.NotificationsEnabled)
        {
            LocalNotificationCenter.Current.CancelAll();
            return;
        }

        if (!await EnsurePermissionAsync())
            return;

        var db = await _database.GetAsync();
        var nowUtc = DateTime.UtcNow;
        var windowEndUtc = nowUtc.AddDays(3); // Only next 3 days

        var upcoming = await db.Table<DoseLog>()
            .Where(d => !d.IsDeleted && d.Status == DoseStatus.Pending && d.ScheduledAt > nowUtc && d.ScheduledAt <= windowEndUtc)
            .OrderBy(d => d.ScheduledAt)
            .Take(50) // Safe buffer under iOS's 64-notification limit
            .ToListAsync();

        // Clear old pending schedules and re-register cleanly
        LocalNotificationCenter.Current.CancelAll();

        foreach (var dose in upcoming)
        {
            // Convert DoseLog Guid to a stable integer NotificationId
            int notifId = Math.Abs(dose.Id.GetHashCode());
            var localTime = dose.ScheduledAt.ToLocalTime();

            var request = new NotificationRequest
            {
                NotificationId = notifId,
                Title = $"💊 Time for {dose.MedicineName}",
                Description = string.IsNullOrEmpty(dose.Dosage)
                    ? "Tap to mark Taken, Skipped, or Snoozed."
                    : $"Dosage: {dose.Dosage} — Tap to log dose.",
                ReturningData = dose.Id.ToString(),
                Schedule = new NotificationRequestSchedule
                {
                    NotifyTime = localTime
                }
            };

            try
            {
                await LocalNotificationCenter.Current.Show(request);
            }
            catch
            {
                // Avoid crashing if exact-alarm permission is restricted on Android 14+
            }
        }
    }
}


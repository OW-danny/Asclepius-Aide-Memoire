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

    // 1. Check & Ask Permission (Android 13+ / iOS; Windows doesn't use mobile runtime prompts)
    public async Task<bool> EnsurePermissionAsync()
    {
        try
        {
#if ANDROID || IOS
            if (!await LocalNotificationCenter.Current.AreNotificationsEnabled())
            {
                return await LocalNotificationCenter.Current.RequestNotificationPermission();
            }
            return true;
#else
            // On Windows, mobile permission prompts aren't supported and often return false
            await Task.CompletedTask;
            return true;
#endif
        }
        catch
        {
            return false;
        }
    }

    // 2. Quick 5-Second Test Alarm
    public async Task<(bool Ok, string Message)> SendTestAlarmAsync()
    {
        try
        {
            var granted = await EnsurePermissionAsync();
            if (!granted)
                return (false, "Notification permission was denied. Enable Notifications in Phone Settings → Apps → Asclepius.");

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

            var sent = await LocalNotificationCenter.Current.Show(request);
            if (!sent)
            {
                return (false, "Windows blocked the local toast (check Windows Settings → System → Notifications, or test on Android Emulator/Phone!).");
            }

            return (true, "Test alarm scheduled! Wait 5 seconds (or minimize the app) to see it pop up!");
        }
        catch (Exception ex)
        {
            return (false, $"Could not schedule notification: {ex.Message}");
        }
    }

    // 3. Low Supply Alert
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
        catch { }
    }

    // 4. Snooze Alarm
    public async Task ScheduleSnoozeAlarmAsync(DoseLog dose, DateTime snoozeUntilUtc)
    {
        try
        {
            if (!await EnsurePermissionAsync()) return;

            var request = new NotificationRequest
            {
                NotificationId = Math.Abs($"snooze_{dose.Id}".GetHashCode()),
                Title = $"💤 Snoozed Reminder: {dose.MedicineName}",
                Description = string.IsNullOrEmpty(dose.Dosage)
                    ? "Your snoozed medicine reminder is due now!"
                    : $"Time for {dose.Dosage} of {dose.MedicineName}",
                Schedule = new NotificationRequestSchedule
                {
                    NotifyTime = snoozeUntilUtc.ToLocalTime()
                }
            };

            await LocalNotificationCenter.Current.Show(request);
        }
        catch { }
    }

    // 5. Refresh Next 3 Days of Pending Alarms (iOS 64-limit safe)
    public async Task RefreshUpcomingAlarmsAsync()
    {
        var db = await _database.GetAsync();
        var settings = await db.FindAsync<UserSettings>(1);
        if (settings != null && !settings.NotificationsEnabled)
        {
            LocalNotificationCenter.Current.CancelAll();
            return;
        }

        if (!await EnsurePermissionAsync())
            return;

        var nowUtc = DateTime.UtcNow;
        var windowEndUtc = nowUtc.AddDays(3);

        var upcoming = await db.Table<DoseLog>()
            .Where(d => !d.IsDeleted && d.Status == DoseStatus.Pending && d.ScheduledAt > nowUtc && d.ScheduledAt <= windowEndUtc)
            .OrderBy(d => d.ScheduledAt)
            .Take(50)
            .ToListAsync();

        LocalNotificationCenter.Current.CancelAll();

        foreach (var dose in upcoming)
        {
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
            catch { }
        }
    }
}
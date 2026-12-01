using MedReminder.Data;
using SQLite;


namespace Asclepius.App.Services;

public class DoseItemView
{
    public DoseLog Log { get; set; } = new();
    public Medicine? Medicine { get; set; }
}
public class ReminderManagerView
{
    public Guid MedicineId { get; set; }
    public string MedicineName { get; set; } = "";
    public string Dosage { get; set; } = "";
    public int AlarmCount { get; set; }
    public string TimesSummary { get; set; } = "";
    public int DaysOfWeek { get; set; }
    public bool IsEnabled { get; set; }
}

public class ReminderRuleView
{
    public Reminder Rule { get; set; } = new();
    public string MedicineName { get; set; } = "";
    public string Dosage { get; set; } = "";
}

public class DoseSchedulerService
{
    private readonly AppDatabase _database;
    private readonly NotificationService _notifications;

    public DoseSchedulerService(AppDatabase database, NotificationService notifications)
    {
        _database = database;
        _notifications = notifications;
    }

    private static int DayToBit(DayOfWeek day) => day switch
    {
        DayOfWeek.Monday => 1,
        DayOfWeek.Tuesday => 2,
        DayOfWeek.Wednesday => 4,
        DayOfWeek.Thursday => 8,
        DayOfWeek.Friday => 16,
        DayOfWeek.Saturday => 32,
        DayOfWeek.Sunday => 64,
        _ => 0
    };

    // 1. Add (or update) a Reminder rule without creating duplicates
    public async Task AddReminderAsync(Guid medicineId, TimeSpan timeOfDay, int daysOfWeek = 127)
    {
        var db = await _database.GetAsync();
        var med = await db.FindAsync<Medicine>(medicineId);
        if (med == null) return;

        var existingRules = await db.Table<Reminder>()
            .Where(r => !r.IsDeleted && r.MedicineId == medicineId)
            .ToListAsync();

        var duplicate = existingRules.FirstOrDefault(r => r.TimeOfDay == timeOfDay);
        if (duplicate != null)
        {
            duplicate.DaysOfWeek = daysOfWeek;
            duplicate.IsEnabled = true;
            duplicate.Touch();
            await db.UpdateAsync(duplicate);

            await ActivityLogger.LogAsync(db, ActivityAction.ReminderChanged, "Reminder", duplicate.Id,
                $"Updated reminder for {med.Name} at {timeOfDay:hh\\:mm}");
        }
        else
        {
            var rule = new Reminder
            {
                MedicineId = medicineId,
                TimeOfDay = timeOfDay,
                DaysOfWeek = daysOfWeek,
                IsEnabled = true
            };
            rule.Touch();
            await db.InsertAsync(rule);

            await ActivityLogger.LogAsync(db, ActivityAction.ReminderAdded, "Reminder", rule.Id,
                $"Added reminder for {med.Name} at {timeOfDay:hh\\:mm}");
        }

        await SyncPendingDosesAndAlarmsAsync();
    }

    // 2. Flip overdue Pending doses to Missed, generate next 3 days of Pending DoseLogs, & schedule phone alarms
    public async Task SyncPendingDosesAndAlarmsAsync()
    {
        var db = await _database.GetAsync();
        var nowUtc = DateTime.UtcNow;

        var pendingLogs = await db.Table<DoseLog>()
            .Where(d => !d.IsDeleted && d.Status == DoseStatus.Pending)
            .ToListAsync();

        foreach (var old in pendingLogs.Where(d => d.ScheduledAt < nowUtc.AddHours(-2)))
        {
            old.Status = DoseStatus.Missed;
            old.Touch();
            await db.UpdateAsync(old);
        }

        var activeMeds = (await db.Table<Medicine>().Where(m => !m.IsDeleted && m.IsActive).ToListAsync())
            .ToDictionary(m => m.Id);

        var enabledRules = await db.Table<Reminder>()
            .Where(r => !r.IsDeleted && r.IsEnabled)
            .ToListAsync();

        var existingLogs = await db.Table<DoseLog>().ToListAsync();

        for (int dayOffset = 0; dayOffset <= 3; dayOffset++)
        {
            var localDate = DateTime.Today.AddDays(dayOffset);
            int bit = DayToBit(localDate.DayOfWeek);

            foreach (var rule in enabledRules)
            {
                if ((rule.DaysOfWeek & bit) == 0) continue;
                if (!activeMeds.TryGetValue(rule.MedicineId, out var med)) continue;
                if (localDate < med.StartDate.Date) continue;
                if (med.EndDate.HasValue && localDate > med.EndDate.Value.Date) continue;

                var scheduledLocal = localDate.Add(rule.TimeOfDay);
                var scheduledUtc = DateTime.SpecifyKind(scheduledLocal, DateTimeKind.Local).ToUniversalTime();
                if (scheduledUtc < DateTime.UtcNow.AddMinutes(-1))
                    continue;

                bool alreadyExists = existingLogs.Any(l =>
                    l.ReminderId == rule.Id &&
                    Math.Abs((l.ScheduledAt - scheduledUtc).TotalMinutes) < 2);

                if (!alreadyExists)
                {
                    var newLog = new DoseLog
                    {
                        MedicineId = med.Id,
                        ReminderId = rule.Id,
                        MedicineName = med.Name,
                        Dosage = med.Dosage,
                        ScheduledAt = scheduledUtc,
                        Status = DoseStatus.Pending
                    };
                    newLog.Touch();
                    await db.InsertAsync(newLog);
                    existingLogs.Add(newLog);
                }
            }
        }

        await _notifications.RefreshUpcomingAlarmsAsync();
    }
    // 3. Get TODAY'S doses (until 23:59) + ONLY 1 upcoming dose from TOMORROW (per medicine)
    public async Task<List<DoseItemView>> GetUpcomingAndDueDosesAsync()
    {
        await SyncPendingDosesAndAlarmsAsync();

        var db = await _database.GetAsync();
        var meds = (await db.Table<Medicine>().Where(m => !m.IsDeleted).ToListAsync())
            .ToDictionary(m => m.Id);

        var todayStartUtc = DateTime.Today.ToUniversalTime();
        var tomorrowStartUtc = DateTime.Today.AddDays(1).ToUniversalTime();
        var dayAfterTomorrowUtc = DateTime.Today.AddDays(2).ToUniversalTime();

        var windowLogs = await db.Table<DoseLog>()
            .Where(d => !d.IsDeleted && d.ScheduledAt >= todayStartUtc && d.ScheduledAt < dayAfterTomorrowUtc)
            .OrderBy(d => d.ScheduledAt)
            .ToListAsync();

        // All doses for today (00:00 -> 23:59:59)
        var todayDoses = windowLogs
            .Where(d => d.ScheduledAt < tomorrowStartUtc)
            .ToList();

        // Only 1 earliest dose from tomorrow (per medicine)
        var tomorrowFirst = windowLogs
            .Where(d => d.ScheduledAt >= tomorrowStartUtc)
            .GroupBy(d => d.MedicineId)
            .Select(g => g.OrderBy(d => d.ScheduledAt).First())
            .ToList();

        var visibleLogs = todayDoses
            .Concat(tomorrowFirst)
            .OrderBy(d => d.ScheduledAt)
            .ToList();

        return visibleLogs.Select(l => new DoseItemView
        {
            Log = l,
            Medicine = meds.GetValueOrDefault(l.MedicineId)
        }).ToList();
    }

    // 4. Get all configured Reminder Rules
    public async Task<List<ReminderRuleView>> GetReminderRulesAsync()
    {
        var db = await _database.GetAsync();
        var meds = (await db.Table<Medicine>().Where(m => !m.IsDeleted).ToListAsync())
            .ToDictionary(m => m.Id);
        var rules = await db.Table<Reminder>().Where(r => !r.IsDeleted).ToListAsync();

        return rules.Select(r =>
        {
            meds.TryGetValue(r.MedicineId, out var med);
            return new ReminderRuleView
            {
                Rule = r,
                MedicineName = med?.Name ?? "Deleted Medicine",
                Dosage = med?.Dosage ?? ""
            };
        }).ToList();
    }

    // 5. MARK DOSE AS TAKEN -> Updates DoseLog AND deducts Pill/Syrup/Cream stock atomically!
    public async Task<(bool LowStock, string Message)> MarkDoseTakenAsync(Guid doseLogId)
    {
        var db = await _database.GetAsync();
        bool isLow = false;
        string medName = "";
        string remainingText = "";

        await db.RunInTransactionAsync(conn =>
        {
            var log = conn.Find<DoseLog>(doseLogId);
            if (log == null || log.Status == DoseStatus.Taken) return;

            log.Status = DoseStatus.Taken;
            log.TakenAt = DateTime.UtcNow;
            log.SnoozedUntil = null;
            log.Touch();
            conn.Update(log);

            var med = conn.Find<Medicine>(log.MedicineId);
            if (med == null) return;

            medName = med.Name;
            var baseType = conn.Find<MedicineType>(med.MedicineTypeId);
            decimal currentLeft = med.StockQuantity;

            if (baseType?.Category == MedicineCategory.Pill)
            {
                var pill = conn.Find<Pill>(med.MedicineTypeId);
                if (pill != null)
                {
                    pill.NumberOfIntakes = Math.Max(0, pill.NumberOfIntakes - (int)Math.Ceiling(med.DoseAmount));
                    pill.Touch();
                    conn.Update(pill);
                    currentLeft = pill.NumberOfIntakes;
                    remainingText = pill.FormatStock(currentLeft);
                }
            }
            else if (baseType?.Category == MedicineCategory.Syrup)
            {
                var syrup = conn.Find<Syrup>(med.MedicineTypeId);
                if (syrup != null)
                {
                    syrup.Cc = Math.Max(0, syrup.Cc - med.DoseAmount);
                    syrup.Touch();
                    conn.Update(syrup);
                    currentLeft = syrup.Cc;
                    remainingText = syrup.FormatStock(currentLeft);
                }
            }
            else
            {
                med.StockQuantity = Math.Max(0, med.StockQuantity - med.DoseAmount);
                currentLeft = med.StockQuantity;
                remainingText = $"{currentLeft:0.##} applications";
            }

            med.StockQuantity = currentLeft;
            med.PrescribedRemaining = Math.Max(0, med.PrescribedRemaining - med.DoseAmount);
            med.Touch();
            conn.Update(med);

            isLow = currentLeft <= med.LowStockThreshold;
        });

        await _notifications.RefreshUpcomingAlarmsAsync();

        if (isLow && !string.IsNullOrEmpty(medName))
        {
            await _notifications.SendLowStockAlertAsync(medName, remainingText);
            return (true, $"Marked Taken! ⚠️ LOW SUPPLY ALERT: Only {remainingText} left for {medName}!");
        }

        return (false, string.IsNullOrEmpty(medName)
            ? "Dose marked as Taken!"
            : $"Marked {medName} Taken! Stock remaining: {remainingText}.");
    }

    // 6. SKIP OR SNOOZE A DOSE
    public async Task SkipDoseAsync(Guid doseLogId)
    {
        var db = await _database.GetAsync();
        var log = await db.FindAsync<DoseLog>(doseLogId);
        if (log == null) return;

        log.Status = DoseStatus.Skipped;
        log.Touch();
        await db.UpdateAsync(log);
        await _notifications.RefreshUpcomingAlarmsAsync();
    }

    public async Task SnoozeDoseAsync(Guid doseLogId, int minutes = 15)
    {
        var db = await _database.GetAsync();
        var log = await db.FindAsync<DoseLog>(doseLogId);
        if (log == null) return;

        var snoozeUntilUtc = DateTime.UtcNow.AddMinutes(minutes);
        log.Status = DoseStatus.Snoozed;
        log.SnoozedUntil = snoozeUntilUtc;
        log.Touch();
        await db.UpdateAsync(log);

        await _notifications.ScheduleSnoozeAlarmAsync(log, snoozeUntilUtc);
    }

    // 7. ENABLE/DISABLE OR DELETE A REMINDER RULE
    public async Task ToggleReminderAsync(Guid reminderId)
    {
        var db = await _database.GetAsync();
        var rule = await db.FindAsync<Reminder>(reminderId);
        if (rule == null) return;

        rule.IsEnabled = !rule.IsEnabled;
        rule.Touch();
        await db.UpdateAsync(rule);

        await ActivityLogger.LogAsync(db, ActivityAction.ReminderChanged, "Reminder", rule.Id,
            $"Reminder {(rule.IsEnabled ? "enabled" : "disabled")}.");

        await SyncPendingDosesAndAlarmsAsync();
    }
    // 8. SOFT-DELETE A SINGLE DOSE LOG
    public async Task DeleteDoseLogAsync(Guid doseLogId)
    {
        var db = await _database.GetAsync();
        var log = await db.FindAsync<DoseLog>(doseLogId);
        if (log == null) return;

        log.IsDeleted = true;
        log.Touch();
        await db.UpdateAsync(log);
    }

    // Generate all N daily reminder times for a medicine (replaces old rules for that med)
    public async Task GenerateDailyAlarmsAsync(Guid medicineId, List<TimeSpan> timesOfDay, int daysOfWeek = 127)
    {
        var db = await _database.GetAsync();
        var med = await db.FindAsync<Medicine>(medicineId);
        if (med == null) return;

        // Soft-delete old rules & future un-taken logs for this medicine so it stays clean
        var oldRules = await db.Table<Reminder>().Where(r => !r.IsDeleted && r.MedicineId == medicineId).ToListAsync();
        foreach (var old in oldRules)
        {
            old.IsDeleted = true;
            old.IsEnabled = false;
            old.Touch();
            await db.UpdateAsync(old);
        }

        var todayStartUtc = DateTime.Today.ToUniversalTime();
        var futureLogs = (await db.Table<DoseLog>().Where(d => !d.IsDeleted && d.MedicineId == medicineId).ToListAsync())
            .Where(d => d.Status == DoseStatus.Pending ||
                        d.Status == DoseStatus.Snoozed ||
                        (d.Status == DoseStatus.Missed && d.ScheduledAt >= todayStartUtc));
        foreach (var log in futureLogs)
        {
            log.IsDeleted = true;
            log.Touch();
            await db.UpdateAsync(log);
        }

        foreach (var time in timesOfDay.Distinct().OrderBy(t => t))
        {
            var rule = new Reminder
            {
                MedicineId = medicineId,
                TimeOfDay = time,
                DaysOfWeek = daysOfWeek,
                IsEnabled = true
            };
            rule.Touch();
            await db.InsertAsync(rule);
        }

        await ActivityLogger.LogAsync(db, ActivityAction.ReminderAdded, "Medicine", medicineId,
            $"Generated {timesOfDay.Count} daily alarms for {med.Name}.");

        await SyncPendingDosesAndAlarmsAsync();
    }

    // Groups all reminders for a medicine into ONE Alarm Manager card!
    public async Task<List<ReminderManagerView>> GetReminderManagersAsync()
    {
        var db = await _database.GetAsync();
        var meds = (await db.Table<Medicine>().Where(m => !m.IsDeleted).ToListAsync())
            .ToDictionary(m => m.Id);
        var rules = await db.Table<Reminder>().Where(r => !r.IsDeleted).ToListAsync();

        return rules
            .GroupBy(r => r.MedicineId)
            .Select(g =>
            {
                meds.TryGetValue(g.Key, out var med);
                var orderedTimes = g.OrderBy(r => r.TimeOfDay)
                    .Select(r => DateTime.Today.Add(r.TimeOfDay).ToString("HH:mm"));
                return new ReminderManagerView
                {
                    MedicineId = g.Key,
                    MedicineName = med?.Name ?? "Deleted Medicine",
                    Dosage = med?.Dosage ?? "",
                    AlarmCount = g.Count(),
                    TimesSummary = string.Join(", ", orderedTimes),
                    DaysOfWeek = g.First().DaysOfWeek,
                    IsEnabled = g.Any(r => r.IsEnabled)
                };
            })
            .ToList();
    }

    public async Task ToggleMedicineRemindersAsync(Guid medicineId)
    {
        var db = await _database.GetAsync();
        var rules = await db.Table<Reminder>().Where(r => !r.IsDeleted && r.MedicineId == medicineId).ToListAsync();
        bool turnOn = !rules.Any(r => r.IsEnabled);

        foreach (var r in rules)
        {
            r.IsEnabled = turnOn;
            r.Touch();
            await db.UpdateAsync(r);
        }

        await ActivityLogger.LogAsync(db, ActivityAction.ReminderChanged, "Medicine", medicineId,
            $"Alarm manager {(turnOn ? "enabled" : "paused")} ({rules.Count} alarms).");

        await SyncPendingDosesAndAlarmsAsync();
    }

    public async Task DeleteMedicineRemindersAsync(Guid medicineId)
    {
        var db = await _database.GetAsync();
        var rules = await db.Table<Reminder>().Where(r => !r.IsDeleted && r.MedicineId == medicineId).ToListAsync();
        foreach (var r in rules)
        {
            r.IsDeleted = true;
            r.IsEnabled = false;
            r.Touch();
            await db.UpdateAsync(r);
        }

        var pending = (await db.Table<DoseLog>().Where(d => !d.IsDeleted && d.MedicineId == medicineId).ToListAsync())
            .Where(d => d.Status == DoseStatus.Pending || d.Status == DoseStatus.Snoozed);
        foreach (var p in pending)
        {
            p.IsDeleted = true;
            p.Touch();
            await db.UpdateAsync(p);
        }

        await ActivityLogger.LogAsync(db, ActivityAction.ReminderDeleted, "Medicine", medicineId,
            $"Deleted alarm manager ({rules.Count} alarms).");

        await SyncPendingDosesAndAlarmsAsync();
    }

    // 9. CLEAR ALL COMPLETED / SKIPPED LOGS AT ONCE
    public async Task ClearCompletedDosesAsync()
    {
        var db = await _database.GetAsync();
        var activeLogs = await db.Table<DoseLog>().Where(d => !d.IsDeleted).ToListAsync();
        var completed = activeLogs.Where(d => d.Status == DoseStatus.Taken || d.Status == DoseStatus.Skipped);

        foreach (var log in completed)
        {
            log.IsDeleted = true;
            log.Touch();
            await db.UpdateAsync(log);
        }
    }

    public async Task DeleteReminderAsync(Guid reminderId)
    {
        var db = await _database.GetAsync();
        var rule = await db.FindAsync<Reminder>(reminderId);
        if (rule == null) return;

        rule.IsDeleted = true;
        rule.IsEnabled = false;
        rule.Touch();
        await db.UpdateAsync(rule);

        await ActivityLogger.LogAsync(db, ActivityAction.ReminderDeleted, "Reminder", rule.Id, "Reminder deleted.");
        await SyncPendingDosesAndAlarmsAsync();
    }
}
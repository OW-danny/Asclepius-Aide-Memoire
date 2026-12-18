using MedReminder.Data;
using SQLite;

namespace Asclepius.App.Services;

public class DoseItemView
{
    public DoseLog Log { get; set; } = new();
    public Medicine? Medicine { get; set; }
    public int SnoozeMinutes => (Medicine != null && Medicine.SnoozeMinutes > 0) ? Medicine.SnoozeMinutes : 15;
}

public class ReminderRuleView
{
    public Reminder Rule { get; set; } = new();
    public string MedicineName { get; set; } = "";
    public string Dosage { get; set; } = "";
}

public class ManagerRuleItem
{
    public Guid ReminderId { get; set; }
    public TimeSpan TimeOfDay { get; set; }
    public bool IsEnabled { get; set; }
}

public class ManagerIntakeSlot
{
    public int Index { get; set; }
    public string TimeText { get; set; } = "";
    public bool IsTakenToday { get; set; }
    public Guid? PendingDoseLogId { get; set; }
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
    public int SnoozeMinutes { get; set; } = 15;
    public List<ManagerRuleItem> Rules { get; set; } = new();
    public List<ManagerIntakeSlot> TodaySlots { get; set; } = new();
}

public class DoseSchedulerService
{
    private readonly AppDatabase _database;
    private readonly NotificationService _notifications;
    private readonly IAuthService _auth;

    public DoseSchedulerService(AppDatabase database, NotificationService notifications, IAuthService auth)
    {
        _database = database;
        _notifications = notifications;
        _auth = auth;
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

    // 1. Add (or update) a single Reminder rule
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
                OwnerUserId = med.OwnerUserId ?? _auth.CurrentUserId,
                IsEnabled = true
            };
            rule.Touch();
            await db.InsertAsync(rule);

            await ActivityLogger.LogAsync(db, ActivityAction.ReminderAdded, "Reminder", rule.Id,
                $"Added reminder for {med.Name} at {timeOfDay:hh\\:mm}");
        }

        await SyncPendingDosesAndAlarmsAsync();
    }

    // 2. Generate all N daily reminder times for a medicine
    public async Task GenerateDailyAlarmsAsync(Guid medicineId, List<TimeSpan> timesOfDay, int daysOfWeek = 127)
    {
        var db = await _database.GetAsync();
        var med = await db.FindAsync<Medicine>(medicineId);
        if (med == null) return;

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
                OwnerUserId = med.OwnerUserId ?? _auth.CurrentUserId,
                IsEnabled = true
            };
            rule.Touch();
            await db.InsertAsync(rule);
        }

        await ActivityLogger.LogAsync(db, ActivityAction.ReminderAdded, "Medicine", medicineId,
            $"Generated {timesOfDay.Count} daily alarms for {med.Name}.");

        await SyncPendingDosesAndAlarmsAsync();
    }

    // 3. Flip overdue Pending doses to Missed, generate future Pending DoseLogs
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
                        OwnerUserId = med.OwnerUserId ?? _auth.CurrentUserId,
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

    // 4. Get TODAY'S doses (until 23:59) + ONLY 1 upcoming dose from TOMORROW (per medicine)
    public async Task<List<DoseItemView>> GetUpcomingAndDueDosesAsync()
    {
        await SyncPendingDosesAndAlarmsAsync();

        var db = await _database.GetAsync();
        var uid = _auth.CurrentUserId;
        var meds = (await db.Table<Medicine>().Where(m => !m.IsDeleted).ToListAsync())
            .Where(m => uid.HasValue && m.OwnerUserId == uid.Value)
            .ToDictionary(m => m.Id);

        var activeReminderIds = (await db.Table<Reminder>().Where(r => !r.IsDeleted).ToListAsync())
            .Select(r => r.Id)
            .ToHashSet();

        var todayStartUtc = DateTime.Today.ToUniversalTime();
        var tomorrowStartUtc = DateTime.Today.AddDays(1).ToUniversalTime();
        var dayAfterTomorrowUtc = DateTime.Today.AddDays(2).ToUniversalTime();

        var windowLogs = await db.Table<DoseLog>()
            .Where(d => !d.IsDeleted && d.ScheduledAt >= todayStartUtc && d.ScheduledAt < dayAfterTomorrowUtc)
            .OrderBy(d => d.ScheduledAt)
            .ToListAsync();

        var todayDoses = windowLogs
            .Where(d => d.ScheduledAt < tomorrowStartUtc)
            .ToList();

        var tomorrowFirst = windowLogs
            .Where(d => d.ScheduledAt >= tomorrowStartUtc)
            .GroupBy(d => d.MedicineId)
            .Select(g => g.OrderBy(d => d.ScheduledAt).First())
            .ToList();

        var visibleLogs = todayDoses
         .Concat(tomorrowFirst)
         .Where(l =>
             (uid.HasValue && l.OwnerUserId == uid.Value) &&
             (l.Status == DoseStatus.Taken ||
              l.Status == DoseStatus.Skipped ||
              (meds.ContainsKey(l.MedicineId) &&
               (!l.ReminderId.HasValue || activeReminderIds.Contains(l.ReminderId.Value)))))
         .OrderBy(d => d.ScheduledAt)
         .ToList();

        return visibleLogs.Select(l => new DoseItemView
        {
            Log = l,
            Medicine = meds.GetValueOrDefault(l.MedicineId)
        }).ToList();
    }

    // 5. Groups all reminders for a medicine into ONE interactive Reminder Manager card
    public async Task<List<ReminderManagerView>> GetReminderManagersAsync()
    {
        var db = await _database.GetAsync();
        var uid = _auth.CurrentUserId;
        var meds = (await db.Table<Medicine>().Where(m => !m.IsDeleted).ToListAsync())
            .Where(m => uid.HasValue && m.OwnerUserId == uid.Value)
            .ToDictionary(m => m.Id);
        var rules = (await db.Table<Reminder>().Where(r => !r.IsDeleted).ToListAsync())
            .Where(r => meds.ContainsKey(r.MedicineId))
            .ToList();

        var todayStartUtc = DateTime.Today.ToUniversalTime();
        var tomorrowStartUtc = DateTime.Today.AddDays(1).ToUniversalTime();
        var todayLogs = await db.Table<DoseLog>()
            .Where(d => !d.IsDeleted && d.ScheduledAt >= todayStartUtc && d.ScheduledAt < tomorrowStartUtc)
            .ToListAsync();

        return rules
            .GroupBy(r => r.MedicineId)
            .Select(g =>
            {
                meds.TryGetValue(g.Key, out var med);
                var orderedRules = g.OrderBy(r => r.TimeOfDay).ToList();

                DateTime resetFloorUtc = (med?.LastResetAt.HasValue == true && med.LastResetAt.Value > todayStartUtc)
                    ? DateTime.SpecifyKind(med.LastResetAt.Value, DateTimeKind.Utc)
                    : todayStartUtc;

                var medLogsToday = todayLogs.Where(l => l.MedicineId == g.Key).ToList();
                var takenAfterReset = medLogsToday
                    .Where(l => l.Status == DoseStatus.Taken && (l.TakenAt ?? l.ScheduledAt) > resetFloorUtc)
                    .ToList();

                int adHocTakenLeft = takenAfterReset.Count(l => !l.ReminderId.HasValue);
                var slots = new List<ManagerIntakeSlot>();

                for (int i = 0; i < orderedRules.Count; i++)
                {
                    var rule = orderedRules[i];
                    bool isTaken = takenAfterReset.Any(l => l.ReminderId == rule.Id);
                    if (!isTaken && adHocTakenLeft > 0)
                    {
                        isTaken = true;
                        adHocTakenLeft--;
                    }

                    var matchingDue = medLogsToday.FirstOrDefault(l =>
                        l.ReminderId == rule.Id &&
                        (l.Status == DoseStatus.Pending || l.Status == DoseStatus.Snoozed || l.Status == DoseStatus.Missed));

                    slots.Add(new ManagerIntakeSlot
                    {
                        Index = i + 1,
                        TimeText = DateTime.Today.Add(rule.TimeOfDay).ToString("HH:mm"),
                        IsTakenToday = isTaken,
                        PendingDoseLogId = matchingDue?.Id
                    });
                }

                return new ReminderManagerView
                {
                    MedicineId = g.Key,
                    MedicineName = med?.Name ?? "Deleted Medicine",
                    Dosage = med?.Dosage ?? "",
                    AlarmCount = orderedRules.Count,
                    TimesSummary = string.Join(", ", slots.Select(s => s.TimeText)),
                    DaysOfWeek = orderedRules.First().DaysOfWeek,
                    IsEnabled = orderedRules.Any(r => r.IsEnabled),
                    SnoozeMinutes = (med != null && med.SnoozeMinutes > 0) ? med.SnoozeMinutes : 15,
                    Rules = orderedRules.Select(r => new ManagerRuleItem
                    {
                        ReminderId = r.Id,
                        TimeOfDay = r.TimeOfDay,
                        IsEnabled = r.IsEnabled
                    }).ToList(),
                    TodaySlots = slots
                };
            })
            .ToList();
    }

    // 6. Edit ONE individual intake time inside the Reminder Manager
    public async Task UpdateSingleReminderTimeAsync(Guid reminderId, TimeSpan newTime)
    {
        var db = await _database.GetAsync();
        var rule = await db.FindAsync<Reminder>(reminderId);
        if (rule == null) return;

        var med = await db.FindAsync<Medicine>(rule.MedicineId);

        rule.TimeOfDay = newTime;
        rule.Touch();
        await db.UpdateAsync(rule);

        var oldLogs = (await db.Table<DoseLog>()
            .Where(d => !d.IsDeleted && d.ReminderId == reminderId)
            .ToListAsync())
            .Where(d => d.Status == DoseStatus.Pending || d.Status == DoseStatus.Snoozed);

        foreach (var l in oldLogs)
        {
            l.IsDeleted = true;
            l.Touch();
            await db.UpdateAsync(l);
        }

        await ActivityLogger.LogAsync(db, ActivityAction.ReminderChanged, "Reminder", rule.Id,
            $"Changed {med?.Name ?? "medicine"} reminder time to {newTime:hh\\:mm}.");

        await SyncPendingDosesAndAlarmsAsync();
    }

    // 7. Edit Snooze Minutes per medicine
    public async Task UpdateMedicineSnoozeMinutesAsync(Guid medicineId, int minutes)
    {
        var db = await _database.GetAsync();
        var med = await db.FindAsync<Medicine>(medicineId);
        if (med == null) return;

        med.SnoozeMinutes = Math.Clamp(minutes, 1, 240);
        med.Touch();
        await db.UpdateAsync(med);

        await ActivityLogger.LogAsync(db, ActivityAction.ReminderChanged, "Medicine", med.Id,
            $"Set snooze duration for {med.Name} to {med.SnoozeMinutes} minutes.");
    }

    // 8. Edit Repeat Days per medicine
    public async Task UpdateMedicineDaysAsync(Guid medicineId, int newDaysOfWeek)
    {
        if (newDaysOfWeek <= 0) return;

        var db = await _database.GetAsync();
        var med = await db.FindAsync<Medicine>(medicineId);
        var rules = await db.Table<Reminder>().Where(r => !r.IsDeleted && r.MedicineId == medicineId).ToListAsync();

        foreach (var r in rules)
        {
            r.DaysOfWeek = newDaysOfWeek;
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

        await ActivityLogger.LogAsync(db, ActivityAction.ReminderChanged, "Medicine", medicineId,
            $"Updated repeat days for {med?.Name ?? "medicine"}.");

        await SyncPendingDosesAndAlarmsAsync();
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

    // 9. MARK DOSE AS TAKEN -> Updates DoseLog AND deducts Pill/Syrup/Cream stock atomically!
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

            if (baseType?.Category == MedicineCategory.Pill || med.Form == "Pill")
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
            else if (baseType?.Category == MedicineCategory.Syrup || med.Form == "Syrup")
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
            if (!med.IsChronic)
            {
                med.PrescribedRemaining = Math.Max(0, med.PrescribedRemaining - med.DoseAmount);
            }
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

    // 10. SNOOZE: Adds minutes to user's scheduled time (or SnoozedUntil if snoozed again)
    public async Task<(int Minutes, DateTime? SnoozeUntilUtc)> SnoozeDoseAsync(Guid doseLogId, int? customMinutes = null)
    {
        var db = await _database.GetAsync();
        var log = await db.FindAsync<DoseLog>(doseLogId);
        if (log == null) return (15, null);

        var med = await db.FindAsync<Medicine>(log.MedicineId);
        int minutes = customMinutes ?? (med != null && med.SnoozeMinutes > 0 ? med.SnoozeMinutes : 15);
        if (minutes < 1) minutes = 15;

        var scheduledUtc = DateTime.SpecifyKind(log.ScheduledAt, DateTimeKind.Utc);
        var baseTimeUtc = log.SnoozedUntil.HasValue
            ? DateTime.SpecifyKind(log.SnoozedUntil.Value, DateTimeKind.Utc)
            : scheduledUtc;

        var snoozeUntilUtc = baseTimeUtc.AddMinutes(minutes);

        if (snoozeUntilUtc <= DateTime.UtcNow)
        {
            snoozeUntilUtc = DateTime.UtcNow.AddMinutes(minutes);
        }

        log.Status = DoseStatus.Snoozed;
        log.SnoozedUntil = snoozeUntilUtc;
        log.Touch();
        await db.UpdateAsync(log);

        await _notifications.ScheduleSnoozeAlarmAsync(log, snoozeUntilUtc);
        return (minutes, snoozeUntilUtc);
    }

    public async Task DeleteDoseLogAsync(Guid doseLogId)
    {
        var db = await _database.GetAsync();
        var log = await db.FindAsync<DoseLog>(doseLogId);
        if (log == null) return;

        log.IsDeleted = true;
        log.Touch();
        await db.UpdateAsync(log);
    }

    public async Task ClearCompletedDosesAsync()
    {
        var db = await _database.GetAsync();
        var uid = _auth.CurrentUserId;
        var activeLogs = (await db.Table<DoseLog>().Where(d => !d.IsDeleted).ToListAsync())
            .Where(d => uid.HasValue && d.OwnerUserId == uid.Value);
        var completed = activeLogs.Where(d => d.Status == DoseStatus.Taken || d.Status == DoseStatus.Skipped);

        foreach (var log in completed)
        {
            log.IsDeleted = true;
            log.Touch();
            await db.UpdateAsync(log);
        }
    }
}
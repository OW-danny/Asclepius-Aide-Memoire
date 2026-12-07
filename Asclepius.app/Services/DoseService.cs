using MedReminder.Data;
using SQLite;

namespace Asclepius.App.Services;

public class DoseService
{
    private readonly AppDatabase _database;
    private readonly NotificationService _notifications;

    public DoseService(AppDatabase database, NotificationService notifications)
    {
        _database = database;
        _notifications = notifications;
    }

    // ---- The four public actions (each one is a single database transaction) ----

    public Task MarkDoseTakenAsync(Guid doseLogId) => SetStatusAsync(doseLogId, DoseStatus.Taken);

    public Task SkipDoseAsync(Guid doseLogId) => SetStatusAsync(doseLogId, DoseStatus.Skipped);

    public Task SnoozeDoseAsync(Guid doseLogId, int minutes) =>
        SetStatusAsync(doseLogId, DoseStatus.Snoozed, Math.Max(1, minutes));

    public Task UndoDoseAsync(Guid doseLogId) => SetStatusAsync(doseLogId, DoseStatus.Pending);

    // ---- One method does the real work, so the rules live in ONE place ----

    private async Task SetStatusAsync(Guid doseLogId, DoseStatus newStatus, int snoozeMinutes = 0)
    {
        var db = await _database.GetAsync();

        bool isLow = false;
        string medName = "";
        string remainingText = "";
        DoseLog? snoozedLog = null;
        DateTime snoozeUntilUtc = DateTime.UtcNow;


        await db.RunInTransactionAsync(conn =>
        {
            var dose = conn.Find<DoseLog>(doseLogId);
            if (dose == null) return;

            // Tapping "Taken" twice must not deduct twice.
            if (dose.Status == newStatus && newStatus != DoseStatus.Snoozed) return;

            bool wasTaken = dose.Status == DoseStatus.Taken;
            bool willBeTaken = newStatus == DoseStatus.Taken;

            var med = conn.Find<Medicine>(dose.MedicineId);
            if (med != null)
            {
                if (!wasTaken && willBeTaken)
                {
                    // Pending/Skipped/Snoozed/Missed -> Taken : DEDUCT
                    (decimal left, string text) = ChangeStock(conn, med, deduct: true);
                    medName = med.Name;
                    remainingText = text;
                    isLow = left <= med.LowStockThreshold;
                }
                else if (wasTaken && !willBeTaken)
                {
                    // Taken -> anything else : RESTORE
                    ChangeStock(conn, med, deduct: false);
                }
            }

            dose.Status = newStatus;
            dose.TakenAt = willBeTaken ? DateTime.UtcNow : null;
            dose.SnoozedUntil = newStatus == DoseStatus.Snoozed
                ? DateTime.UtcNow.AddMinutes(snoozeMinutes)
                : null;
            dose.Touch();
            conn.Update(dose);

            if (newStatus == DoseStatus.Snoozed)
            {
                snoozedLog = dose;
                snoozeUntilUtc = dose.SnoozedUntil!.Value;
            }

        });

        // Notifications are not database work, so they happen AFTER the transaction.
        await _notifications.RefreshUpcomingAlarmsAsync();

            if (snoozedLog != null)
            await _notifications.ScheduleSnoozeAlarmAsync(snoozedLog, snoozeUntilUtc);
        

        if (isLow && !string.IsNullOrEmpty(medName))
            await _notifications.SendLowStockAlertAsync(medName, remainingText);
    }

    // Changes stock AND PrescribedRemaining together. Returns the stock left + display text.
    private static (decimal Left, string Text) ChangeStock(SQLiteConnection conn, Medicine med, bool deduct)
    {
        int sign = deduct ? -1 : 1;
        var baseType = conn.Find<MedicineType>(med.MedicineTypeId);
        decimal left = med.StockQuantity;
        string text = $"{left:0.##} applications";

        if (baseType?.Category == MedicineCategory.Pill || med.Form == "Pill")
        {
            var pill = conn.Find<Pill>(med.MedicineTypeId);
            if (pill != null)
            {
                pill.NumberOfIntakes = Math.Max(0, pill.NumberOfIntakes + sign * (int)Math.Ceiling(med.DoseAmount));
                pill.Touch();
                conn.Update(pill);
                left = pill.NumberOfIntakes;
                text = pill.FormatStock(left);
            }
        }
        else if (baseType?.Category == MedicineCategory.Syrup || med.Form == "Syrup")
        {
            var syrup = conn.Find<Syrup>(med.MedicineTypeId);
            if (syrup != null)
            {
                syrup.Cc = Math.Max(0, syrup.Cc + sign * med.DoseAmount);
                syrup.Touch();
                conn.Update(syrup);
                left = syrup.Cc;
                text = syrup.FormatStock(left);
            }
        }
        else
        {
            // Cream: stock lives on the Medicine row itself
            left = Math.Max(0, med.StockQuantity + sign * med.DoseAmount);
            text = $"{left:0.##} applications";
        }

        med.StockQuantity = left;
        med.PrescribedRemaining = deduct
            ? Math.Max(0, med.PrescribedRemaining - med.DoseAmount)
            : Math.Min(med.PrescribedTotal, med.PrescribedRemaining + med.DoseAmount);
        med.Touch();
        conn.Update(med);

        return (left, text);
    }
}
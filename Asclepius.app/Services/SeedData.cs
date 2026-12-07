using MedReminder.Data;
using SQLite;

namespace Asclepius.App.Services;

public class SeedData
{
    private readonly AppDatabase _database;
    private readonly DoseSchedulerService _scheduler;

    public SeedData(AppDatabase database, DoseSchedulerService scheduler)
    {
        _database = database;
        _scheduler = scheduler;
    }

    // Only fills the database if it has NO medicines yet (safe to call every app start).
    public async Task SeedIfEmptyAsync()
    {
        var db = await _database.GetAsync();
        if (await db.Table<Medicine>().CountAsync() > 0) return;

        var today = DateTime.Today;

        // Everything is saved in ONE transaction: all of it works, or none of it is saved.
        await db.RunInTransactionAsync(conn =>
        {
            // ---- Prescriptions ----
            var rx1 = new Prescription
            {
                DoctorName = "Dr. Amelia Hart",
                IssueDate = today.AddDays(-1),
                Notes = "Chest infection. Finish the full course."
            };
            var rx2 = new Prescription
            {
                DoctorName = "Dr. Kemal Aydin",
                IssueDate = today.AddDays(-3),
                Notes = "Cold and cough. Rest and drink water."
            };
            rx1.Touch(); conn.Insert(rx1);
            rx2.Touch(); conn.Insert(rx2);

            // ---- Medicines (each one also gets its MedicineType + subtype rows) ----
            var amox = SeedMedicine(conn, MedicineCategory.Pill, "Amoxicillin", "500mg",
                today.AddYears(1), currentStock: 19, lowThreshold: 5, doseAmount: 1, durationDays: 7,
                prescribedRemaining: 19, prescriptionId: rx1.Id, instructions: "Take with food.",
                times: new[] { new TimeSpan(8, 0, 0), new TimeSpan(14, 0, 0), new TimeSpan(20, 0, 0) },
                yesterday: new[] { DoseStatus.Taken, DoseStatus.Taken, DoseStatus.Missed });

            var para = SeedMedicine(conn, MedicineCategory.Pill, "Paracetamol", "500mg",
                today.AddMonths(8), currentStock: 4, lowThreshold: 5, doseAmount: 1, durationDays: 10,
                prescribedRemaining: 18, prescriptionId: rx1.Id, instructions: "For pain or fever.",
                times: new[] { new TimeSpan(9, 0, 0), new TimeSpan(21, 0, 0) },
                yesterday: new[] { DoseStatus.Taken, DoseStatus.Taken });   // stock 4 <= 5 => LOW STOCK demo

            var syrup = SeedMedicine(conn, MedicineCategory.Syrup, "Cough Syrup", "100ml bottle",
                today.AddMonths(6), currentStock: 95, lowThreshold: 20, doseAmount: 5, durationDays: 5,
                prescribedRemaining: 45, prescriptionId: rx2.Id, instructions: "Shake well before use.",
                times: new[] { new TimeSpan(8, 30, 0), new TimeSpan(20, 30, 0) },
                yesterday: new[] { DoseStatus.Taken, DoseStatus.Skipped });

            var cream = SeedMedicine(conn, MedicineCategory.Cream, "Hydrocortisone Cream", "1%",
                today.AddDays(45), currentStock: 29, lowThreshold: 5, doseAmount: 1, durationDays: 14,
                prescribedRemaining: 13, prescriptionId: null, instructions: "Thin layer on the affected area.",
                times: new[] { new TimeSpan(22, 0, 0) },
                yesterday: new[] { DoseStatus.Taken });

            // ---- Activity log (back-dated so the date filter has something to show) ----
            var now = DateTime.UtcNow;
            AddActivity(conn, ActivityAction.PrescriptionAdded, "Prescription", rx2.Id, "Added prescription from Dr. Kemal Aydin.", now.AddDays(-3));
            AddActivity(conn, ActivityAction.MedicineAdded, "Medicine", syrup.Id, "Added medicine 'Cough Syrup'.", now.AddDays(-3));
            AddActivity(conn, ActivityAction.ReminderAdded, "Medicine", syrup.Id, "Added 2 reminders for Cough Syrup.", now.AddDays(-3));
            AddActivity(conn, ActivityAction.PrescriptionAdded, "Prescription", rx1.Id, "Added prescription from Dr. Amelia Hart.", now.AddDays(-1));
            AddActivity(conn, ActivityAction.MedicineAdded, "Medicine", amox.Id, "Added medicine 'Amoxicillin'.", now.AddDays(-1));
            AddActivity(conn, ActivityAction.ReminderAdded, "Medicine", amox.Id, "Added 3 reminders for Amoxicillin.", now.AddDays(-1));
            AddActivity(conn, ActivityAction.MedicineAdded, "Medicine", para.Id, "Added medicine 'Paracetamol'.", now.AddDays(-1));
            AddActivity(conn, ActivityAction.MedicineEdited, "Medicine", para.Id, "Changed low-stock threshold for Paracetamol.", now.AddHours(-20));
            AddActivity(conn, ActivityAction.MedicineAdded, "Medicine", cream.Id, "Added medicine 'Hydrocortisone Cream'.", now.AddHours(-19));
            AddActivity(conn, ActivityAction.ReminderChanged, "Medicine", cream.Id, "Changed reminder time for Hydrocortisone Cream.", now.AddHours(-18));
            AddActivity(conn, ActivityAction.PrescriptionEdited, "Prescription", rx2.Id, "Edited notes on prescription from Dr. Kemal Aydin.", now.AddHours(-10));
        });

        // Creates the upcoming Pending doses for the next days (same code your teammate's pages use).
        await _scheduler.SyncPendingDosesAndAlarmsAsync();
    }

    // ---------------------------------------------------------------------
    // Helpers (these run INSIDE the transaction, using 'conn')
    // ---------------------------------------------------------------------

    private static Medicine SeedMedicine(
        SQLiteConnection conn,
        MedicineCategory category,
        string name,
        string strength,
        DateTime expireDate,
        decimal currentStock,
        decimal lowThreshold,
        decimal doseAmount,
        int durationDays,
        decimal prescribedRemaining,
        Guid? prescriptionId,
        string instructions,
        TimeSpan[] times,
        DoseStatus[] yesterday)
    {
        // 1) Base MedicineType row + matching subtype row (SAME Id), like StockIntakeService does.
        Guid typeId = Guid.NewGuid();

        var baseType = new MedicineType
        {
            MId = typeId,
            MedicineName = name,
            ExpireDate = expireDate,
            Category = category
        };
        baseType.Touch();
        conn.Insert(baseType);

        if (category == MedicineCategory.Pill)
        {
            var pill = new Pill { MId = typeId, MedicineName = name, ExpireDate = expireDate, NumberOfIntakes = (int)currentStock };
            pill.Touch();
            conn.Insert(pill);
        }
        else if (category == MedicineCategory.Syrup)
        {
            var syrup = new Syrup { MId = typeId, MedicineName = name, ExpireDate = expireDate, Cc = currentStock };
            syrup.Touch();
            conn.Insert(syrup);
        }
        else
        {
            var cream = new Cream { MId = typeId, MedicineName = name, ExpireDate = expireDate };
            cream.Touch();
            conn.Insert(cream);
        }

        // 2) The Medicine row
        string unit = category switch
        {
            MedicineCategory.Pill => "pills",
            MedicineCategory.Syrup => "cc",
            _ => "applications"
        };

        var med = new Medicine
        {
            MedicineTypeId = typeId,
            PrescriptionId = prescriptionId,
            Name = name,
            Form = category.ToString(),
            Dosage = $"{strength} • {doseAmount:0.#} {unit}",
            Instructions = instructions,
            StartDate = DateTime.Today.AddDays(-1),
            EndDate = DateTime.Today.AddDays(-1).AddDays(durationDays),
            IsActive = true,
            StockQuantity = currentStock,
            LowStockThreshold = lowThreshold,
            DoseAmount = doseAmount,
            IntakesPerDay = times.Length,
            DurationDays = durationDays,
            PrescribedTotal = times.Length * durationDays * doseAmount,
            PrescribedRemaining = prescribedRemaining
        };
        med.Touch();
        conn.Insert(med);

        // 3) Reminder rules + yesterday's history (so Taken/Skipped/Missed show up in the demo)
        for (int i = 0; i < times.Length; i++)
        {
            var rule = new Reminder
            {
                MedicineId = med.Id,
                TimeOfDay = times[i],
                DaysOfWeek = 127,          // every day
                IsEnabled = true
            };
            rule.Touch();
            conn.Insert(rule);

            var scheduledLocal = DateTime.SpecifyKind(DateTime.Today.AddDays(-1).Add(times[i]), DateTimeKind.Local);
            var scheduledUtc = scheduledLocal.ToUniversalTime();

            var log = new DoseLog
            {
                MedicineId = med.Id,
                ReminderId = rule.Id,
                MedicineName = med.Name,
                Dosage = med.Dosage,
                ScheduledAt = scheduledUtc,
                Status = yesterday[i],
                TakenAt = yesterday[i] == DoseStatus.Taken ? scheduledUtc.AddMinutes(5) : null
            };
            log.Touch();
            conn.Insert(log);
        }

        return med;
    }

    private static void AddActivity(SQLiteConnection conn, ActivityAction action, string entityType,
        Guid entityId, string description, DateTime createdUtc)
    {
        var entry = new ActivityLog
        {
            Action = action,
            EntityType = entityType,
            EntityId = entityId,
            Description = description,
            CreatedAt = createdUtc
        };
        entry.Touch();
        conn.Insert(entry);
    }
}
using System.Net.Http.Json;
using MedReminder.Data;

namespace Asclepius.App.Services;

public class MedicineStockView
{
    public Medicine Medicine { get; set; } = new();
    public MedicineType TypeInfo { get; set; } = new();
    public Prescription? Prescription { get; set; }
    public ChronicCondition? ChronicCondition { get; set; }

    // Today's DoseLogs so the segmented green bar knows which parts are already Taken!
    public List<DoseLog> TodayLogs { get; set; } = new();
    public int TakenTodayCount { get; set; }

    public decimal CurrentStock => TypeInfo switch
    {
        Pill p => p.NumberOfIntakes,
        Syrup s => s.Cc,
        _ => Medicine.StockQuantity
    };

    public string StockDisplay => TypeInfo.FormatStock(Medicine.StockQuantity);
    public bool IsLowStock => CurrentStock <= Medicine.LowStockThreshold;
    public bool IsExpired => TypeInfo.ExpireDate.Date < DateTime.Today;
}
public class ChronicConditionView
{
    public ChronicCondition Condition { get; set; } = new();
    public List<MedicineStockView> LinkedMedicines { get; set; } = new();
}

public class WebArchiveUploadDto
{
    public string MedicineName { get; set; } = "";
    public DateTime DateOfUse { get; set; }
    public DateTime DateFinished { get; set; }
    public string Note { get; set; } = "";
}

public class StockIntakeService
{
    private readonly AppDatabase _database;
    private readonly NotificationService _notifications;

    public StockIntakeService(AppDatabase database, NotificationService notifications)
    {
        _database = database;
        _notifications = notifications;
    }

    public async Task<List<MedicineStockView>> GetStockListAsync()
    {
        var db = await _database.GetAsync();
        var meds = await db.Table<Medicine>().Where(m => !m.IsDeleted && m.IsActive).ToListAsync();
        var types = await db.Table<MedicineType>().Where(t => !t.IsDeleted).ToListAsync();
        var pills = await db.Table<Pill>().ToListAsync();
        var syrups = await db.Table<Syrup>().ToListAsync();
        var creams = await db.Table<Cream>().ToListAsync();
        var prescriptions = await db.Table<Prescription>().Where(p => !p.IsDeleted).ToListAsync();
        var conditions = await db.Table<ChronicCondition>().Where(c => !c.IsDeleted).ToListAsync();

        var todayStartUtc = DateTime.Today.ToUniversalTime();
        var tomorrowStartUtc = DateTime.Today.AddDays(1).ToUniversalTime();
        var todayLogs = await db.Table<DoseLog>()
            .Where(d => !d.IsDeleted && d.ScheduledAt >= todayStartUtc && d.ScheduledAt < tomorrowStartUtc)
            .OrderBy(d => d.ScheduledAt)
            .ToListAsync();
     

        var result = new List<MedicineStockView>();

        foreach (var med in meds)
        {
            var baseType = types.FirstOrDefault(t => t.MId == med.MedicineTypeId);
            MedicineType resolvedType = baseType?.Category switch
            {
                MedicineCategory.Pill => (MedicineType?)pills.FirstOrDefault(p => p.MId == med.MedicineTypeId) ?? baseType,
                MedicineCategory.Syrup => (MedicineType?)syrups.FirstOrDefault(s => s.MId == med.MedicineTypeId) ?? baseType,
                MedicineCategory.Cream => (MedicineType?)creams.FirstOrDefault(c => c.MId == med.MedicineTypeId) ?? baseType,
                _ => baseType ?? new MedicineType { MedicineName = med.Name }
            };
            var condition = med.ChronicConditionId.HasValue
                ? conditions.FirstOrDefault(c => c.Id == med.ChronicConditionId.Value)
                : null;

            var rx = med.PrescriptionId.HasValue
                ? prescriptions.FirstOrDefault(p => p.Id == med.PrescriptionId.Value)
                : null;
            var medLogsToday = todayLogs.Where(l => l.MedicineId == med.Id).ToList();

            DateTime midnightUtc = DateTime.Today.ToUniversalTime();
            DateTime resetFloorUtc = med.LastResetAt.HasValue && med.LastResetAt.Value > midnightUtc
                ? DateTime.SpecifyKind(med.LastResetAt.Value, DateTimeKind.Utc)
                : midnightUtc;

            int takenSinceReset = medLogsToday.Count(l =>
                l.Status == DoseStatus.Taken &&
                (l.TakenAt ?? l.ScheduledAt) > resetFloorUtc);

            result.Add(new MedicineStockView
            {
                Medicine = med,
                TypeInfo = resolvedType,
                Prescription = rx,
                TodayLogs = medLogsToday,
                ChronicCondition = condition,
                TakenTodayCount = takenSinceReset

            });
        }

        return result;
    }

    public async Task AddMedicineWithTypeAsync(
        string name,
        string doseStrength,
        MedicineCategory category,
        DateTime expireDate,
        decimal initialStock,
        int intakesPerDay,
        decimal amountPerIntake,
        int durationDays,
        decimal lowThreshold,
        string doctorName,
        string instructions,
        bool isChronic = false,
        Guid? chronicConditionId = null)
    {
        var db = await _database.GetAsync();
        int safeIntakes = Math.Max(1, intakesPerDay);
        int safeDays = isChronic ? 0 : Math.Max(1, durationDays);
        decimal safeAmount = Math.Max(0.5m, amountPerIntake);
        decimal prescribedTotal = isChronic ? 0 : (safeIntakes * safeDays * safeAmount);

        string unit = category switch
        {
            MedicineCategory.Pill => "pills",
            MedicineCategory.Syrup => "cc",
            _ => "applications"
        };

        string dosageDisplay = string.IsNullOrWhiteSpace(doseStrength)
            ? $"{safeAmount:0.#} {unit}"
            : $"{doseStrength.Trim()} • {safeAmount:0.#} {unit}";

        await db.RunInTransactionAsync(conn =>
        {
            var rx = new Prescription
            {
                DoctorName = string.IsNullOrWhiteSpace(doctorName) ? "General Physician" : doctorName.Trim(),
                IssueDate = DateTime.Today,
                Notes = instructions
            };
            rx.Touch();
            conn.Insert(rx);

            Guid typeId = Guid.NewGuid();
            var baseType = new MedicineType
            {
                MId = typeId,
                MedicineName = name.Trim(),
                ExpireDate = expireDate,
                Category = category
            };
            baseType.Touch();
            conn.Insert(baseType);

            if (category == MedicineCategory.Pill)
            {
                var pill = new Pill
                {
                    MId = typeId,
                    MedicineName = name.Trim(),
                    ExpireDate = expireDate,
                    NumberOfIntakes = (int)Math.Round(initialStock)
                };
                pill.Touch();
                conn.Insert(pill);
            }
            else if (category == MedicineCategory.Syrup)
            {
                var syrup = new Syrup
                {
                    MId = typeId,
                    MedicineName = name.Trim(),
                    ExpireDate = expireDate,
                    Cc = initialStock
                };
                syrup.Touch();
                conn.Insert(syrup);
            }
            else
            {
                var cream = new Cream
                {
                    MId = typeId,
                    MedicineName = name.Trim(),
                    ExpireDate = expireDate
                };
                cream.Touch();
                conn.Insert(cream);
            }

            var med = new Medicine
            {
                MedicineTypeId = typeId,
                PrescriptionId = rx.Id,
                ChronicConditionId = chronicConditionId,
                IsChronic = isChronic || chronicConditionId.HasValue, // Chronic meds always have ∞ duration!
                Name = name.Trim(),
                Form = category.ToString(),
                Dosage = dosageDisplay,
                Instructions = instructions,
                StartDate = DateTime.Today,
                EndDate = (isChronic || chronicConditionId.HasValue) ? null : DateTime.Today.AddDays(safeDays),
                StockQuantity = initialStock,
                LowStockThreshold = lowThreshold,
                DoseAmount = safeAmount,
                IntakesPerDay = safeIntakes,
                DurationDays = safeDays,
                PrescribedTotal = prescribedTotal,
                PrescribedRemaining = prescribedTotal
            };
            med.Touch();
            conn.Insert(med);
        });
    }

    public async Task<(bool LowStockTriggered, string Message)> TakeDoseAsync(Guid medicineId, Guid? specificDoseLogId = null)
    {
        var db = await _database.GetAsync();
        bool isLow = false;
        string medName = "";
        string remainingText = "";

        await db.RunInTransactionAsync(conn =>
        {
            var med = conn.Find<Medicine>(medicineId);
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

            // Update the clicked pending DoseLog or find next pending DoseLog, otherwise create an ad-hoc log
            DoseLog? targetLog = specificDoseLogId.HasValue
                ? conn.Find<DoseLog>(specificDoseLogId.Value)
                : conn.Table<DoseLog>()
                    .Where(d => !d.IsDeleted && d.MedicineId == med.Id)
                    .ToList()
                    .Where(d => d.Status == DoseStatus.Pending || d.Status == DoseStatus.Snoozed)
                    .OrderBy(d => d.ScheduledAt)
                    .FirstOrDefault();

            if (targetLog != null && targetLog.Status != DoseStatus.Taken)
            {
                targetLog.Status = DoseStatus.Taken;
                targetLog.TakenAt = DateTime.UtcNow;
                targetLog.SnoozedUntil = null;
                targetLog.Touch();
                conn.Update(targetLog);
            }
            else if (targetLog == null)
            {
                var log = new DoseLog
                {
                    MedicineId = med.Id,
                    MedicineName = med.Name,
                    Dosage = med.Dosage,
                    ScheduledAt = DateTime.UtcNow,
                    TakenAt = DateTime.UtcNow,
                    Status = DoseStatus.Taken
                };
                log.Touch();
                conn.Insert(log);
            }

            isLow = currentLeft <= med.LowStockThreshold;
        });

        await _notifications.RefreshUpcomingAlarmsAsync();

        if (isLow && !string.IsNullOrEmpty(medName))
        {
            await _notifications.SendLowStockAlertAsync(medName, remainingText);
            return (true, $"Dose recorded! ⚠️ LOW SUPPLY ALERT: Only {remainingText} left for {medName}!");
        }

        return (false, $"Dose recorded for {medName}. Stock remaining: {remainingText}.");
    }

    public async Task<string> RestockMedicineAsync(Guid medicineId, decimal addedAmount, decimal? newThreshold = null)
    {
        if (addedAmount <= 0)
            return "Please enter an amount greater than 0.";

        try
        {
            var db = await _database.GetAsync();
            string medName = "";
            string newStockText = "";

            await db.RunInTransactionAsync(conn =>
            {
                var med = conn.Find<Medicine>(medicineId);
                if (med == null) return;

                medName = med.Name;
                var baseType = conn.Find<MedicineType>(med.MedicineTypeId);
                decimal updatedStock = med.StockQuantity;

                if (baseType?.Category == MedicineCategory.Pill || med.Form == "Pill")
                {
                    var pill = conn.Find<Pill>(med.MedicineTypeId);
                    if (pill != null)
                    {
                        pill.NumberOfIntakes += (int)Math.Round(addedAmount);
                        pill.Touch();
                        conn.Update(pill);
                        updatedStock = pill.NumberOfIntakes;
                        newStockText = pill.FormatStock(updatedStock);
                    }
                    else
                    {
                        med.StockQuantity += (int)Math.Round(addedAmount);
                        updatedStock = med.StockQuantity;
                        newStockText = $"{(int)updatedStock} pills";
                    }
                }
                else if (baseType?.Category == MedicineCategory.Syrup || med.Form == "Syrup")
                {
                    var syrup = conn.Find<Syrup>(med.MedicineTypeId);
                    if (syrup != null)
                    {
                        syrup.Cc += addedAmount;
                        syrup.Touch();
                        conn.Update(syrup);
                        updatedStock = syrup.Cc;
                        newStockText = syrup.FormatStock(updatedStock);
                    }
                    else
                    {
                        med.StockQuantity += addedAmount;
                        updatedStock = med.StockQuantity;
                        newStockText = $"{updatedStock:0.#} cc";
                    }
                }
                else
                {
                    med.StockQuantity += addedAmount;
                    updatedStock = med.StockQuantity;
                    newStockText = $"{updatedStock:0.##} applications";
                }

                med.StockQuantity = updatedStock;
                if (newThreshold.HasValue && newThreshold.Value >= 0)
                    med.LowStockThreshold = newThreshold.Value;

                med.Touch();
                conn.Update(med);
            });

            if (string.IsNullOrEmpty(medName))
                return "Medicine not found.";

            return $"Added +{addedAmount:0.##} to {medName}! New stock: {newStockText}.";
        }
        catch (Exception ex)
        {
            return $"Restock error: {ex.Message}";
        }
    }

    public async Task<string> UploadToWebAndDeleteFromMobileAsync(
        Guid medicineId,
        DateTime finishDate,
        string note,
        string? webServerUploadUrl = null)
    {
        try
        {
            var db = await _database.GetAsync();
            var med = await db.FindAsync<Medicine>(medicineId);
            if (med == null) return "Medicine not found.";

            var payload = new WebArchiveUploadDto
            {
                MedicineName = med.Name,
                DateOfUse = med.StartDate,
                DateFinished = finishDate,
                Note = string.IsNullOrWhiteSpace(note) ? "Completed treatment." : note.Trim()
            };

            bool uploadedLive = false;
            if (!string.IsNullOrWhiteSpace(webServerUploadUrl))
            {
                try
                {
                    using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                    var response = await http.PostAsJsonAsync(webServerUploadUrl, payload);
                    uploadedLive = response.IsSuccessStatusCode;
                }
                catch
                {
                    uploadedLive = false;
                }
            }

            await db.RunInTransactionAsync(conn =>
            {
                conn.Insert(new WebArchiveOutbox
                {
                    MedicineName = payload.MedicineName,
                    DateOfUse = payload.DateOfUse,
                    DateFinished = payload.DateFinished,
                    Note = payload.Note,
                    IsUploadedToServer = uploadedLive
                });

                var reminders = conn.Table<Reminder>().Where(r => r.MedicineId == med.Id).ToList();
                foreach (var r in reminders) conn.Delete(r);

                var pendingLogs = conn.Table<DoseLog>()
                    .Where(d => d.MedicineId == med.Id)
                    .ToList()
                    .Where(d => d.Status == DoseStatus.Pending || d.Status == DoseStatus.Snoozed);
                foreach (var l in pendingLogs) conn.Delete(l);

                conn.Delete<Pill>(med.MedicineTypeId);
                conn.Delete<Syrup>(med.MedicineTypeId);
                conn.Delete<Cream>(med.MedicineTypeId);
                conn.Delete<MedicineType>(med.MedicineTypeId);
                conn.Delete<Medicine>(med.Id);
            });

            await ActivityLogger.LogAsync(
                db,
                ActivityAction.MedicineDeleted,
                "Medicine",
                med.Id,
                $"Archived '{payload.MedicineName}' for web and removed from mobile.");

            await _notifications.RefreshUpcomingAlarmsAsync();

            return uploadedLive
                ? $"Uploaded '{payload.MedicineName}' to web server and deleted from phone!"
                : $"Saved '{payload.MedicineName}' to Web Queue & deleted from phone!";
        }
        catch (Exception ex)
        {
            return $"Archive error: {ex.Message}";
        }
    }

    public async Task<List<WebArchiveOutbox>> GetWebArchiveQueueAsync()
    {
        var db = await _database.GetAsync();
        return await db.Table<WebArchiveOutbox>()
            .OrderByDescending(w => w.DateFinished)
            .ToListAsync();
    }
    // 7. MANUAL RESET FOR TODAY (Resets green buttons back to 0/N without deleting history or stock!)
    public async Task<string> ResetTodayIntakesAsync(Guid medicineId)
    {
        try
        {
            var db = await _database.GetAsync();
            var med = await db.FindAsync<Medicine>(medicineId);
            if (med == null) return "Medicine not found.";

            med.LastResetAt = DateTime.UtcNow;
            med.Touch();
            await db.UpdateAsync(med);

            return $"Reset daily intake buttons for {med.Name}!";
        }
        catch (Exception ex)
        {
            return $"Reset error: {ex.Message}";
        }
    }
    // 8. CHRONIC CONDITIONS & INFINITE MEDICINES
    public async Task<List<ChronicCondition>> GetAllChronicConditionsAsync()
    {
        var db = await _database.GetAsync();
        return await db.Table<ChronicCondition>()
            .Where(c => !c.IsDeleted)
            .OrderBy(c => c.ConditionName)
            .ToListAsync();
    }

    public async Task<List<ChronicConditionView>> GetChronicConditionsWithMedsAsync()
    {
        var conditions = await GetAllChronicConditionsAsync();
        var allStock = await GetStockListAsync();

        return conditions.Select(c => new ChronicConditionView
        {
            Condition = c,
            LinkedMedicines = allStock.Where(s => s.Medicine.ChronicConditionId == c.Id).ToList()
        }).ToList();
    }

    public async Task<ChronicCondition> AddChronicConditionAsync(string name, DateTime? diagnosedDate, string? notes)
    {
        var db = await _database.GetAsync();
        var item = new ChronicCondition
        {
            ConditionName = name.Trim(),
            DiagnosedDate = diagnosedDate,
            Notes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim()
        };
        item.Touch();
        await db.InsertAsync(item);
        return item;
    }

    public async Task LinkExistingMedicineToChronicAsync(Guid medicineId, Guid conditionId)
    {
        var db = await _database.GetAsync();
        var med = await db.FindAsync<Medicine>(medicineId);
        if (med == null) return;

        med.ChronicConditionId = conditionId;
        med.IsChronic = true;
        med.EndDate = null; // Duration = Infinity!
        med.DurationDays = 0;
        med.Touch();
        await db.UpdateAsync(med);
    }

    public async Task DeleteChronicConditionAsync(Guid conditionId)
    {
        var db = await _database.GetAsync();
        var condition = await db.FindAsync<ChronicCondition>(conditionId);
        if (condition == null) return;

        condition.IsDeleted = true;
        condition.Touch();
        await db.UpdateAsync(condition);

        // Unlink associated medicines safely (keeping their stock & reminders working)
        var linkedMeds = await db.Table<Medicine>()
            .Where(m => !m.IsDeleted && m.ChronicConditionId == conditionId)
            .ToListAsync();
        foreach (var med in linkedMeds)
        {
            med.ChronicConditionId = null;
            med.Touch();
            await db.UpdateAsync(med);
        }
    }
}
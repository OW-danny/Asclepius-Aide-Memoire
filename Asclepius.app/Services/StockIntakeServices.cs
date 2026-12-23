using System.Net.Http.Json;
using MedReminder.Data;
using Microsoft.Maui.Devices;

namespace Asclepius.App.Services;

public class MedicineStockView
{
    public Medicine Medicine { get; set; } = new();
    public MedicineType TypeInfo { get; set; } = new();
    public Prescription? Prescription { get; set; }
    public ChronicCondition? ChronicCondition { get; set; }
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
    public string ClientEmail { get; set; } = "";
    public string MedicineName { get; set; } = "";
    public DateTime DateOfUse { get; set; }
    public DateTime DateFinished { get; set; }
    public string Note { get; set; } = "";
}

public class PushedMedicineDto
{
    public Guid Id { get; set; }
    public string CaretakerName { get; set; } = "";
    public string MedicineName { get; set; } = "";
    public string DoseStrength { get; set; } = "";
    public int Category { get; set; }
    public decimal InitialStock { get; set; }
    public int IntakesPerDay { get; set; }
    public decimal AmountPerIntake { get; set; }
    public int DurationDays { get; set; }
    public bool IsChronic { get; set; }
    public string Instructions { get; set; } = "";
}

public class StockIntakeService
{
    private readonly AppDatabase _database;
    private readonly NotificationService _notifications;
    private readonly IAuthService _auth;
    private readonly SemaphoreSlim _overviewSyncLock = new(1, 1);

    public StockIntakeService(AppDatabase database, NotificationService notifications, IAuthService auth)
    {
        _database = database;
        _notifications = notifications;
        _auth = auth;
    }

    // Update 5123 if your Asclepius Aide-Memoire launchSettings.json uses a different HTTP port
    private static string GetServerBaseUrl() =>
        DeviceInfo.Platform == DevicePlatform.Android
            ? "http://10.0.2.2:5123"
            : "https://localhost:7131";

    private async Task<string?> GetLiveUserEmailAsync()
    {
        if (_auth.CurrentUserId.HasValue)
        {
            var db = await _database.GetAsync();
            var acc = await db.FindAsync<LocalAccount>(_auth.CurrentUserId.Value);
            if (!string.IsNullOrWhiteSpace(acc?.Email))
                return acc.Email.Trim();
        }
        return _auth.CurrentUserEmail?.Trim();
    }

    public async Task<List<MedicineStockView>> GetStockListAsync()
    {
        var db = await _database.GetAsync();
        var uid = _auth.CurrentUserId;

        var meds = (await db.Table<Medicine>().Where(m => !m.IsDeleted && m.IsActive).ToListAsync())
            .Where(m => uid.HasValue && m.OwnerUserId == uid.Value)
            .ToList();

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

            var rx = med.PrescriptionId.HasValue
                ? prescriptions.FirstOrDefault(p => p.Id == med.PrescriptionId.Value)
                : null;

            var condition = med.ChronicConditionId.HasValue
                ? conditions.FirstOrDefault(c => c.Id == med.ChronicConditionId.Value)
                : null;

            var medLogsToday = todayLogs.Where(l => l.MedicineId == med.Id).ToList();

            DateTime resetFloorUtc = med.LastResetAt.HasValue && med.LastResetAt.Value > todayStartUtc
                ? DateTime.SpecifyKind(med.LastResetAt.Value, DateTimeKind.Utc)
                : todayStartUtc;

            int takenSinceReset = medLogsToday.Count(l =>
                l.Status == DoseStatus.Taken &&
                (l.TakenAt ?? l.ScheduledAt) > resetFloorUtc);

            result.Add(new MedicineStockView
            {
                Medicine = med,
                TypeInfo = resolvedType,
                Prescription = rx,
                ChronicCondition = condition,
                TodayLogs = medLogsToday,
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
        Guid? chronicConditionId = null,
        bool syncToWeb = true)
    {
        var db = await _database.GetAsync();
        var uid = _auth.CurrentUserId;

        bool ongoing = isChronic || chronicConditionId.HasValue;
        int safeIntakes = Math.Max(1, intakesPerDay);
        int safeDays = ongoing ? 0 : Math.Max(1, durationDays);
        decimal safeAmount = Math.Max(0.5m, amountPerIntake);
        decimal prescribedTotal = ongoing ? 0 : (safeIntakes * safeDays * safeAmount);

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
                OwnerUserId = uid,
                DoctorName = string.IsNullOrWhiteSpace(doctorName) ? "General Physician" : doctorName.Trim(),
                IssueDate = DateTime.Today,
                Notes = instructions
            };
            rx.Touch();
            conn.Insert(rx);

            Guid typeId = Guid.NewGuid();
            var baseType = new MedicineType
            {
                OwnerUserId = uid,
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
                    OwnerUserId = uid,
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
                    OwnerUserId = uid,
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
                    OwnerUserId = uid,
                    MId = typeId,
                    MedicineName = name.Trim(),
                    ExpireDate = expireDate
                };
                cream.Touch();
                conn.Insert(cream);
            }

            var med = new Medicine
            {
                OwnerUserId = uid,
                MedicineTypeId = typeId,
                PrescriptionId = rx.Id,
                ChronicConditionId = chronicConditionId,
                IsChronic = ongoing,
                Name = name.Trim(),
                Form = category.ToString(),
                Dosage = dosageDisplay,
                Instructions = instructions,
                StartDate = DateTime.Today,
                EndDate = ongoing ? null : DateTime.Today.AddDays(safeDays),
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

        if (syncToWeb)
            _ = SyncOverviewToWebAsync();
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
                    OwnerUserId = med.OwnerUserId ?? _auth.CurrentUserId,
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
        _ = SyncOverviewToWebAsync();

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

            _ = SyncOverviewToWebAsync();
            return $"Added +{addedAmount:0.##} to {medName}! New stock: {newStockText}.";
        }
        catch (Exception ex)
        {
            return $"Restock error: {ex.Message}";
        }
    }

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

            var email = (await GetLiveUserEmailAsync()) ?? "student@gmail.com";
            var uploadUrl = string.IsNullOrWhiteSpace(webServerUploadUrl)
                ? $"{GetServerBaseUrl()}/api/WebArchive/upload"
                : webServerUploadUrl;

            var payload = new WebArchiveUploadDto
            {
                ClientEmail = email,
                MedicineName = med.Name,
                DateOfUse = med.StartDate,
                DateFinished = finishDate,
                Note = string.IsNullOrWhiteSpace(note) ? "Completed treatment." : note.Trim()
            };

            bool uploadedLive = false;
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                var response = await http.PostAsJsonAsync(uploadUrl, payload);
                uploadedLive = response.IsSuccessStatusCode;
            }
            catch
            {
                uploadedLive = false;
            }

            await db.RunInTransactionAsync(conn =>
            {
                conn.Insert(new WebArchiveOutbox
                {
                    ClientEmail = email,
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
            _ = SyncOverviewToWebAsync();

            return uploadedLive
                ? $"Uploaded '{payload.MedicineName}' to web server and deleted from phone!"
                : $"Saved '{payload.MedicineName}' to Web Queue & deleted from phone!";
        }
        catch (Exception ex)
        {
            return $"Archive error: {ex.Message}";
        }
    }

    public async Task<string> ArchivePrescriptionToWebAsync(
        Guid prescriptionId,
        DateTime finishDate,
        string userNote,
        bool deleteFromPhone)
    {
        try
        {
            var db = await _database.GetAsync();
            var rx = await db.FindAsync<Prescription>(prescriptionId);
            if (rx == null) return "Prescription not found.";

            var linkedMeds = await db.Table<Medicine>()
                .Where(m => !m.IsDeleted && m.PrescriptionId == prescriptionId)
                .ToListAsync();

            var medSummary = linkedMeds.Count > 0
                ? string.Join(", ", linkedMeds.Select(m => m.Name))
                : "No linked meds";

            var title = $"Rx: {rx.DoctorName} ({medSummary})";
            if (title.Length > Limits.MedicineName)
                title = title[..Limits.MedicineName];

            var combinedNote = string.IsNullOrWhiteSpace(rx.Notes)
                ? (string.IsNullOrWhiteSpace(userNote) ? "Archived prescription." : userNote.Trim())
                : (string.IsNullOrWhiteSpace(userNote) ? $"Rx: {rx.Notes}" : $"Rx: {rx.Notes} | Note: {userNote.Trim()}");

            var email = (await GetLiveUserEmailAsync()) ?? "student@gmail.com";
            var uploadUrl = $"{GetServerBaseUrl()}/api/WebArchive/upload";

            var payload = new WebArchiveUploadDto
            {
                ClientEmail = email,
                MedicineName = title,
                DateOfUse = rx.IssueDate,
                DateFinished = finishDate,
                Note = combinedNote
            };

            bool uploadedLive = false;
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                var response = await http.PostAsJsonAsync(uploadUrl, payload);
                uploadedLive = response.IsSuccessStatusCode;
            }
            catch
            {
                uploadedLive = false;
            }

            await db.RunInTransactionAsync(conn =>
            {
                conn.Insert(new WebArchiveOutbox
                {
                    ClientEmail = email,
                    MedicineName = payload.MedicineName,
                    DateOfUse = payload.DateOfUse,
                    DateFinished = payload.DateFinished,
                    Note = payload.Note,
                    IsUploadedToServer = uploadedLive
                });

                if (deleteFromPhone)
                {
                    rx.IsDeleted = true;
                    rx.Touch();
                    conn.Update(rx);

                    foreach (var m in linkedMeds)
                    {
                        m.PrescriptionId = null;
                        m.Touch();
                        conn.Update(m);
                    }
                }
                else
                {
                    rx.IsArchived = true;
                    rx.Touch();
                    conn.Update(rx);
                }
            });

            await ActivityLogger.LogAsync(
                db,
                deleteFromPhone ? ActivityAction.PrescriptionDeleted : ActivityAction.PrescriptionArchived,
                "Prescription",
                rx.Id,
                $"Archived prescription from {rx.DoctorName} for web.");

            return uploadedLive
                ? $"Uploaded prescription from {rx.DoctorName} to Web Server!"
                : $"Saved prescription from {rx.DoctorName} to Web Queue (tap Sync when server is online).";
        }
        catch (Exception ex)
        {
            return $"Archive error: {ex.Message}";
        }
    }

    public async Task<List<WebArchiveOutbox>> GetWebArchiveQueueAsync()
    {
        var db = await _database.GetAsync();
        var email = await GetLiveUserEmailAsync();
        if (string.IsNullOrWhiteSpace(email))
            return new List<WebArchiveOutbox>();

        var all = await db.Table<WebArchiveOutbox>()
            .OrderByDescending(w => w.DateFinished)
            .ToListAsync();

        return all
            .Where(w => w.ClientEmail.Equals(email, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    public async Task<(int SentCount, string Message)> SyncWebArchiveQueueAsync(bool forceResendAll = false)
    {
        var email = await GetLiveUserEmailAsync();
        if (string.IsNullOrWhiteSpace(email))
            return (0, "Please log in first.");

        var db = await _database.GetAsync();
        var userItems = await GetWebArchiveQueueAsync();
        var pending = forceResendAll
            ? userItems
            : userItems.Where(w => !w.IsUploadedToServer).ToList();

        if (pending.Count == 0)
            return (0, "No archive items to send.");

        int sent = 0;
        string lastError = "";
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
        var url = $"{GetServerBaseUrl()}/api/WebArchive/upload";

        foreach (var item in pending)
        {
            try
            {
                var payload = new WebArchiveUploadDto
                {
                    ClientEmail = email,
                    MedicineName = item.MedicineName,
                    DateOfUse = item.DateOfUse,
                    DateFinished = item.DateFinished,
                    Note = item.Note
                };

                var res = await http.PostAsJsonAsync(url, payload);
                if (res.IsSuccessStatusCode)
                {
                    item.ClientEmail = email;
                    item.IsUploadedToServer = true;
                    await db.UpdateAsync(item);
                    sent++;
                }
                else
                {
                    lastError = $"HTTP {(int)res.StatusCode}: {await res.Content.ReadAsStringAsync()}";
                }
            }
            catch (Exception ex)
            {
                lastError = ex.Message;
            }
        }

        return sent > 0
            ? (sent, $"Uploaded {sent} archive item(s) to Web Server for '{email}'!")
            : (0, $"Sync failed ({url}): {lastError}");
    }

    public async Task DeleteWebArchiveItemAsync(Guid outboxId)
    {
        var db = await _database.GetAsync();
        await db.DeleteAsync<WebArchiveOutbox>(outboxId);
    }

    public async Task<int> ClearUploadedWebArchiveAsync()
    {
        var db = await _database.GetAsync();
        var userItems = await GetWebArchiveQueueAsync();
        var uploaded = userItems.Where(w => w.IsUploadedToServer).ToList();

        foreach (var item in uploaded)
            await db.DeleteAsync<WebArchiveOutbox>(item.Id);

        return uploaded.Count;
    }

    public async Task<(int AddedCount, string Message)> PullCaretakerMedicinesAsync()
    {
        var email = await GetLiveUserEmailAsync();
        if (string.IsNullOrWhiteSpace(email))
            return (0, "Please log in with your email first.");

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
            var url = $"{GetServerBaseUrl()}/api/WebArchive/pending-meds?clientEmail={Uri.EscapeDataString(email)}";
            var pushed = await http.GetFromJsonAsync<List<PushedMedicineDto>>(url);

            if (pushed == null || pushed.Count == 0)
                return (0, $"Checked server for '{email}': 0 pending medicines found.");

            int added = 0;
            foreach (var p in pushed)
            {
                await AddMedicineWithTypeAsync(
                    p.MedicineName, p.DoseStrength, (MedicineCategory)p.Category,
                    DateTime.Today.AddYears(1), p.InitialStock, p.IntakesPerDay,
                    p.AmountPerIntake, p.DurationDays, lowThreshold: 5,
                    doctorName: $"Caretaker: {p.CaretakerName}",
                    instructions: p.Instructions,
                    isChronic: p.IsChronic,
                    syncToWeb: false);

                await http.PostAsync($"{GetServerBaseUrl()}/api/WebArchive/ack-pulled/{p.Id}", null);
                added++;
            }

            return (added, $"Received {added} new medicine(s) for '{email}' from your Caretaker!");
        }
        catch (Exception ex)
        {
            return (0, $"Sync error for '{email}': {ex.Message}");
        }
    }

    public async Task<(bool Ok, string Message)> SyncOverviewToWebAsync()
    {
        var email = await GetLiveUserEmailAsync();
        if (string.IsNullOrWhiteSpace(email))
            return (false, "Not logged in with an email.");

        await _overviewSyncLock.WaitAsync();
        try
        {
            var conditions = await GetAllChronicConditionsAsync();
            var activeMeds = await GetStockListAsync();

            var payload = new
            {
                clientEmail = email,
                conditions = conditions.Select(c => new
                {
                    id = c.Id,
                    conditionName = c.ConditionName,
                    diagnosedDate = c.DiagnosedDate,
                    notes = c.Notes
                }).ToList(),
                activeMedicines = activeMeds.Select(m => new
                {
                    id = m.Medicine.Id,
                    medicineName = m.TypeInfo.MedicineName,
                    doseStrength = m.Medicine.Dosage ?? "",
                    form = m.Medicine.Form ?? "Pill",
                    stockDisplay = m.StockDisplay,
                    isLowStock = m.IsLowStock,
                    intakesPerDay = m.Medicine.IntakesPerDay,
                    durationText = m.Medicine.IsChronic ? "∞ Infinite" : $"{m.Medicine.DurationDays} days",
                    isChronic = m.Medicine.IsChronic,
                    chronicConditionName = m.ChronicCondition?.ConditionName,
                    instructions = m.Medicine.Instructions
                }).ToList()
            };

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
            var url = $"{GetServerBaseUrl()}/api/WebArchive/sync-overview";
            var res = await http.PostAsJsonAsync(url, payload);

            if (!res.IsSuccessStatusCode)
                return (false, $"Overview sync HTTP {(int)res.StatusCode}: {await res.Content.ReadAsStringAsync()}");

            return (true, $"Synced {conditions.Count} disease(s) & {activeMeds.Count} active drug(s) for '{email}'.");
        }
        catch (Exception ex)
        {
            return (false, $"Overview sync error: {ex.Message}");
        }
        finally
        {
            _overviewSyncLock.Release();
        }
    }

    public async Task<(bool Ok, int AddedCount, string Message)> SyncAllWithWebAsync()
    {
        await SyncWebArchiveQueueAsync(forceResendAll: false);
        var pullRes = await PullCaretakerMedicinesAsync();
        var overviewRes = await SyncOverviewToWebAsync();

        if (!overviewRes.Ok)
            return (false, pullRes.AddedCount, overviewRes.Message);

        if (pullRes.AddedCount > 0)
            return (true, pullRes.AddedCount, $"Received {pullRes.AddedCount} Caretaker med(s)! {overviewRes.Message}");

        return (true, 0, overviewRes.Message);
    }

    // CHRONIC CONDITIONS & INFINITE MEDICINES
    public async Task<List<ChronicCondition>> GetAllChronicConditionsAsync()
    {
        var db = await _database.GetAsync();
        var uid = _auth.CurrentUserId;

        var list = await db.Table<ChronicCondition>()
            .Where(c => !c.IsDeleted)
            .ToListAsync();

        return list
            .Where(c => uid.HasValue && c.OwnerUserId == uid.Value)
            .OrderBy(c => c.ConditionName)
            .ToList();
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
            OwnerUserId = _auth.CurrentUserId,
            ConditionName = name.Trim(),
            DiagnosedDate = diagnosedDate,
            Notes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim()
        };
        item.Touch();
        await db.InsertAsync(item);

        _ = SyncOverviewToWebAsync();
        return item;
    }

    public async Task LinkExistingMedicineToChronicAsync(Guid medicineId, Guid conditionId)
    {
        var db = await _database.GetAsync();
        var med = await db.FindAsync<Medicine>(medicineId);
        if (med == null) return;

        med.ChronicConditionId = conditionId;
        med.IsChronic = true;
        med.EndDate = null;
        med.DurationDays = 0;
        med.Touch();
        await db.UpdateAsync(med);

        _ = SyncOverviewToWebAsync();
    }

    public async Task DeleteChronicConditionAsync(Guid conditionId)
    {
        var db = await _database.GetAsync();
        var condition = await db.FindAsync<ChronicCondition>(conditionId);
        if (condition == null) return;

        condition.IsDeleted = true;
        condition.Touch();
        await db.UpdateAsync(condition);

        var linkedMeds = await db.Table<Medicine>()
            .Where(m => !m.IsDeleted && m.ChronicConditionId == conditionId)
            .ToListAsync();
        foreach (var med in linkedMeds)
        {
            med.ChronicConditionId = null;
            med.Touch();
            await db.UpdateAsync(med);
        }

        _ = SyncOverviewToWebAsync();
    }
}
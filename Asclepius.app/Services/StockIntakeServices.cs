using System.Net.Http.Json;
using MedReminder.Data;

namespace Asclepius.App.Services;

// View model wrapper that combines Medicine + MedicineType subtype + Prescription for the UI
public class MedicineStockView
{
    public Medicine Medicine { get; set; } = new();
    public MedicineType TypeInfo { get; set; } = new(); // Will hold Pill, Syrup, or Cream!
    public Prescription? Prescription { get; set; }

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

// Payload containing ONLY what the web server archive requires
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

    // 1. Load all active medicines with their MedicineType subtype (Pill/Syrup/Cream) and Prescription
    public async Task<List<MedicineStockView>> GetStockListAsync()
    {
        var db = await _database.GetAsync();
        var meds = await db.Table<Medicine>().Where(m => !m.IsDeleted && m.IsActive).ToListAsync();
        var types = await db.Table<MedicineType>().Where(t => !t.IsDeleted).ToListAsync();
        var pills = await db.Table<Pill>().ToListAsync();
        var syrups = await db.Table<Syrup>().ToListAsync();
        var creams = await db.Table<Cream>().ToListAsync();
        var prescriptions = await db.Table<Prescription>().Where(p => !p.IsDeleted).ToListAsync();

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

            result.Add(new MedicineStockView
            {
                Medicine = med,
                TypeInfo = resolvedType,
                Prescription = rx
            });
        }

        return result;
    }

    // 2. Add a new Medicine + MedicineType subtype (Pill / Syrup / Cream) + Prescription info
    public async Task AddMedicineWithTypeAsync(
        string name,
        MedicineCategory category,
        DateTime expireDate,
        decimal initialStock,
        decimal doseAmount,
        decimal prescribedTotal,
        decimal lowThreshold,
        string doctorName,
        string instructions)
    {
        var db = await _database.GetAsync();

        await db.RunInTransactionAsync(conn =>
        {
            // Create Prescription record
            var rx = new Prescription
            {
                DoctorName = string.IsNullOrWhiteSpace(doctorName) ? "General Physician" : doctorName.Trim(),
                IssueDate = DateTime.Today,
                Notes = instructions
            };
            rx.Touch();
            conn.Insert(rx);

            // Create the inherited MedicineType subtype!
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
                    NumberOfIntakes = (int)initialStock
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
            string unit = category switch
            {
                MedicineCategory.Pill => "pills",
                MedicineCategory.Syrup => "cc",
                _ => "applications"
            };

            // Create Medicine linking both MedicineType FK and Prescription FK
            var med = new Medicine
            {
                MedicineTypeId = typeId,
                PrescriptionId = rx.Id,
                Name = name.Trim(),
                Form = category.ToString(),
                Dosage = $"{doseAmount:0.#} {unit}",
                Instructions = instructions,
                StartDate = DateTime.Today,
                StockQuantity = initialStock,
                LowStockThreshold = lowThreshold,
                DoseAmount = doseAmount,
                PrescribedTotal = prescribedTotal,
                PrescribedRemaining = prescribedTotal
            };
            med.Touch();
            conn.Insert(med);
        });
    }

    // 3. Check Reminder / Take Dose -> Deduct Stock & Prescription Remaining atomically!
    public async Task<(bool LowStockTriggered, string Message)> TakeDoseAsync(Guid medicineId)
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

            // Polymorphic deduction based on Medicine Category (Pill vs Syrup vs Cream)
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

            // Also reduce remaining prescription amount!
            med.StockQuantity = currentLeft;
            med.PrescribedRemaining = Math.Max(0, med.PrescribedRemaining - med.DoseAmount);
            med.Touch();
            conn.Update(med);
            // Update an existing Pending/Snoozed reminder if one exists, otherwise log an extra intake
            var pendingLog = conn.Table<DoseLog>()
                .Where(d => !d.IsDeleted && d.MedicineId == med.Id &&
                       (d.Status == DoseStatus.Pending || d.Status == DoseStatus.Snoozed))
                .OrderBy(d => d.ScheduledAt)
                .FirstOrDefault();

            if (pendingLog != null)
            {
                pendingLog.Status = DoseStatus.Taken;
                pendingLog.TakenAt = DateTime.UtcNow;
                pendingLog.SnoozedUntil = null;
                pendingLog.Touch();
                conn.Update(pendingLog);
            }
            else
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


        if (isLow && !string.IsNullOrEmpty(medName))
        {
            await _notifications.SendLowStockAlertAsync(medName, remainingText);
            return (true, $"Dose recorded! ⚠️ LOW SUPPLY ALERT: Only {remainingText} left for {medName}!");
        }

        return (false, $"Dose recorded for {medName}. Stock remaining: {remainingText}.");
    }

    // 4. Upload ONLY (Medicine, Date of Use, Date Finished, Note) to Web DB & Delete from Mobile
    public async Task<string> UploadToWebAndDeleteFromMobileAsync(
        Guid medicineId,
        DateTime finishDate,
        string note,
        string? webServerUploadUrl = null)
    {
        var db = await _database.GetAsync();
        var med = await db.FindAsync<Medicine>(medicineId);
        if (med == null) return "Medicine not found.";

        var payload = new WebArchiveUploadDto
        {
            MedicineName = med.Name,
            DateOfUse = med.StartDate,
            DateFinished = finishDate,
            Note = note.Trim()
        };

        // Try uploading to Web Server Database if URL is configured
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

        // Save in local archive outbox if server is offline, and DELETE active medicine from mobile!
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

            // Delete active medicine, reminders, and type stock from the mobile app
            conn.Execute("DELETE FROM Reminder WHERE MedicineId = ?", med.Id);
            conn.Delete<Pill>(med.MedicineTypeId);
            conn.Delete<Syrup>(med.MedicineTypeId);
            conn.Delete<Cream>(med.MedicineTypeId);
            conn.Delete<MedicineType>(med.MedicineTypeId);
            conn.Delete<Medicine>(med.Id);
        });

        return uploadedLive
            ? $"Uploaded '{payload.MedicineName}' to the web server database and deleted it from this phone!"
            : $"Archived '{payload.MedicineName}' (ready for web server sync) and deleted it from this phone!";
    }
    // 5. RESTOCK / REFILL MEDICINE (Adds user-specified amount to Pill, Syrup, or Cream)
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
}
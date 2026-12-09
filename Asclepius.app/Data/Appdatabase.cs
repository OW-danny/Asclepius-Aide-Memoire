// =====================================================================
// Asclepius Aide-Mémoire: Updated Data Layer for .NET MAUI (Offline-First)
// NuGet: sqlite-net-pcl, SQLitePCLRaw.bundle_green
// Aligned with teammate's PostgreSQL schema + Stock, Snooze, Auth & Settings.
// =====================================================================

using System.Globalization;
using System.Text.Json.Serialization;
using SQLite;

namespace MedReminder.Data;

// ---------- Field limits: must match the server's VARCHAR sizes ----------
public static class Limits
{
    public const int MedicineName = 150;
    public const int Dosage = 100;
    public const int Form = 50;
    public const int DoctorName = 150;
    public const int EntityType = 30;
    public const int ActivityDescription = 500;
}

// =====================================================================
// 1. SQLite Tables (sqlite-net creates these with CreateTableAsync<T>())
// =====================================================================

public abstract class SyncEntity
{
    [PrimaryKey] public Guid Id { get; set; } = Guid.NewGuid();

    // Always UTC. Call Touch() before every save so the row syncs.
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    // Soft delete, so deletions can sync to the server.
    public bool IsDeleted { get; set; }

    // true = changed on the phone, not yet pushed.
    [Indexed] public bool IsDirty { get; set; } = true;

    public void Touch()
    {
        UpdatedAt = DateTime.UtcNow;
        IsDirty = true;
    }
    // App-only column: isolates multiple accounts on the same device (never synced to server)
    [Indexed] public Guid? OwnerUserId { get; set; }
}

public class Prescription : SyncEntity
{
    [NotNull, MaxLength(Limits.DoctorName)] public string DoctorName { get; set; } = "";
    public DateTime IssueDate { get; set; } = DateTime.Today; // only the date part is synced
    public string? Notes { get; set; }
    public string? AttachmentPath { get; set; }               // optional local path for future attachments
    public bool IsArchived { get; set; }
}

public enum MedicineCategory { Pill = 0, Syrup = 1, Cream = 2 }

// Base Superclass Table: MEDICINE_TYPE (mId, medicineName, expireDate)
public class MedicineType : SyncEntity
{
    // Alias so code can use MId matching the EER diagram while keeping SyncEntity.Id!
    [Ignore]
    public Guid MId
    {
        get => Id;
        set => Id = value;
    }

    [NotNull, MaxLength(Limits.MedicineName)]
    public string MedicineName { get; set; } = "";

    public DateTime ExpireDate { get; set; } = DateTime.Today.AddYears(1);

    // Disjoint & Total discriminator: every MedicineType is strictly Pill, Syrup, or Cream
    public MedicineCategory Category { get; set; }

    // Polymorphic helpers overridden by subclasses
    public virtual string UnitName => "doses";
    public virtual string FormatStock(decimal fallbackStock) => $"{fallbackStock:0.##} {UnitName}";
}

// Subclass 1: PILL (int numberOfIntakes)
public class Pill : MedicineType
{
    public Pill() { Category = MedicineCategory.Pill; }
    public int NumberOfIntakes { get; set; }

    public override string UnitName => "pills";
    public override string FormatStock(decimal fallbackStock) => $"{NumberOfIntakes} pills";
}

// Subclass 2: SYRUP (decimal cc)
public class Syrup : MedicineType
{
    public Syrup() { Category = MedicineCategory.Syrup; }
    public decimal Cc { get; set; }

    public override string UnitName => "cc";
    public override string FormatStock(decimal fallbackStock) => $"{Cc:0.#} cc";
}

// Subclass 3: CREAM
public class Cream : MedicineType
{
    public Cream() { Category = MedicineCategory.Cream; }
    public override string UnitName => "applications";
}

// Local Outbox / Web Upload Record (holds ONLY: medicine, start date, finish date, note)
public class WebArchiveOutbox
{
    [PrimaryKey] public Guid Id { get; set; } = Guid.NewGuid();
    public string MedicineName { get; set; } = "";
    public DateTime DateOfUse { get; set; }
    public DateTime DateFinished { get; set; }
    public string Note { get; set; } = "";
    public bool IsUploadedToServer { get; set; }
    public string ClientEmail { get; set; } = "";
}
public class ChronicCondition : SyncEntity
{
    [NotNull, MaxLength(150)] public string ConditionName { get; set; } = "";
    public DateTime? DiagnosedDate { get; set; }
    public string? Notes { get; set; }
}

public class Medicine : SyncEntity
{
    [Indexed] public Guid MedicineTypeId { get; set; }                   // FK -> MedicineType (mId)
    [Indexed] public Guid? PrescriptionId { get; set; }                  // FK -> Prescription
    [Indexed] public Guid? ChronicConditionId { get; set; }  // FK -> ChronicCondition
    public bool IsChronic { get; set; } = false;             // true = ∞ Infinite Duration!

    [NotNull, MaxLength(Limits.MedicineName)] public string Name { get; set; } = "";
    [MaxLength(Limits.Form)] public string? Form { get; set; }           // "Pill", "Syrup", "Cream"
    [MaxLength(Limits.Dosage)] public string? Dosage { get; set; }       // e.g. "500mg" or "5cc"
    public string? Instructions { get; set; }
    public string? Notes { get; set; }
    public DateTime StartDate { get; set; } = DateTime.Today;
    public DateTime? EndDate { get; set; }
    public bool IsActive { get; set; } = true;

    // Stock, Dose & Prescription Tracking
    public decimal StockQuantity { get; set; } = 0;                      // Fallback / Cream applications left
    public decimal LowStockThreshold { get; set; } = 5;                  // Triggers low-supply alert
    public decimal DoseAmount { get; set; } = 1;
    public int IntakesPerDay { get; set; } = 1;
    public int DurationDays { get; set; } = 7;// e.g. 1 pill or 5.0 cc per intake
    public DateTime? LastResetAt { get; set; }
    public int SnoozeMinutes { get; set; } = 15;
    public decimal PrescribedTotal { get; set; } = 0;                    // Total prescribed by doctor
    public decimal PrescribedRemaining { get; set; } = 0;                // Goes down on each intake!
}

public class Reminder : SyncEntity
{
    [Indexed] public Guid MedicineId { get; set; }
    public TimeSpan TimeOfDay { get; set; }                              // e.g. 08:00:00
    public int DaysOfWeek { get; set; } = 127;                           // bitmask 1..127: Mon=1..Sun=64
    public bool IsEnabled { get; set; } = true;
}

public enum DoseStatus { Pending = 0, Taken = 1, Skipped = 2, Missed = 3, Snoozed = 4 }

public class DoseLog : SyncEntity
{
    [Indexed] public Guid MedicineId { get; set; }
    public Guid? ReminderId { get; set; }

    // Snapshot of the medicine at scheduling time
    [NotNull, MaxLength(Limits.MedicineName)] public string MedicineName { get; set; } = "";
    [MaxLength(Limits.Dosage)] public string? Dosage { get; set; }

    [Indexed] public DateTime ScheduledAt { get; set; }                  // UTC
    public DateTime? TakenAt { get; set; }                               // UTC, null until taken
    public DateTime? SnoozedUntil { get; set; }                          // UTC, used when Status == Snoozed
    public DoseStatus Status { get; set; } = DoseStatus.Pending;
}

public enum ActivityAction
{
    Login = 0,
    Logout = 1,
    MedicineAdded = 2,
    MedicineEdited = 3,
    MedicineDeleted = 4,
    ReminderAdded = 5,
    ReminderChanged = 6,
    ReminderDeleted = 7,
    PrescriptionAdded = 8,
    PrescriptionEdited = 9,
    PrescriptionArchived = 10,
    PrescriptionDeleted = 11,
    PasswordChanged = 12
}

public class ActivityLog : SyncEntity
{
    public ActivityAction Action { get; set; }
    [NotNull, MaxLength(Limits.EntityType)] public string EntityType { get; set; } = "";
    public Guid? EntityId { get; set; }                                  // No foreign key constraint
    [NotNull, MaxLength(Limits.ActivityDescription)] public string Description { get; set; } = "";
    [Indexed] public DateTime CreatedAt { get; set; } = DateTime.UtcNow; // UTC
}

// ---------- App-Only Tables (Never Synced to Server) ----------

public class SyncState
{
    [PrimaryKey] public int Id { get; set; } = 1;
    public string? LastPullCursor { get; set; }
}

public class LocalAccount
{
    [PrimaryKey] public Guid Id { get; set; } = Guid.NewGuid();
    [Unique, NotNull] public string Username { get; set; } = "";
    [Unique, NotNull] public string Email { get; set; } = "";
    [NotNull] public string PasswordHash { get; set; } = "";
    [NotNull] public string Salt { get; set; } = "";
    public string Role { get; set; } = "user";                           // Always "user" on mobile signup
    public string DisplayName { get; set; } = "";
    public string? ResetCode { get; set; }
    public DateTime? ResetCodeExpiresAt { get; set; }
}

public class UserSettings
{
    [PrimaryKey] public int Id { get; set; } = 1;
    public string DisplayName { get; set; } = "";
    public bool NotificationsEnabled { get; set; } = true;
    public string ReminderSound { get; set; } = "Default";
    public bool Use24HourFormat { get; set; } = true;
    public string DateFormat { get; set; } = "dd/MM/yyyy";
}

// =====================================================================
// 2. Sync DTOs: JSON shape sent to / received from the server.
// =====================================================================

public class PrescriptionDto
{
    [JsonPropertyName("id")] public Guid Id { get; set; }
    [JsonPropertyName("doctor_name")] public string DoctorName { get; set; } = "";
    [JsonPropertyName("issue_date")] public string IssueDate { get; set; } = "";
    [JsonPropertyName("notes")] public string? Notes { get; set; }
    [JsonPropertyName("is_archived")] public bool IsArchived { get; set; }
    [JsonPropertyName("is_deleted")] public bool IsDeleted { get; set; }
    [JsonPropertyName("updated_at")] public DateTime UpdatedAt { get; set; }
}

public class MedicineDto
{
    [JsonPropertyName("id")] public Guid Id { get; set; }
    [JsonPropertyName("prescription_id")] public Guid? PrescriptionId { get; set; }
    [JsonPropertyName("chronic_condition_id")] public Guid? ChronicConditionId { get; set; }
    [JsonPropertyName("is_chronic")] public bool IsChronic { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("form")] public string? Form { get; set; }
    [JsonPropertyName("dosage")] public string? Dosage { get; set; }
    [JsonPropertyName("intakes_per_day")] public int IntakesPerDay { get; set; } = 1;
    [JsonPropertyName("duration_days")] public int DurationDays { get; set; } = 7;
    [JsonPropertyName("instructions")] public string? Instructions { get; set; }
    [JsonPropertyName("notes")] public string? Notes { get; set; }
    [JsonPropertyName("start_date")] public string StartDate { get; set; } = "";
    [JsonPropertyName("end_date")] public string? EndDate { get; set; }
    [JsonPropertyName("is_active")] public bool IsActive { get; set; }
    [JsonPropertyName("stock_quantity")] public int StockQuantity { get; set; }
    [JsonPropertyName("low_stock_threshold")] public int LowStockThreshold { get; set; }
    [JsonPropertyName("dose_quantity")] public int DoseQuantity { get; set; }
    [JsonPropertyName("is_deleted")] public bool IsDeleted { get; set; }
    [JsonPropertyName("updated_at")] public DateTime UpdatedAt { get; set; }
    [JsonPropertyName("snooze_minutes")] public int SnoozeMinutes { get; set; } = 15;
}

public class ReminderDto
{
    [JsonPropertyName("id")] public Guid Id { get; set; }
    [JsonPropertyName("medicine_id")] public Guid MedicineId { get; set; }
    [JsonPropertyName("time_of_day")] public string TimeOfDay { get; set; } = "";
    [JsonPropertyName("days_of_week")] public int DaysOfWeek { get; set; }
    [JsonPropertyName("is_enabled")] public bool IsEnabled { get; set; }
    [JsonPropertyName("is_deleted")] public bool IsDeleted { get; set; }
    [JsonPropertyName("updated_at")] public DateTime UpdatedAt { get; set; }
}

public class DoseLogDto
{
    [JsonPropertyName("id")] public Guid Id { get; set; }
    [JsonPropertyName("medicine_id")] public Guid MedicineId { get; set; }
    [JsonPropertyName("reminder_id")] public Guid? ReminderId { get; set; }
    [JsonPropertyName("medicine_name")] public string MedicineName { get; set; } = "";
    [JsonPropertyName("dosage")] public string? Dosage { get; set; }
    [JsonPropertyName("scheduled_at")] public DateTime ScheduledAt { get; set; }
    [JsonPropertyName("taken_at")] public DateTime? TakenAt { get; set; }
    [JsonPropertyName("snoozed_until")] public DateTime? SnoozedUntil { get; set; }
    [JsonPropertyName("status")] public int Status { get; set; }
    [JsonPropertyName("is_deleted")] public bool IsDeleted { get; set; }
    [JsonPropertyName("updated_at")] public DateTime UpdatedAt { get; set; }
}

public class ActivityLogDto
{
    [JsonPropertyName("id")] public Guid Id { get; set; }
    [JsonPropertyName("action")] public int Action { get; set; }
    [JsonPropertyName("entity_type")] public string EntityType { get; set; } = "";
    [JsonPropertyName("entity_id")] public Guid? EntityId { get; set; }
    [JsonPropertyName("description")] public string Description { get; set; } = "";
    [JsonPropertyName("created_at")] public DateTime CreatedAt { get; set; }
    [JsonPropertyName("is_deleted")] public bool IsDeleted { get; set; }
    [JsonPropertyName("updated_at")] public DateTime UpdatedAt { get; set; }
}

// Always push in this exact order: prescriptions, medicines, reminders, dose_logs, activity_logs.
public class SyncPayload
{
    [JsonPropertyName("prescriptions")] public List<PrescriptionDto> Prescriptions { get; set; } = new();
    [JsonPropertyName("medicines")] public List<MedicineDto> Medicines { get; set; } = new();
    [JsonPropertyName("reminders")] public List<ReminderDto> Reminders { get; set; } = new();
    [JsonPropertyName("dose_logs")] public List<DoseLogDto> DoseLogs { get; set; } = new();
    [JsonPropertyName("activity_logs")] public List<ActivityLogDto> ActivityLogs { get; set; } = new();
}

public class SyncPullResponse : SyncPayload
{
    [JsonPropertyName("next_cursor")] public string? NextCursor { get; set; }
}

// =====================================================================
// 3. Mapping between SQLite rows and DTOs (All dates normalized to UTC)
// =====================================================================

public static class SyncMapper
{
    const string DateFmt = "yyyy-MM-dd";
    const string TimeFmt = @"hh\:mm\:ss";

    static DateTime ToUtc(DateTime d) => d.Kind == DateTimeKind.Local
        ? d.ToUniversalTime()
        : DateTime.SpecifyKind(d, DateTimeKind.Utc);

    static DateTime? ToUtc(DateTime? d) => d.HasValue ? ToUtc(d.Value) : null;
    static string FormatDate(DateTime d) => d.ToString(DateFmt, CultureInfo.InvariantCulture);
    static DateTime ParseDate(string s) => DateTime.ParseExact(s, DateFmt, CultureInfo.InvariantCulture);

    public static PrescriptionDto ToDto(this Prescription p) => new()
    {
        Id = p.Id,
        DoctorName = p.DoctorName,
        IssueDate = FormatDate(p.IssueDate),
        Notes = p.Notes,
        IsArchived = p.IsArchived,
        IsDeleted = p.IsDeleted,
        UpdatedAt = ToUtc(p.UpdatedAt)
    };

    public static Prescription ToEntity(this PrescriptionDto d) => new()
    {
        Id = d.Id,
        DoctorName = d.DoctorName,
        IssueDate = ParseDate(d.IssueDate),
        Notes = d.Notes,
        IsArchived = d.IsArchived,
        IsDeleted = d.IsDeleted,
        UpdatedAt = ToUtc(d.UpdatedAt),
        IsDirty = false
    };

    public static MedicineDto ToDto(this Medicine m) => new()
    {
        Id = m.Id,
        PrescriptionId = m.PrescriptionId,
        Name = m.Name,
        Form = m.Form,
        Dosage = m.Dosage,
        IntakesPerDay = m.IntakesPerDay,
        DurationDays = m.DurationDays,  
        Instructions = m.Instructions,
        Notes = m.Notes,
        StartDate = FormatDate(m.StartDate),
        EndDate = m.EndDate.HasValue ? FormatDate(m.EndDate.Value) : null,
        IsActive = m.IsActive,
        SnoozeMinutes = m.SnoozeMinutes > 0 ? m.SnoozeMinutes : 15,

        IsDeleted = m.IsDeleted,
        UpdatedAt = ToUtc(m.UpdatedAt)

    };

    public static Medicine ToEntity(this MedicineDto d) => new()
    {
        Id = d.Id,
        PrescriptionId = d.PrescriptionId,
        Name = d.Name,
        Form = d.Form,
        Dosage = d.Dosage,
        IntakesPerDay = d.IntakesPerDay,
        DurationDays = d.DurationDays,
        Instructions = d.Instructions,
        Notes = d.Notes,
        StartDate = ParseDate(d.StartDate),
        EndDate = string.IsNullOrEmpty(d.EndDate) ? null : ParseDate(d.EndDate),
        IsActive = d.IsActive,
        StockQuantity = d.StockQuantity,
        LowStockThreshold = d.LowStockThreshold,
        SnoozeMinutes = d.SnoozeMinutes > 0 ? d.SnoozeMinutes : 15 ,


        IsDeleted = d.IsDeleted,
        UpdatedAt = ToUtc(d.UpdatedAt),
        IsDirty = false
    };

    public static ReminderDto ToDto(this Reminder r) => new()
    {
        Id = r.Id,
        MedicineId = r.MedicineId,
        TimeOfDay = r.TimeOfDay.ToString(TimeFmt, CultureInfo.InvariantCulture),
        DaysOfWeek = r.DaysOfWeek,
        IsEnabled = r.IsEnabled,
        IsDeleted = r.IsDeleted,
        UpdatedAt = ToUtc(r.UpdatedAt)
    };

    public static Reminder ToEntity(this ReminderDto d) => new()
    {
        Id = d.Id,
        MedicineId = d.MedicineId,
        TimeOfDay = TimeSpan.Parse(d.TimeOfDay, CultureInfo.InvariantCulture),
        DaysOfWeek = d.DaysOfWeek,
        IsEnabled = d.IsEnabled,
        IsDeleted = d.IsDeleted,
        UpdatedAt = ToUtc(d.UpdatedAt),
        IsDirty = false
    };

    public static DoseLogDto ToDto(this DoseLog l) => new()
    {
        Id = l.Id,
        MedicineId = l.MedicineId,
        ReminderId = l.ReminderId,
        MedicineName = l.MedicineName,
        Dosage = l.Dosage,
        ScheduledAt = ToUtc(l.ScheduledAt),
        TakenAt = ToUtc(l.TakenAt),
        SnoozedUntil = ToUtc(l.SnoozedUntil),
        Status = (int)l.Status,
        IsDeleted = l.IsDeleted,
        UpdatedAt = ToUtc(l.UpdatedAt)
    };

    public static DoseLog ToEntity(this DoseLogDto d) => new()
    {
        Id = d.Id,
        MedicineId = d.MedicineId,
        ReminderId = d.ReminderId,
        MedicineName = d.MedicineName,
        Dosage = d.Dosage,
        ScheduledAt = ToUtc(d.ScheduledAt),
        TakenAt = ToUtc(d.TakenAt),
        SnoozedUntil = ToUtc(d.SnoozedUntil),
        Status = (DoseStatus)d.Status,
        IsDeleted = d.IsDeleted,
        UpdatedAt = ToUtc(d.UpdatedAt),
        IsDirty = false
    };

    public static ActivityLogDto ToDto(this ActivityLog a) => new()
    {
        Id = a.Id,
        Action = (int)a.Action,
        EntityType = a.EntityType,
        EntityId = a.EntityId,
        Description = a.Description,
        CreatedAt = ToUtc(a.CreatedAt),
        IsDeleted = a.IsDeleted,
        UpdatedAt = ToUtc(a.UpdatedAt)
    };

    public static ActivityLog ToEntity(this ActivityLogDto d) => new()
    {
        Id = d.Id,
        Action = (ActivityAction)d.Action,
        EntityType = d.EntityType,
        EntityId = d.EntityId,
        Description = d.Description,
        CreatedAt = ToUtc(d.CreatedAt),
        IsDeleted = d.IsDeleted,
        UpdatedAt = ToUtc(d.UpdatedAt),
        IsDirty = false
    };
}

// =====================================================================
// 4. Activity Logger Helper (Never pass passwords or secrets here!)
// =====================================================================

public static class ActivityLogger
{
    public static async Task LogAsync(
        SQLiteAsyncConnection db,
        ActivityAction action,
        string entityType,
        Guid? entityId,
        string description)
    {
        var safeType = entityType.Length > Limits.EntityType
            ? entityType[..Limits.EntityType]
            : entityType;

        var safeDesc = description.Length > Limits.ActivityDescription
            ? description[..Limits.ActivityDescription]
            : description;

        var log = new ActivityLog
        {
            Action = action,
            EntityType = safeType,
            EntityId = entityId,
            Description = safeDesc,
            CreatedAt = DateTime.UtcNow
        };
        log.Touch();
        await db.InsertAsync(log);
    }
}

// =====================================================================
// 5. Database Setup (Default sqlite-net settings preserved!)
// =====================================================================

public class AppDatabase
{
    const SQLiteOpenFlags Flags =
        SQLiteOpenFlags.ReadWrite | SQLiteOpenFlags.Create | SQLiteOpenFlags.SharedCache;

    readonly SemaphoreSlim _lock = new(1, 1);
    SQLiteAsyncConnection? _db;

    public async Task<SQLiteAsyncConnection> GetAsync()
    {
        if (_db != null) return _db;

        await _lock.WaitAsync();
        try
        {
            if (_db != null) return _db;

            var path = Path.Combine(FileSystem.AppDataDirectory, "medreminder.db3");
            var db = new SQLiteAsyncConnection(path, Flags);

            await db.CreateTableAsync<Prescription>();
            await db.CreateTableAsync<Medicine>();
            await db.CreateTableAsync<Reminder>();
            await db.CreateTableAsync<DoseLog>();
            await db.CreateTableAsync<ActivityLog>();
            await db.CreateTableAsync<SyncState>();
            await db.CreateTableAsync<LocalAccount>();
            await db.CreateTableAsync<UserSettings>();
            await db.CreateTableAsync<MedicineType>();
            await db.CreateTableAsync<Pill>();
            await db.CreateTableAsync<Syrup>();
            await db.CreateTableAsync<Cream>();
            await db.CreateTableAsync<WebArchiveOutbox>();
            await db.CreateTableAsync<ChronicCondition>();


            await db.InsertOrReplaceAsync(
                (await db.FindAsync<SyncState>(1)) ?? new SyncState { Id = 1 });
            await db.InsertOrReplaceAsync(
                (await db.FindAsync<UserSettings>(1)) ?? new UserSettings { Id = 1 });

            _db = db;
            return _db;
        }
        finally { _lock.Release(); }
    }

    // Call on logout when synced with a server. Keep localAccounts in offline demo mode!
    public async Task ClearAllAsync(bool clearLocalAccounts = false)
    {
        var db = await GetAsync();
        await db.DeleteAllAsync<ActivityLog>();
        await db.DeleteAllAsync<DoseLog>();
        await db.DeleteAllAsync<Reminder>();
        await db.DeleteAllAsync<Medicine>();
        await db.DeleteAllAsync<Prescription>();
        await db.DeleteAllAsync<ChronicCondition>();
        if (clearLocalAccounts)
            await db.DeleteAllAsync<LocalAccount>();

        await db.InsertOrReplaceAsync(new SyncState { Id = 1, LastPullCursor = null });
    }
}
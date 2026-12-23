using System.ComponentModel.DataAnnotations;

namespace Asclepius_Aide_Memoire.Entities
{
    // 1. Stores finished medicines uploaded from the mobile app
    public class ArchivedMedicine
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        [Required] public string ClientUserId { get; set; } = "";
        [Required] public string ClientEmail { get; set; } = "";
        [Required, MaxLength(150)] public string MedicineName { get; set; } = "";
        public DateTime DateOfUse { get; set; }
        public DateTime DateFinished { get; set; }
        public string Note { get; set; } = "";
        public DateTime ArchivedAt { get; set; } = DateTime.UtcNow;
    }

    // 2. Links a Doctor or Caretaker to their Clients
    public class CareLink
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        [Required] public string ProfessionalUserId { get; set; } = ""; // Doctor or Caretaker ID
        [Required] public string ProfessionalRole { get; set; } = "";   // "doctor" or "caretaker"
        [Required] public string ClientUserId { get; set; } = "";
        public DateTime LinkedAt { get; set; } = DateTime.UtcNow;
    }

    // 3. Stores new medicines pushed by a Caretaker for a client's phone to pick up
    public class PushedMedicine
    {
        public Guid Id { get; set; } = Guid.NewGuid();
        [Required] public string ClientUserId { get; set; } = "";
        [Required] public string CaretakerUserId { get; set; } = "";
        public string CaretakerName { get; set; } = "";
        [Required, MaxLength(150)] public string MedicineName { get; set; } = "";
        public string DoseStrength { get; set; } = "";
        public int Category { get; set; } = 0; // 0 = Pill, 1 = Syrup, 2 = Cream
        public decimal InitialStock { get; set; } = 10;
        public int IntakesPerDay { get; set; } = 1;
        public decimal AmountPerIntake { get; set; } = 1;
        public int DurationDays { get; set; } = 7;
        public bool IsChronic { get; set; } = false;
        public string Instructions { get; set; } = "";
        public bool IsPulledByPhone { get; set; } = false;
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    }
    // 4. Snapshot of client's chronic conditions synced from mobile
    public class ClientChronicCondition
    {
        public Guid Id { get; set; }
        [Required] public string ClientUserId { get; set; } = "";
        [Required] public string ClientEmail { get; set; } = "";
        [Required, MaxLength(150)] public string ConditionName { get; set; } = "";
        public DateTime? DiagnosedDate { get; set; }
        public string? Notes { get; set; }
        public DateTime SyncedAt { get; set; } = DateTime.UtcNow;
    }

    // 5. Snapshot of client's currently active drugs synced from mobile
    public class ClientActiveMedicine
    {
        public Guid Id { get; set; }
        [Required] public string ClientUserId { get; set; } = "";
        [Required] public string ClientEmail { get; set; } = "";
        [Required, MaxLength(150)] public string MedicineName { get; set; } = "";
        public string DoseStrength { get; set; } = "";
        public string Form { get; set; } = "";
        public string StockDisplay { get; set; } = "";
        public bool IsLowStock { get; set; }
        public int IntakesPerDay { get; set; }
        public string DurationText { get; set; } = "";
        public bool IsChronic { get; set; }
        public string? ChronicConditionName { get; set; }
        public string? Instructions { get; set; }
        public DateTime SyncedAt { get; set; } = DateTime.UtcNow;
    }
}
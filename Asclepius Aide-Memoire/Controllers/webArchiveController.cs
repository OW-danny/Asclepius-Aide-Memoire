using Asclepius_Aide_Memoire.Entities;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Asclepius_Aide_Memoire.Controllers
{
    public class WebArchiveUploadRequest
    {
        public string ClientEmail { get; set; } = "";
        public string MedicineName { get; set; } = "";
        public DateTime DateOfUse { get; set; }
        public DateTime DateFinished { get; set; }
        public string Note { get; set; } = "";
    }

    [ApiController]
    [Route("api/[controller]")]
    public class WebArchiveController : ControllerBase
    {
        private readonly AppDbContext _db;
        private readonly UserManager<IdentityUser> _userManager;

        public WebArchiveController(AppDbContext db, UserManager<IdentityUser> userManager)
        {
            _db = db;
            _userManager = userManager;
        }

        // 1. Mobile uploads finished medicine (medicine, start date, finish date, note)
        [HttpPost("upload")]
        public async Task<IActionResult> Upload([FromBody] WebArchiveUploadRequest req)
        {

            if (string.IsNullOrWhiteSpace(req.MedicineName) || string.IsNullOrWhiteSpace(req.ClientEmail))
                return BadRequest("MedicineName and ClientEmail are required.");

            var cleanEmail = req.ClientEmail.Trim();
            var user = await _userManager.FindByEmailAsync(cleanEmail);

            var entry = new ArchivedMedicine
            {
                ClientUserId = user?.Id ?? cleanEmail.ToLowerInvariant(),
                ClientEmail = cleanEmail.ToLowerInvariant(),
                MedicineName = req.MedicineName.Trim(),
                DateOfUse = req.DateOfUse,
                DateFinished = req.DateFinished,
                Note = string.IsNullOrWhiteSpace(req.Note) ? "Completed treatment." : req.Note.Trim()
            };


            _db.ArchivedMedicines.Add(entry);
            await _db.SaveChangesAsync();

            return Ok(new { success = true, id = entry.Id });
        }

        // 2. Mobile checks if a Caretaker pushed any new medicines for this client
        [HttpGet("pending-meds")]
        public async Task<IActionResult> GetPendingMeds([FromQuery] string clientEmail)
        {
            if (string.IsNullOrWhiteSpace(clientEmail))
                return Ok(Array.Empty<PushedMedicine>());

            var clean = clientEmail.Trim().ToLowerInvariant();
            var user = await _userManager.FindByEmailAsync(clientEmail.Trim())
                       ?? await _db.Users.FirstOrDefaultAsync(u =>
                           (u.Email != null && u.Email.ToLower() == clean) ||
                           (u.UserName != null && u.UserName.ToLower() == clean));

            if (user == null)
                return Ok(Array.Empty<PushedMedicine>());

            var pending = await _db.PushedMedicines
                .Where(p => p.ClientUserId == user.Id && !p.IsPulledByPhone)
                .OrderBy(p => p.CreatedAt)
                .ToListAsync();

            return Ok(pending);
        }

        // 3. Mobile confirms it saved the Caretaker's pushed medicine into SQLite
        [HttpPost("ack-pulled/{id:guid}")]
        public async Task<IActionResult> AcknowledgePulled(Guid id)
        {
            var med = await _db.PushedMedicines.FindAsync(id);
            if (med == null) return NotFound();

            med.IsPulledByPhone = true;
            await _db.SaveChangesAsync();
            return Ok(new { success = true });
        }
        public class ClientConditionSyncItem
        {
            public Guid Id { get; set; }
            public string ConditionName { get; set; } = "";
            public DateTime? DiagnosedDate { get; set; }
            public string? Notes { get; set; }
        }

        public class ClientMedicineSyncItem
        {
            public Guid Id { get; set; }
            public string MedicineName { get; set; } = "";
            public string DoseStrength { get; set; } = "";
            public string Form { get; set; } = "";
            public string StockDisplay { get; set; } = "";
            public bool IsLowStock { get; set; }
            public int IntakesPerDay { get; set; }
            public string DurationText { get; set; } = "";
            public bool IsChronic { get; set; }
            public string? ChronicConditionName { get; set; }
            public string? Instructions { get; set; }
        }

        public class ClientOverviewSyncRequest
        {
            public string ClientEmail { get; set; } = "";
            public List<ClientConditionSyncItem> Conditions { get; set; } = new();
            public List<ClientMedicineSyncItem> ActiveMedicines { get; set; } = new();
        }
        // 4. Mobile syncs client's current Chronic Diseases & Active Medicines for Caretaker/Doctor view
        [HttpPost("sync-overview")]
        public async Task<IActionResult> SyncOverview([FromBody] ClientOverviewSyncRequest req)
        {
            if (string.IsNullOrWhiteSpace(req.ClientEmail))
                return BadRequest("ClientEmail is required.");

            var cleanEmail = req.ClientEmail.Trim().ToLowerInvariant();
            var user = await _userManager.FindByEmailAsync(req.ClientEmail.Trim())
                       ?? await _db.Users.FirstOrDefaultAsync(u => u.Email != null && u.Email.ToLower() == cleanEmail);

            var clientUserId = user?.Id ?? cleanEmail;

            // Delete old snapshot directly in SQL (no EF tracking conflicts!)
            await _db.ClientChronicConditions
                .Where(c => c.ClientUserId == clientUserId || c.ClientEmail == cleanEmail)
                .ExecuteDeleteAsync();

            await _db.ClientActiveMedicines
                .Where(m => m.ClientUserId == clientUserId || m.ClientEmail == cleanEmail)
                .ExecuteDeleteAsync();

            foreach (var c in req.Conditions)
            {
                _db.ClientChronicConditions.Add(new ClientChronicCondition
                {
                    Id = Guid.NewGuid(),
                    ClientUserId = clientUserId,
                    ClientEmail = cleanEmail,
                    ConditionName = c.ConditionName,
                    DiagnosedDate = c.DiagnosedDate,
                    Notes = c.Notes,
                    SyncedAt = DateTime.UtcNow
                });
            }

            foreach (var m in req.ActiveMedicines)
            {
                _db.ClientActiveMedicines.Add(new ClientActiveMedicine
                {
                    Id = Guid.NewGuid(),
                    ClientUserId = clientUserId,
                    ClientEmail = cleanEmail,
                    MedicineName = m.MedicineName,
                    DoseStrength = m.DoseStrength,
                    Form = m.Form,
                    StockDisplay = m.StockDisplay,
                    IsLowStock = m.IsLowStock,
                    IntakesPerDay = m.IntakesPerDay,
                    DurationText = m.DurationText,
                    IsChronic = m.IsChronic,
                    ChronicConditionName = m.ChronicConditionName,
                    Instructions = m.Instructions,
                    SyncedAt = DateTime.UtcNow
                });
            }

            await _db.SaveChangesAsync();
            return Ok(new { success = true, conditions = req.Conditions.Count, meds = req.ActiveMedicines.Count });
        }
    }

}
using Asclepius_Aide_Memoire.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace Asclepius_Aide_Memoire.Pages.Portal
{
    [Authorize(AuthenticationSchemes = "Identity.Application", Roles = "doctor,caretaker")]
    public class ClientDetailsModel : PageModel
    {
        private readonly AppDbContext _db;
        private readonly UserManager<IdentityUser> _userManager;

        public ClientDetailsModel(AppDbContext db, UserManager<IdentityUser> userManager)
        {
            _db = db;
            _userManager = userManager;
        }

        public IdentityUser? ClientUser { get; set; }
        public bool IsCaretaker => User.IsInRole("caretaker");
        public string Message { get; set; } = "";

        public List<ClientChronicCondition> ChronicConditions { get; set; } = new();
        public List<ClientActiveMedicine> ActiveMedicines { get; set; } = new();
        public List<ClientActiveMedicine> ChronicMedicines => ActiveMedicines.Where(m => m.IsChronic).ToList();
        public List<ArchivedMedicine> Archives { get; set; } = new();
        public List<PushedMedicine> PushedMeds { get; set; } = new();

        public async Task<IActionResult> OnGetAsync(string clientId)
        {
            if (TempData["PushMessage"] is string msg)
                Message = msg;

            if (!await LoadClientAsync(clientId))
                return RedirectToPage("/Portal/Index");

            return Page();
        }

        public async Task<IActionResult> OnPostPushMedicineAsync(
            string ClientId,
            string MedicineName,
            string DoseStrength,
            int Category,
            decimal InitialStock,
            int IntakesPerDay,
            decimal AmountPerIntake,
            int DurationDays,
            string Instructions,
            bool IsChronic)
        {
            if (!User.IsInRole("caretaker"))
                return Forbid();

            var me = await _userManager.GetUserAsync(User);
            if (me == null || !await LoadClientAsync(ClientId))
                return RedirectToPage("/Portal/Index");

            var pushed = new PushedMedicine
            {
                ClientUserId = ClientId,
                CaretakerUserId = me.Id,
                CaretakerName = me.UserName ?? "Caretaker",
                MedicineName = MedicineName.Trim(),
                DoseStrength = DoseStrength?.Trim() ?? "",
                Category = Category,
                InitialStock = InitialStock,
                IntakesPerDay = Math.Max(1, IntakesPerDay),
                AmountPerIntake = Math.Max(0.5m, AmountPerIntake),
                DurationDays = IsChronic ? 0 : Math.Max(1, DurationDays),
                IsChronic = IsChronic,
                Instructions = Instructions?.Trim() ?? ""
            };

            _db.PushedMedicines.Add(pushed);
            await _db.SaveChangesAsync();

            TempData["PushMessage"] = $"Pushed '{pushed.MedicineName}'! Tell your client to tap '📩 Sync Caretaker' on their phone.";
            return RedirectToPage("/Portal/ClientDetails", new { clientId = ClientId });
        }

        public async Task<IActionResult> OnPostDeletePushedAsync(Guid pushedId, string clientId)
        {
            if (!User.IsInRole("caretaker"))
                return Forbid();

            var item = await _db.PushedMedicines.FindAsync(pushedId);
            if (item != null)
            {
                _db.PushedMedicines.Remove(item);
                await _db.SaveChangesAsync();
                TempData["PushMessage"] = $"Removed '{item.MedicineName}' from pushed list.";
            }

            return RedirectToPage("/Portal/ClientDetails", new { clientId });
        }

        private async Task<bool> LoadClientAsync(string clientId)
        {
            var me = await _userManager.GetUserAsync(User);
            if (me == null) return false;

            bool isLinked = await _db.CareLinks.AnyAsync(c =>
                c.ProfessionalUserId == me.Id && c.ClientUserId == clientId);
            if (!isLinked) return false;

            ClientUser = await _userManager.FindByIdAsync(clientId);
            if (ClientUser == null) return false;

            var clientEmail = (ClientUser.Email ?? "").ToLowerInvariant();

            ChronicConditions = await _db.ClientChronicConditions
                .Where(c => c.ClientUserId == clientId || c.ClientEmail == clientEmail)
                .OrderBy(c => c.ConditionName)
                .ToListAsync();

            ActiveMedicines = await _db.ClientActiveMedicines
                .Where(m => m.ClientUserId == clientId || m.ClientEmail == clientEmail)
                .OrderBy(m => m.MedicineName)
                .ToListAsync();

            Archives = await _db.ArchivedMedicines
                .Where(a => a.ClientUserId == clientId || a.ClientEmail == clientEmail)
                .OrderByDescending(a => a.DateFinished)
                .ToListAsync();

            PushedMeds = await _db.PushedMedicines
                .Where(p => p.ClientUserId == clientId)
                .OrderByDescending(p => p.CreatedAt)
                .ToListAsync();

            return true;
        }
    }
}
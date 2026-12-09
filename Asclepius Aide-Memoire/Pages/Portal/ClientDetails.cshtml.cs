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
        public List<ArchivedMedicine> Archives { get; set; } = new();
        public List<PushedMedicine> PushedMeds { get; set; } = new();

        public async Task<IActionResult> OnGetAsync(string clientId)
        {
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
                return Forbid(); // Strictly blocks Doctors from pushing medicines!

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

            Message = $"Pushed '{pushed.MedicineName}'! Tell your client to tap '📩 Sync Caretaker' in their mobile app.";
            await LoadClientAsync(ClientId);
            return Page();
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
using Asclepius_Aide_Memoire.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace Asclepius_Aide_Memoire.Pages.Portal
{
    [Authorize(AuthenticationSchemes = "Identity.Application")]
    public class IndexModel : PageModel
    {
        private readonly AppDbContext _db;
        private readonly UserManager<IdentityUser> _userManager;
        private readonly RoleManager<IdentityRole> _roleManager;

        public IndexModel(AppDbContext db, UserManager<IdentityUser> userManager, RoleManager<IdentityRole> roleManager)
        {
            _db = db;
            _userManager = userManager;
            _roleManager = roleManager;
        }

        public bool IsProfessional { get; set; }
        public string RoleName { get; set; } = "user";
        public string StatusMessage { get; set; } = "";
        public List<IdentityUser> Clients { get; set; } = new();
        public List<ArchivedMedicine> OwnArchives { get; set; } = new();

        public async Task OnGetAsync()
        {
            await LoadDashboardAsync();
        }

        public async Task<IActionResult> OnPostAddClientAsync(string ClientEmail)
        {
            var me = await _userManager.GetUserAsync(User);
            if (me == null) return RedirectToPage("/Portal/Login");

            var cleanEmail = ClientEmail.Trim();
            var client = await _userManager.FindByEmailAsync(cleanEmail);

            // If patient created their account offline on mobile first, auto-create their server link profile
            if (client == null)
            {
                client = new IdentityUser
                {
                    UserName = cleanEmail,
                    Email = cleanEmail,
                    EmailConfirmed = true
                };
                await _userManager.CreateAsync(client, "TempClientPass123!");
                if (!await _roleManager.RoleExistsAsync("user"))
                    await _roleManager.CreateAsync(new IdentityRole("user"));
                await _userManager.AddToRoleAsync(client, "user");
            }

            bool alreadyLinked = await _db.CareLinks.AnyAsync(c =>
                c.ProfessionalUserId == me.Id && c.ClientUserId == client.Id);

            if (!alreadyLinked)
            {
                var myRole = User.IsInRole("caretaker") ? "caretaker" : "doctor";
                _db.CareLinks.Add(new CareLink
                {
                    ProfessionalUserId = me.Id,
                    ProfessionalRole = myRole,
                    ClientUserId = client.Id
                });
                await _db.SaveChangesAsync();
                StatusMessage = $"Added {client.Email} to your client list!";
            }
            else
            {
                StatusMessage = $"{client.Email} is already in your client list.";
            }

            await LoadDashboardAsync();
            return Page();
        }

        private async Task LoadDashboardAsync()
        {
            var me = await _userManager.GetUserAsync(User);
            if (me == null) return;

            if (User.IsInRole("caretaker"))
            {
                IsProfessional = true;
                RoleName = "caretaker";
            }
            else if (User.IsInRole("doctor"))
            {
                IsProfessional = true;
                RoleName = "doctor";
            }

            if (IsProfessional)
            {
                var linkedIds = await _db.CareLinks
                    .Where(c => c.ProfessionalUserId == me.Id)
                    .Select(c => c.ClientUserId)
                    .ToListAsync();

                Clients = await _userManager.Users
                    .Where(u => linkedIds.Contains(u.Id))
                    .ToListAsync();
            }
            else
            {
                var myEmail = (me.Email ?? "").ToLowerInvariant();
                OwnArchives = await _db.ArchivedMedicines
                    .Where(a => a.ClientUserId == me.Id || a.ClientEmail == myEmail)
                    .OrderByDescending(a => a.DateFinished)
                    .ToListAsync();
            }
        }
    }
}
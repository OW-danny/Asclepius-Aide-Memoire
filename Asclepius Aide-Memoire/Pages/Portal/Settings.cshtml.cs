using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Asclepius_Aide_Memoire.Pages.Portal
{
    [Authorize(AuthenticationSchemes = "Identity.Application")]
    public class SettingsModel : PageModel
    {
        private readonly UserManager<IdentityUser> _userManager;
        private readonly SignInManager<IdentityUser> _signInManager;

        public SettingsModel(UserManager<IdentityUser> userManager, SignInManager<IdentityUser> signInManager)
        {
            _userManager = userManager;
            _signInManager = signInManager;
        }

        public string CurrentUsername { get; set; } = "";
        public string CurrentEmail { get; set; } = "";
        public string RoleName { get; set; } = "user";
        public string SuccessMsg { get; set; } = "";
        public string ErrorMsg { get; set; } = "";

        public async Task OnGetAsync() => await LoadUserAsync();

        public async Task<IActionResult> OnPostUpdateProfileAsync(string Username, string Email)
        {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) return RedirectToPage("/Portal/Login");

            user.UserName = Username.Trim();
            user.Email = Email.Trim();
            var res = await _userManager.UpdateAsync(user);

            if (res.Succeeded)
            {
                await _signInManager.RefreshSignInAsync(user);
                SuccessMsg = "Profile updated!";
            }
            else
            {
                ErrorMsg = string.Join(" ", res.Errors.Select(e => e.Description));
            }

            await LoadUserAsync();
            return Page();
        }

        public async Task<IActionResult> OnPostChangePasswordAsync(string CurrentPassword, string NewPassword)
        {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) return RedirectToPage("/Portal/Login");

            var res = await _userManager.ChangePasswordAsync(user, CurrentPassword, NewPassword);
            if (res.Succeeded)
                SuccessMsg = "Password changed successfully!";
            else
                ErrorMsg = string.Join(" ", res.Errors.Select(e => e.Description));

            await LoadUserAsync();
            return Page();
        }

        public async Task<IActionResult> OnPostLogoutAsync()
        {
            await _signInManager.SignOutAsync();
            return RedirectToPage("/Portal/Login");
        }

        private async Task LoadUserAsync()
        {
            var user = await _userManager.GetUserAsync(User);
            if (user == null) return;
            CurrentUsername = user.UserName ?? "";
            CurrentEmail = user.Email ?? "";
            var roles = await _userManager.GetRolesAsync(user);
            RoleName = roles.FirstOrDefault() ?? "user";
        }
    }
}
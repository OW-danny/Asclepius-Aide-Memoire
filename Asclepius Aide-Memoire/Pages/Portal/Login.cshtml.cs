using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Asclepius_Aide_Memoire.Pages.Portal
{
    public class LoginModel : PageModel
    {
        private readonly SignInManager<IdentityUser> _signInManager;
        private readonly UserManager<IdentityUser> _userManager;
        private readonly RoleManager<IdentityRole> _roleManager;

        public LoginModel(
            SignInManager<IdentityUser> signInManager,
            UserManager<IdentityUser> userManager,
            RoleManager<IdentityRole> roleManager)
        {
            _signInManager = signInManager;
            _userManager = userManager;
            _roleManager = roleManager;
        }

        public string ErrorMessage { get; set; } = "";
        public string SuccessMessage { get; set; } = "";

        public void OnGet() { }

        public async Task<IActionResult> OnPostLoginAsync(string UsernameOrEmail, string Password)
        {
            var user = await _userManager.FindByEmailAsync(UsernameOrEmail.Trim())
                       ?? await _userManager.FindByNameAsync(UsernameOrEmail.Trim());

            if (user == null)
            {
                ErrorMessage = "Invalid username/email or password.";
                return Page();
            }

            var result = await _signInManager.PasswordSignInAsync(user, Password, isPersistent: true, lockoutOnFailure: false);
            if (!result.Succeeded)
            {
                ErrorMessage = "Invalid username/email or password.";
                return Page();
            }

            return RedirectToPage("/Portal/Index");
        }

        public async Task<IActionResult> OnPostRegisterAsync(string RegUsername, string RegEmail, string RegPassword, string RegRole)
        {
            var role = (RegRole == "doctor" || RegRole == "caretaker") ? RegRole : "user";

            var existing = await _userManager.FindByEmailAsync(RegEmail.Trim())
                           ?? await _userManager.FindByNameAsync(RegUsername.Trim());
            if (existing != null)
            {
                ErrorMessage = "That username or email is already taken.";
                return Page();
            }

            var user = new IdentityUser
            {
                UserName = RegUsername.Trim(),
                Email = RegEmail.Trim(),
                EmailConfirmed = true
            };

            var createRes = await _userManager.CreateAsync(user, RegPassword);
            if (!createRes.Succeeded)
            {
                ErrorMessage = string.Join(" ", createRes.Errors.Select(e => e.Description));
                return Page();
            }

            if (!await _roleManager.RoleExistsAsync(role))
                await _roleManager.CreateAsync(new IdentityRole(role));

            await _userManager.AddToRoleAsync(user, role);

            SuccessMessage = $"Created {role.ToUpper()} account '{user.UserName}'! You can now log in above.";
            return Page();
        }
    }
}
using System.Security.Cryptography;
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

        public string ActiveTab { get; set; } = "login";
        public bool ResetCodeSent { get; set; }
        public string ResetEmail { get; set; } = "";
        public string PrefillLogin { get; set; } = "";
        public string ErrorMessage { get; set; } = "";
        public string SuccessMessage { get; set; } = "";

        public void OnGet(string? tab)
        {
            ActiveTab = (tab == "register" || tab == "forgot") ? tab : "login";
        }

        public async Task<IActionResult> OnPostLoginAsync(string UsernameOrEmail, string Password)
        {
            ActiveTab = "login";
            var input = UsernameOrEmail?.Trim() ?? "";
            var user = await _userManager.FindByEmailAsync(input)
                       ?? await _userManager.FindByNameAsync(input);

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
            ActiveTab = "register";
            var role = (RegRole == "doctor" || RegRole == "caretaker") ? RegRole : "user";

            var existing = await _userManager.FindByEmailAsync(RegEmail.Trim())
                           ?? await _userManager.FindByNameAsync(RegUsername.Trim());

            if (existing != null)
            {
                if (await _userManager.CheckPasswordAsync(existing, "TempClientPass123!"))
                {
                    existing.UserName = RegUsername.Trim();
                    await _userManager.UpdateAsync(existing);
                    await _userManager.RemovePasswordAsync(existing);
                    var fixPass = await _userManager.AddPasswordAsync(existing, RegPassword);
                    if (!fixPass.Succeeded)
                    {
                        ErrorMessage = string.Join(" ", fixPass.Errors.Select(e => e.Description));
                        return Page();
                    }
                    ActiveTab = "login";
                    PrefillLogin = existing.UserName ?? "";
                    SuccessMessage = "Account activated! You can now log in.";
                    return Page();
                }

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

            ActiveTab = "login";
            PrefillLogin = user.UserName;
            SuccessMessage = $"Created {role.ToUpper()} account '{user.UserName}'! You can now log in.";
            return Page();
        }

        public async Task<IActionResult> OnPostRequestResetAsync(string ForgotEmail)
        {
            ActiveTab = "forgot";
            var cleanEmail = ForgotEmail?.Trim() ?? "";
            var user = await _userManager.FindByEmailAsync(cleanEmail);

            if (user == null)
            {
                ErrorMessage = "No account found with that email address.";
                return Page();
            }

            var identityToken = await _userManager.GeneratePasswordResetTokenAsync(user);
            var demoCode = RandomNumberGenerator.GetInt32(100000, 999999).ToString();

            TempData["ResetEmail"] = cleanEmail;
            TempData["ResetToken"] = identityToken;
            TempData["DemoCode"] = demoCode;

            ResetEmail = cleanEmail;
            ResetCodeSent = true;
            SuccessMessage = $"Your demo reset code is: {demoCode}";
            return Page();
        }

        public async Task<IActionResult> OnPostResetPasswordAsync(string ResetEmail, string EnteredCode, string NewPassword)
        {
            ActiveTab = "forgot";
            this.ResetEmail = ResetEmail;

            var expectedEmail = TempData["ResetEmail"]?.ToString();
            var expectedCode = TempData["DemoCode"]?.ToString();
            var realToken = TempData["ResetToken"]?.ToString();

            if (string.IsNullOrEmpty(expectedCode) ||
                string.IsNullOrEmpty(realToken) ||
                !string.Equals(expectedEmail, ResetEmail, StringComparison.OrdinalIgnoreCase) ||
                EnteredCode?.Trim() != expectedCode)
            {
                // Preserve TempData so user can retry entering the code
                TempData.Keep();
                ResetCodeSent = true;
                ErrorMessage = "Invalid or expired reset code.";
                return Page();
            }

            var user = await _userManager.FindByEmailAsync(ResetEmail);
            if (user == null)
            {
                ErrorMessage = "Account not found.";
                return Page();
            }

            var result = await _userManager.ResetPasswordAsync(user, realToken, NewPassword);
            if (!result.Succeeded)
            {
                TempData.Keep();
                ResetCodeSent = true;
                ErrorMessage = string.Join(" ", result.Errors.Select(e => e.Description));
                return Page();
            }

            ActiveTab = "login";
            PrefillLogin = user.UserName ?? ResetEmail;
            SuccessMessage = "Password reset successfully! You can now log in.";
            return Page();
        }
    }
}  

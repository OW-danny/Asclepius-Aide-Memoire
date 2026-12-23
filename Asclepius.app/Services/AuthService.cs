using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.Maui.Devices;
using Microsoft.Maui.Storage;
using MedReminder.Data;
using SQLite;
using Asclepius.App.Models;

namespace Asclepius.App.Services;

public interface IAuthService
{
    bool IsLoggedIn { get; }
    Guid? CurrentUserId { get; }
    string? CurrentUsername { get; }
    string? CurrentUserEmail { get; }
    event Action? OnAuthStateChanged;

    Task InitializeAsync();
    Task<AuthResponseDto> RegisterAsync(RegisterDto dto);
    Task<AuthResponseDto> LoginAsync(LoginDto dto);
    Task<AuthResponseDto> RequestPasswordResetAsync(ForgotPasswordDto dto);
    Task<AuthResponseDto> ResetPasswordAsync(ResetPasswordDto dto);
    Task<AuthResponseDto> ChangePasswordAsync(string currentPassword, string newPassword);
    Task<bool> HasUnsyncedChangesAsync();
    Task LogoutAsync();
}

public class LocalAuthService : IAuthService
{
    private readonly AppDatabase _database;
    private bool _tableCreated;

    private const string UserIdKey = "asclepius_user_id";
    private const string UsernameKey = "asclepius_username";
    private const string RoleKey = "asclepius_role";
    private const string EmailKey = "asclepius_user_email";

    public bool IsLoggedIn => CurrentUserId.HasValue;
    public Guid? CurrentUserId { get; private set; }
    public string? CurrentUsername { get; private set; }
    public string? CurrentUserEmail { get; private set; }

    public event Action? OnAuthStateChanged;

    public LocalAuthService(AppDatabase database)
    {
        _database = database;
    }

    private static string GetServerBaseUrl() =>
        DeviceInfo.Platform == DevicePlatform.Android
            ? "http://10.0.2.2:5123"
            : "https://localhost:7131";

    private async Task<SQLiteAsyncConnection> GetDbAsync()
    {
        var db = await _database.GetAsync();
        if (!_tableCreated)
        {
            await db.CreateTableAsync<LocalAccount>();
            _tableCreated = true;
        }
        return db;
    }

    private static async Task<bool> TrySyncAccountToServerAsync(string username, string email, string password)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            var res = await http.PostAsJsonAsync($"{GetServerBaseUrl()}/api/Auth/register", new
            {
                username,
                email,
                password,
                role = "user"
            });
            return res.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    public async Task InitializeAsync()
    {
        if (IsLoggedIn) return;
        var savedId = await SecureStorage.Default.GetAsync(UserIdKey);
        var savedName = await SecureStorage.Default.GetAsync(UsernameKey);
        var savedEmail = await SecureStorage.Default.GetAsync(EmailKey);

        if (Guid.TryParse(savedId, out var userId) && !string.IsNullOrEmpty(savedName))
        {
            if (string.IsNullOrEmpty(savedEmail))
            {
                var db = await GetDbAsync();
                var acc = await db.FindAsync<LocalAccount>(userId);
                savedEmail = acc?.Email;
                if (!string.IsNullOrEmpty(savedEmail))
                    await SecureStorage.Default.SetAsync(EmailKey, savedEmail);
            }

            CurrentUserId = userId;
            CurrentUsername = savedName;
            CurrentUserEmail = savedEmail;
            ActivityLogger.ActiveUserId = userId;
            OnAuthStateChanged?.Invoke();
        }
    }

    public async Task<AuthResponseDto> RegisterAsync(RegisterDto dto)
    {
        var db = await GetDbAsync();
        var accounts = await db.Table<LocalAccount>().ToListAsync();

        var cleanUsername = dto.Username.Trim();
        var cleanEmail = dto.Email.Trim();

        bool exists = accounts.Any(a =>
            a.Username.Equals(cleanUsername, StringComparison.OrdinalIgnoreCase) ||
            a.Email.Equals(cleanEmail, StringComparison.OrdinalIgnoreCase));

        if (exists)
            return new AuthResponseDto { IsSuccess = false, Message = "That username or email is already registered." };

        var (hash, salt) = PasswordHelper.HashPassword(dto.Password);

        var newAccount = new LocalAccount
        {
            Id = Guid.NewGuid(),
            Username = cleanUsername,
            Email = cleanEmail,
            PasswordHash = hash,
            Salt = salt,
            Role = "user",
            DisplayName = cleanUsername
        };

        await db.InsertAsync(newAccount);

        bool syncedToWeb = await TrySyncAccountToServerAsync(cleanUsername, cleanEmail, dto.Password);

        return new AuthResponseDto
        {
            IsSuccess = true,
            Message = syncedToWeb
                ? "Account created on your phone and synced to the Web Server!"
                : "Account created locally (offline). Log in while connected to sync with Web!"
        };
    }

    public async Task<AuthResponseDto> LoginAsync(LoginDto dto)
    {
        var db = await GetDbAsync();
        if (string.IsNullOrWhiteSpace(dto.UsernameOrEmail) || string.IsNullOrWhiteSpace(dto.Password))
            return new AuthResponseDto { IsSuccess = false, Message = "Both username/email and password are required." };
        var accounts = await db.Table<LocalAccount>().ToListAsync();

        var input = dto.UsernameOrEmail.Trim();
        var account = accounts.FirstOrDefault(a =>
            a.Username.Equals(input, StringComparison.OrdinalIgnoreCase) ||
            a.Email.Equals(input, StringComparison.OrdinalIgnoreCase));

        if (account == null)
        {
            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
                var serverRes = await http.PostAsJsonAsync($"{GetServerBaseUrl()}/api/Auth/login", new
                {
                    usernameOrEmail = input,
                    password = dto.Password
                });

                if (serverRes.IsSuccessStatusCode)
                {
                    var authData = await serverRes.Content.ReadFromJsonAsync<AuthResponseDto>();
                    if (authData != null && authData.IsSuccess)
                    {
                        var serverRole = authData.Role ?? "user";
                        if (serverRole.Equals("doctor", StringComparison.OrdinalIgnoreCase) ||
                            serverRole.Equals("caretaker", StringComparison.OrdinalIgnoreCase))
                        {
                            return new AuthResponseDto
                            {
                                IsSuccess = false,
                                Message = "Doctor and Caretaker accounts are web-only. Please sign in on the Web Portal."
                            };
                        }

                        var (hash, salt) = PasswordHelper.HashPassword(dto.Password);
                        account = new LocalAccount
                        {
                            Id = Guid.NewGuid(),
                            Username = authData.Username ?? input,
                            Email = authData.Email ?? input,
                            PasswordHash = hash,
                            Salt = salt,
                            Role = "user",
                            DisplayName = authData.Username ?? input
                        };
                        await db.InsertAsync(account);
                    }
                }
            }
            catch { }
        }

        if (account == null || !PasswordHelper.VerifyPassword(dto.Password, account.PasswordHash, account.Salt))
            return new AuthResponseDto { IsSuccess = false, Message = "Invalid username/email or password." };

        if (account.Role.Equals("doctor", StringComparison.OrdinalIgnoreCase) ||
            account.Role.Equals("caretaker", StringComparison.OrdinalIgnoreCase))
        {
            return new AuthResponseDto
            {
                IsSuccess = false,
                Message = "Doctor and Caretaker accounts are web-only. Please sign in on the Web Portal."
            };
        }

        _ = TrySyncAccountToServerAsync(account.Username, account.Email, dto.Password);

        await SecureStorage.Default.SetAsync(UserIdKey, account.Id.ToString());
        await SecureStorage.Default.SetAsync(UsernameKey, account.Username);
        await SecureStorage.Default.SetAsync(RoleKey, account.Role);
        await SecureStorage.Default.SetAsync(EmailKey, account.Email);

        CurrentUserId = account.Id;
        CurrentUsername = account.Username;
        CurrentUserEmail = account.Email;
        ActivityLogger.ActiveUserId = account.Id;

        await ActivityLogger.LogAsync(db, ActivityAction.Login, "LocalAccount", account.Id, $"User '{account.Username}' logged in.");
        OnAuthStateChanged?.Invoke();

        return new AuthResponseDto
        {
            IsSuccess = true,
            Username = account.Username,
            Email = account.Email,
            Role = account.Role,
            Message = "Login successful!"
        };
    }

    public async Task<AuthResponseDto> RequestPasswordResetAsync(ForgotPasswordDto dto)
    {
        var db = await GetDbAsync();
        var accounts = await db.Table<LocalAccount>().ToListAsync();

        var account = accounts.FirstOrDefault(a =>
            a.Email.Equals(dto.Email.Trim(), StringComparison.OrdinalIgnoreCase));

        if (account == null)
            return new AuthResponseDto { IsSuccess = false, Message = "No account found with that email address." };

        var code = RandomNumberGenerator.GetInt32(100000, 999999).ToString();
        account.ResetCode = code;
        account.ResetCodeExpiresAt = DateTime.UtcNow.AddMinutes(15);
        await db.UpdateAsync(account);

        return new AuthResponseDto
        {
            IsSuccess = true,
            Token = code,
            Message = $"Your demo reset code is: {code} (valid for 15 mins)."
        };
    }

    public async Task<AuthResponseDto> ResetPasswordAsync(ResetPasswordDto dto)
    {
        var db = await GetDbAsync();
        var accounts = await db.Table<LocalAccount>().ToListAsync();

        var account = accounts.FirstOrDefault(a =>
            a.Email.Equals(dto.Email.Trim(), StringComparison.OrdinalIgnoreCase));

        if (account == null ||
            string.IsNullOrEmpty(account.ResetCode) ||
            account.ResetCode != dto.Token.Trim() ||
            account.ResetCodeExpiresAt < DateTime.UtcNow)
        {
            return new AuthResponseDto { IsSuccess = false, Message = "Invalid or expired reset code." };
        }

        var (newHash, newSalt) = PasswordHelper.HashPassword(dto.NewPassword);
        account.PasswordHash = newHash;
        account.Salt = newSalt;
        account.ResetCode = null;
        account.ResetCodeExpiresAt = null;
        await db.UpdateAsync(account);

        ActivityLogger.ActiveUserId = account.Id;
        await ActivityLogger.LogAsync(db, ActivityAction.PasswordChanged, "LocalAccount", account.Id, "Password was updated.");

        return new AuthResponseDto { IsSuccess = true, Message = "Password reset successfully! You can now log in." };
    }

    public async Task<AuthResponseDto> ChangePasswordAsync(string currentPassword, string newPassword)
    {
        if (!CurrentUserId.HasValue)
            return new AuthResponseDto { IsSuccess = false, Message = "Not logged in." };

        var db = await GetDbAsync();
        var account = await db.FindAsync<LocalAccount>(CurrentUserId.Value);

        if (account == null || !PasswordHelper.VerifyPassword(currentPassword, account.PasswordHash, account.Salt))
            return new AuthResponseDto { IsSuccess = false, Message = "Current password is incorrect." };

        var (newHash, newSalt) = PasswordHelper.HashPassword(newPassword);
        account.PasswordHash = newHash;
        account.Salt = newSalt;
        await db.UpdateAsync(account);

        ActivityLogger.ActiveUserId = account.Id;
        await ActivityLogger.LogAsync(db, ActivityAction.PasswordChanged, "LocalAccount", account.Id, "Password was updated.");

        return new AuthResponseDto { IsSuccess = true, Message = "Password updated!" };
    }

    public async Task<bool> HasUnsyncedChangesAsync()
    {
        var db = await GetDbAsync();
        var uid = CurrentUserId;
        if (!uid.HasValue) return false;

        var dirtyMeds = (await db.Table<Medicine>().Where(m => m.IsDirty).ToListAsync())
            .Count(m => m.OwnerUserId == uid.Value);
        var dirtyLogs = (await db.Table<DoseLog>().Where(l => l.IsDirty).ToListAsync())
            .Count(l => l.OwnerUserId == uid.Value);

        return (dirtyMeds + dirtyLogs) > 0;
    }

    public async Task LogoutAsync()
    {
        if (CurrentUserId.HasValue)
        {
            var db = await GetDbAsync();
            ActivityLogger.ActiveUserId = CurrentUserId;
            await ActivityLogger.LogAsync(db, ActivityAction.Logout, "LocalAccount", CurrentUserId, $"User '{CurrentUsername}' logged out.");
        }

        ActivityLogger.ActiveUserId = null;

        SecureStorage.Default.Remove(UserIdKey);
        SecureStorage.Default.Remove(UsernameKey);
        SecureStorage.Default.Remove(RoleKey);
        SecureStorage.Default.Remove(EmailKey);
        SecureStorage.Default.Remove(UserIdKey);
        SecureStorage.Default.Remove(UsernameKey);
        SecureStorage.Default.Remove(RoleKey);
        SecureStorage.Default.Remove(EmailKey);
        SecureStorage.Default.RemoveAll();

        CurrentUserId = null;
        CurrentUsername = null;
        CurrentUserEmail = null;
        OnAuthStateChanged?.Invoke();
    }
}
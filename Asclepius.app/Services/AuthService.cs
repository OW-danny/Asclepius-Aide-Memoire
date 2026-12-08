using System.Security.Cryptography;
using Microsoft.Maui.Storage;
using MedReminder.Data;      // <-- Matches your AppDatabase.cs namespace!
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
    public string? CurrentUserEmail { get; private set; }
    public bool IsLoggedIn => CurrentUserId.HasValue;
    public Guid? CurrentUserId { get; private set; }
    public string? CurrentUsername { get; private set; }

    public event Action? OnAuthStateChanged;

    public LocalAuthService(AppDatabase database)
    {
        _database = database;
    }

    // Automatically creates LocalAccount table without touching teammate's AppDatabase.cs!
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

    public async Task InitializeAsync()
    {
        var savedId = await SecureStorage.Default.GetAsync(UserIdKey);
        var savedName = await SecureStorage.Default.GetAsync(UsernameKey);
        CurrentUserEmail = await SecureStorage.Default.GetAsync(EmailKey);

        if (Guid.TryParse(savedId, out var userId) && !string.IsNullOrEmpty(savedName))
        {
            CurrentUserId = userId;
            CurrentUsername = savedName;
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

        return new AuthResponseDto { IsSuccess = true, Message = "Account created successfully! You can now log in." };
    }

    public async Task<AuthResponseDto> LoginAsync(LoginDto dto)
    {
        var db = await GetDbAsync();
        var accounts = await db.Table<LocalAccount>().ToListAsync();

        var input = dto.UsernameOrEmail.Trim();
        var account = accounts.FirstOrDefault(a =>
            a.Username.Equals(input, StringComparison.OrdinalIgnoreCase) ||
            a.Email.Equals(input, StringComparison.OrdinalIgnoreCase));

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

        await SecureStorage.Default.SetAsync(UserIdKey, account.Id.ToString());
        await SecureStorage.Default.SetAsync(UsernameKey, account.Username);
        await SecureStorage.Default.SetAsync(RoleKey, account.Role);
        await SecureStorage.Default.SetAsync(EmailKey, account.Email);
        CurrentUserEmail = account.Email;

        CurrentUserId = account.Id;
        CurrentUsername = account.Username;
        await ActivityLogger.LogAsync(db, ActivityAction.Login, "LocalAccount", account.Id, $"User '{account.Username}' logged in.");
        OnAuthStateChanged?.Invoke();

        return new AuthResponseDto
        {
            IsSuccess = true,
            Username = account.Username,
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

        return new AuthResponseDto { IsSuccess = true, Message = "Password updated!" };
    }

    public async Task<bool> HasUnsyncedChangesAsync()
    {
        var db = await GetDbAsync();
        var dirtyMeds = await db.Table<Medicine>().Where(m => m.IsDirty).CountAsync();
        var dirtyLogs = await db.Table<DoseLog>().Where(l => l.IsDirty).CountAsync();
        return (dirtyMeds + dirtyLogs) > 0;
    }

    public async Task LogoutAsync()
    {
        if (CurrentUserId.HasValue)
        {
            var db = await GetDbAsync();
            await ActivityLogger.LogAsync(db, ActivityAction.Logout, "LocalAccount", CurrentUserId, $"User '{CurrentUsername}' logged out.");
        }
        SecureStorage.Default.Remove(UserIdKey);
        SecureStorage.Default.Remove(UsernameKey);
        SecureStorage.Default.Remove(RoleKey);

        CurrentUserId = null;
        CurrentUsername = null;
        OnAuthStateChanged?.Invoke();

        await Task.CompletedTask;
    }
}
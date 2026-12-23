using System.ComponentModel.DataAnnotations;
using MedReminder.Data;

namespace Asclepius.App.Services;

public class UserProfileAndSettings
{
    public string Username { get; set; } = "";
    public string Email { get; set; } = "";
    public string Role { get; set; } = "user";
    public string DisplayName { get; set; } = "";
    public bool NotificationsEnabled { get; set; } = true;
    public string ReminderSound { get; set; } = "Default";
    public bool Use24HourFormat { get; set; } = true;
    public string DateFormat { get; set; } = "dd/MM/yyyy";
}

public class UserSettingsService
{
    private readonly AppDatabase _database;
    private readonly IAuthService _auth;
    private readonly NotificationService _notifications;

    public UserSettings Current { get; private set; } = new();
    public event Action? OnSettingsChanged;

    public UserSettingsService(AppDatabase database, IAuthService auth, NotificationService notifications)
    {
        _database = database;
        _auth = auth;
        _notifications = notifications;
    }

    public async Task<UserProfileAndSettings> LoadAsync()

    {
        var db = await _database.GetAsync();
        Current = (await db.FindAsync<UserSettings>(1)) ?? new UserSettings { Id = 1 };

        LocalAccount? account = _auth.CurrentUserId.HasValue
            ? await db.FindAsync<LocalAccount>(_auth.CurrentUserId.Value)
            : null;

        var display = !string.IsNullOrWhiteSpace(account?.DisplayName)
    ? account.DisplayName
    : (account?.Username ?? _auth.CurrentUsername ?? "Guest");

        ActiveDisplayName = display;

        return new UserProfileAndSettings
        {
            Username = account?.Username ?? _auth.CurrentUsername ?? "",
            Email = account?.Email ?? "",
            Role = account?.Role ?? "user",
            DisplayName = display,
            NotificationsEnabled = Current.NotificationsEnabled,
            ReminderSound = string.IsNullOrWhiteSpace(Current.ReminderSound) ? "Default" : Current.ReminderSound,
            Use24HourFormat = Current.Use24HourFormat,
            DateFormat = string.IsNullOrWhiteSpace(Current.DateFormat) ? "dd/MM/yyyy" : Current.DateFormat
        };
    }
    public string ActiveDisplayName { get; private set; } = "";

    public async Task<(bool Ok, string Message)> SaveProfileAndPreferencesAsync(UserProfileAndSettings model)
    {
        if (string.IsNullOrWhiteSpace(model.DisplayName))
            return (false, "Display name cannot be empty.");

        var db = await _database.GetAsync();

        // Update LocalAccount Email & DisplayName if logged in
        if (_auth.CurrentUserId.HasValue)
        {
            if (string.IsNullOrWhiteSpace(model.Email) || !new EmailAddressAttribute().IsValid(model.Email.Trim()))
                return (false, "Please enter a valid email address.");

            var cleanEmail = model.Email.Trim();
            var allAccounts = await db.Table<LocalAccount>().ToListAsync();
            bool emailTaken = allAccounts.Any(a =>
                a.Id != _auth.CurrentUserId.Value &&
                a.Email.Equals(cleanEmail, StringComparison.OrdinalIgnoreCase));

            if (emailTaken)
                return (false, "That email is already used by another account.");

            var account = allAccounts.FirstOrDefault(a => a.Id == _auth.CurrentUserId.Value);
            if (account != null)
            {
                account.DisplayName = model.DisplayName.Trim();
                account.Email = cleanEmail;
                await db.UpdateAsync(account);
            }
        }

        // Save UserSettings (Id = 1)
        Current = new UserSettings
        {
            Id = 1,
            DisplayName = model.DisplayName.Trim(),
            NotificationsEnabled = model.NotificationsEnabled,
            ReminderSound = model.ReminderSound,
            Use24HourFormat = model.Use24HourFormat,
            DateFormat = model.DateFormat
        };
        await db.InsertOrReplaceAsync(Current);

        // Apply notification toggle immediately
        await _notifications.RefreshUpcomingAlarmsAsync();
        ActiveDisplayName = model.DisplayName.Trim();

        OnSettingsChanged?.Invoke();
        return (true, "Your profile and preferences have been saved!");
    }

    // Helpful formatters you can reuse on History & Reminders pages!
    public string FormatDate(DateTime localDate) => localDate.ToString(Current.DateFormat);
    public string FormatTime(DateTime localTime) =>
        localTime.ToString(Current.Use24HourFormat ? "HH:mm" : "hh:mm tt");
}
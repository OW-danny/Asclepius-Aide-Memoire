namespace Asclepius.App.Services;

public enum ToastType { Success, Warning, Error, Info }

public class UiFeedbackService
{
    // --- TOAST STATE ---
    public bool IsToastVisible { get; private set; }
    public string ToastTitle { get; private set; } = "";
    public string ToastMessage { get; private set; } = "";
    public ToastType CurrentToastType { get; private set; } = ToastType.Success;
    public int ToastSeconds { get; private set; } = 5;
    public int ToastVersion { get; private set; }

    private CancellationTokenSource? _toastCts;

    // --- DELETE CONFIRMATION MODAL STATE ---
    public bool IsConfirmVisible { get; private set; }
    public string ConfirmTitle { get; private set; } = "";
    public string ConfirmMessage { get; private set; } = "";
    public string ConfirmButtonText { get; private set; } = "Yes, Delete";

    private TaskCompletionSource<bool>? _confirmTcs;

    public event Action? OnChange;

    // Friendly Toast Helpers
    public void Success(string message, string? title = null, int seconds = 5) =>
        ShowToast(message, ToastType.Success, title ?? "Done", seconds);

    public void Warning(string message, string? title = null, int seconds = 8) =>
        ShowToast(message, ToastType.Warning, title ?? "Heads Up", seconds);

    public void Error(string message, string? title = null, int seconds = 7) =>
        ShowToast(message, ToastType.Error, title ?? "Something Went Wrong", seconds);

    public void Info(string message, string? title = null, int seconds = 5) =>
        ShowToast(message, ToastType.Info, title ?? "Update", seconds);

    public void ShowToast(string message, ToastType type = ToastType.Success, string? title = null, int seconds = 5)
    {
        _toastCts?.Cancel();
        _toastCts?.Dispose();
        _toastCts = new CancellationTokenSource();
        var token = _toastCts.Token;

        ToastTitle = title ?? type.ToString();
        ToastMessage = message;
        CurrentToastType = type;
        ToastSeconds = Math.Max(2, seconds);
        ToastVersion++;
        IsToastVisible = true;

        OnChange?.Invoke();
        _ = AutoDismissAsync(ToastSeconds, token);
    }

    public void DismissToast()
    {
        _toastCts?.Cancel();
        IsToastVisible = false;
        OnChange?.Invoke();
    }

    private async Task AutoDismissAsync(int seconds, CancellationToken token)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(seconds), token);
            IsToastVisible = false;
            OnChange?.Invoke();
        }
        catch (TaskCanceledException) { }
    }

    // Global Delete Warning Dialog (awaits until user taps Cancel or Confirm!)
    public Task<bool> ConfirmDeleteAsync(string title, string message, string confirmButtonText = "Yes, Delete")
    {
        _confirmTcs?.TrySetResult(false);
        _confirmTcs = new TaskCompletionSource<bool>();

        ConfirmTitle = title;
        ConfirmMessage = message;
        ConfirmButtonText = confirmButtonText;
        IsConfirmVisible = true;

        OnChange?.Invoke();
        return _confirmTcs.Task;
    }

    public void ResolveConfirm(bool confirmed)
    {
        IsConfirmVisible = false;
        var tcs = _confirmTcs;
        _confirmTcs = null;
        OnChange?.Invoke();
        tcs?.TrySetResult(confirmed);
    }
}
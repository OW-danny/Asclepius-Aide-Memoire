using Microsoft.Extensions.Logging;
using Plugin.LocalNotification;

namespace Asclepius.app
{
    public static class MauiProgram
    {
        public static MauiApp CreateMauiApp()
        {
            var builder = MauiApp.CreateBuilder();
            builder
                .UseMauiApp<App>()
                .UseLocalNotification()
                .ConfigureFonts(fonts =>
                {
                    fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
                });

            builder.Services.AddMauiBlazorWebView();
            builder.Services.AddSingleton<MedReminder.Data.AppDatabase>();
            builder.Services.AddSingleton<Asclepius.App.Services.IAuthService, Asclepius.App.Services.LocalAuthService>();
            builder.Services.AddSingleton<Asclepius.App.Services.NotificationService>();
            builder.Services.AddSingleton<Asclepius.App.Services.StockIntakeService>();
            builder.Services.AddSingleton<Asclepius.App.Services.DoseSchedulerService>();
            builder.Services.AddSingleton<Asclepius.App.Services.DoseService>();
            builder.Services.AddSingleton<Asclepius.App.Services.DoseSchedulerService>();
            builder.Services.AddSingleton<Asclepius.App.Services.DoseService>();
            builder.Services.AddSingleton<Asclepius.App.Services.SeedData>();
            builder.Services.AddSingleton<Asclepius.App.Services.UiFeedbackService>();
            builder.Services.AddSingleton<Asclepius.App.Services.UserSettingsService>();




#if DEBUG
            builder.Services.AddBlazorWebViewDeveloperTools();
    		builder.Logging.AddDebug();
#endif

            return builder.Build();
        }
    }
}

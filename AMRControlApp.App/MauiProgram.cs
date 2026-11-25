using KionController.App.ViewModels;
using KionController.App.Views;
using KionController.Core.Connections;
using KionController.Core.Services;
using Microsoft.Extensions.Logging;

namespace KionController.App;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder
            .UseMauiApp<App>()
            .ConfigureFonts(fonts =>
            {
                fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
                fonts.AddFont("OpenSans-Semibold.ttf", "OpenSansSemibold");
            });

        builder.Services.AddSingleton<IControllerConnectionFactory, ControllerConnectionFactory>();
        builder.Services.AddSingleton<ControllerService>();
        builder.Services.AddSingleton(_ => new KnownAgvStore(Path.Combine(FileSystem.AppDataDirectory, "known_agvs.json")));

        builder.Services.AddTransient<ConnectionViewModel>();
        builder.Services.AddTransient<ControllerViewModel>();
        builder.Services.AddTransient<ConnectionPage>();
        builder.Services.AddTransient<ControllerPage>();

#if DEBUG
        builder.Logging.AddDebug();
#endif

        return builder.Build();
    }
}

using Microsoft.Extensions.DependencyInjection;
using KionController.Core.Services;

namespace KionController.App;

public partial class App : Application
{
	private readonly ControllerService _service;

	public App(ControllerService service)
	{
		InitializeComponent();
		_service = service;
	}

	protected override Window CreateWindow(IActivationState? activationState)
	{
		var window = new Window(new AppShell());
		window.Deactivated += (_, _) => _service.SetMove(0, 0);
		window.Stopped += (_, _) => _service.SetMove(0, 0);
#if WINDOWS
		window.Width = 412;
		window.Height = 915;
		window.MinimumWidth = 360;
		window.MinimumHeight = 640;
#endif
		return window;
	}
}
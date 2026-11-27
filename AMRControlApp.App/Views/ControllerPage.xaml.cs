using KionController.App.Controls;
using KionController.App.ViewModels;

namespace KionController.App.Views;

public partial class ControllerPage : ContentPage
{
    private readonly ControllerViewModel _vm;

    public ControllerPage(ControllerViewModel vm)
    {
        InitializeComponent();
        BindingContext = _vm = vm;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        DeviceDisplay.Current.KeepScreenOn = true;
        if (Window is { } window) window.Deactivated += OnWindowDeactivated;
        await _vm.OnPageAppearingAsync();
    }

    protected override async void OnDisappearing()
    {
        if (Window is { } window) window.Deactivated -= OnWindowDeactivated;
        Joystick.Release();
        OpcUaJoystick.Release();
        base.OnDisappearing();
        DeviceDisplay.Current.KeepScreenOn = false;
        await _vm.OnPageLeavingAsync();
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        Joystick.Release();
        OpcUaJoystick.Release();
    }

    private void OnJoystickAreaSizeChanged(object? sender, EventArgs e)
    {
        if (JoystickArea.Width > 0)
            JoystickArea.HeightRequest = Math.Clamp(JoystickArea.Width, 200, 420);
    }

    private async void OnJoystickMoved(object? sender, JoystickMovedEventArgs e) =>
        await _vm.OnJoystickAsync(e.X, e.Y, e.Interacting, e.Started);
}

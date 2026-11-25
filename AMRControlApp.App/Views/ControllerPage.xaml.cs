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

    protected override void OnAppearing()
    {
        base.OnAppearing();
        DeviceDisplay.Current.KeepScreenOn = true;
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        DeviceDisplay.Current.KeepScreenOn = false;
        _vm.OnPageLeaving();
    }

    private void OnJoystickMoved(object? sender, JoystickMovedEventArgs e) => _vm.OnJoystick(e.X, e.Y);
}

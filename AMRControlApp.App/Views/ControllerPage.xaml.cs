using KionController.App.Controls;
using KionController.App.ViewModels;

namespace KionController.App.Views;

public partial class ControllerPage : ContentPage
{
    private readonly ControllerViewModel _vm;
    private readonly List<Task> _pendingStops = [];
    private bool _leaving;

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
        _leaving = true;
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

    private async void OnMenuClicked(object? sender, EventArgs e)
    {
        if (_leaving) return;
        if (NavigationMenu.IsVisible)
        {
            NavigationMenu.IsVisible = false;
            Joystick.IsEnabled = JoystickScreen.IsVisible;
            OpcUaJoystick.IsEnabled = JoystickScreen.IsVisible;
            return;
        }

        MenuButton.IsEnabled = false;
        try
        {
            Joystick.IsEnabled = false;
            OpcUaJoystick.IsEnabled = false;
            Joystick.Release();
            OpcUaJoystick.Release();
            await Task.WhenAll(_pendingStops);
            _pendingStops.Clear();
            if (!_leaving) NavigationMenu.IsVisible = true;
        }
        finally { MenuButton.IsEnabled = true; }
    }

    private void OnMenuItemClicked(object? sender, EventArgs e)
    {
        if (_leaving || sender is not Button { CommandParameter: string choice }) return;
        JoystickScreen.IsVisible = choice == "0";
        FactsheetScreen.IsVisible = choice == "1";
        StatusScreen.IsVisible = choice == "2";
        ScreenTitle.Text = choice switch { "1" => "AMR FACTSHEET", "2" => "AMR STATUS", _ => "CONTROLLER" };
        NavigationMenu.IsVisible = false;
        Joystick.IsEnabled = JoystickScreen.IsVisible;
        OpcUaJoystick.IsEnabled = JoystickScreen.IsVisible;
    }

    private async void OnJoystickMoved(object? sender, JoystickMovedEventArgs e)
    {
        var update = _vm.OnJoystickAsync(e.X, e.Y, e.Interacting, e.Started);
        if (!e.Interacting)
        {
            _pendingStops.RemoveAll(task => task.IsCompleted);
            _pendingStops.Add(update);
        }
        await update;
    }
}

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KionController.Core.Protocol;
using KionController.Core.Services;

namespace KionController.App.ViewModels;

public partial class ControllerViewModel : ObservableObject
{
    private readonly ControllerService _service;
    private double _x, _y;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanControl), nameof(LinkText))]
    private LinkState _linkState;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanControl))]
    private bool _eStopActive;

    [ObservableProperty] private bool _fault;
    [ObservableProperty] private bool _ready;
    [ObservableProperty] private double _speedLimit = Preferences.Default.Get("speed_limit", 100.0);
    public IReadOnlyList<double> SpeedLimitOptions { get; } = [10, 20, 30, 40, 50, 60, 70, 80, 90, 100];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SpeedText))] private short _actualSpeed;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SpeedText))] private short _actualRotation;

    public bool CanControl => LinkState == LinkState.Connected && !EStopActive;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(BatteryProgress), nameof(BatteryText), nameof(BatteryLow))]
    private double _batteryPercent;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(BatteryText), nameof(BatteryLow))] private bool _hasTelemetry;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PlateText))] private string _plate = string.Empty;
    public string PlateText => string.IsNullOrEmpty(Plate) ? "--" : Plate;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasErrors))] private string _errorsText = string.Empty;

    public double BatteryProgress => BatteryPercent / 100.0;
    public string BatteryText => HasTelemetry ? $"{BatteryPercent:0}%" : "--";
    public bool BatteryLow => HasTelemetry && BatteryPercent < 20;
    public bool HasErrors => !string.IsNullOrEmpty(ErrorsText);
    public string SpeedText => $"{ActualSpeed / 10.0:0}% | rot {ActualRotation / 10.0:0}%";

    public string LinkText => LinkState switch
    {
        LinkState.Connected => "Connected",
        LinkState.Connecting => "Connecting...",
        LinkState.Lost => "Link lost - AGV stopped",
        _ => "No connection"
    };

    public ControllerViewModel(ControllerService service)
    {
        _service = service;
        LinkState = service.State;
        _service.StateChanged += OnStateChanged;
        _service.StatusReceived += OnStatus;
        _service.TelemetryReceived += OnTelemetry;
        _service.IdentityReceived += OnIdentity;
        if (service.LastIdentity is { } id) Plate = id.Plate;
        if (service.LastTelemetry is { } t) ApplyTelemetry(t);
    }

    private void OnIdentity(AgvIdentity id) => MainThread.BeginInvokeOnMainThread(() => Plate = id.Plate);

    private void OnTelemetry(AgvTelemetry t) => MainThread.BeginInvokeOnMainThread(() => ApplyTelemetry(t));

    private void ApplyTelemetry(AgvTelemetry t)
    {
        HasTelemetry = true;
        BatteryPercent = t.BatteryPercent;
        ErrorsText = string.Join(", ", t.ActiveErrorTexts());
    }

    private void OnStateChanged(LinkState s) =>
        MainThread.BeginInvokeOnMainThread(() =>
        {
            LinkState = s;
            if (s != LinkState.Connected) ResetJoystick();
        });

    private void OnStatus(AgvFrame f) =>
        MainThread.BeginInvokeOnMainThread(() =>
        {
            var flags = (StatusFlags)f.Flags;
            EStopActive = flags.HasFlag(StatusFlags.EStopActive);
            Fault = flags.HasFlag(StatusFlags.Fault);
            Ready = flags.HasFlag(StatusFlags.Ready);
            ActualSpeed = f.A;
            ActualRotation = f.B;
        });

    partial void OnSpeedLimitChanged(double value)
    {
        Preferences.Default.Set("speed_limit", value);
        Push();
    }

    /// <summary>x = steering/rotation, y = forward/backward, both in -1..1.</summary>
    public void OnJoystick(double x, double y)
    {
        _x = x; _y = y;
        Push();
    }

    private void ResetJoystick() { _x = 0; _y = 0; _service.SetMove(0, 0); }

    private void Push()
    {
        if (!CanControl) { _service.SetMove(0, 0); return; }
        var k = SpeedLimit / 100.0 * 1000.0;
        _service.SetMove((short)(JoystickMath.Shape(_y) * k), (short)(JoystickMath.Shape(_x) * k));
    }

    [RelayCommand]
    private Task EStopAsync()
    {
        try { HapticFeedback.Default.Perform(HapticFeedbackType.LongPress); } catch { }
        return _service.EmergencyStopAsync();
    }
    [RelayCommand] private void Reset() => _service.RequestReset();

    [RelayCommand]
    private async Task DisconnectAsync()
    {
        await _service.DisconnectAsync();
        await Shell.Current.GoToAsync("..");
    }

    public void OnPageLeaving()
    {
        _service.StateChanged -= OnStateChanged;
        _service.StatusReceived -= OnStatus;
        _service.TelemetryReceived -= OnTelemetry;
        _service.IdentityReceived -= OnIdentity;
        _ = _service.DisconnectAsync();
    }
}

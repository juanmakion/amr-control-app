using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KionController.Core.Connections;
using KionController.Core.Services;

namespace KionController.App.ViewModels;

public partial class ControllerViewModel : ObservableObject
{
    private readonly ControllerService _service;
    private double _x, _y;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanControl), nameof(LinkText), nameof(LinearVelocityText), nameof(LifterHeightText), nameof(PlcConnectedText), nameof(RemoteStatusText), nameof(CanRequestControl), nameof(CanReleaseControl))]
    private LinkState _linkState;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanControl))]
    private bool _eStopActive;

    [ObservableProperty] private bool _fault;
    [ObservableProperty] private bool _ready;
    [ObservableProperty] private double _speedLimit = Preferences.Default.Get("speed_limit", 100.0);
    public IReadOnlyList<double> SpeedLimitOptions { get; } = [10, 20, 30, 40, 50, 60, 70, 80, 90, 100];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SpeedText))] private short _actualSpeed;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SpeedText))] private short _actualRotation;

    public bool IsOpcUa => _service.ConnectionType == ControllerConnectionType.OpcUa;
    public bool CanSendCommands => !IsOpcUa;
    public string ProtocolText => IsOpcUa ? "OPC UA (ownership only)" : "TCP";
    public bool CanControl => _service.SupportsDriveCommands && LinkState == LinkState.Connected && !EStopActive;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RemoteStatusText), nameof(CanRequestControl))]
    private ControllerRemoteControlState? _remoteStatus;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanRequestControl), nameof(CanReleaseControl))]
    private bool _ownershipBusy;
    public bool CanRequestControl => IsOpcUa && LinkState == LinkState.Connected && !OwnershipBusy && RemoteStatus?.ACACommunicationOk == true;
    public bool CanReleaseControl => IsOpcUa && LinkState == LinkState.Connected && !OwnershipBusy;
    public string RemoteStatusText => RemoteStatus is not { } status ? "PLC ownership status unavailable" :
        $"PLC ownership status{StaleSuffix}\nControlOwner: {status.ControlOwner}\nACAControlAccepted: {YesNo(status.ACAControlAccepted)}\nACAControlActive: {YesNo(status.ACAControlActive)}\nACACommunicationOk: {YesNo(status.ACACommunicationOk)}\nRemoteDriveEnabled: {YesNo(status.RemoteDriveEnabled)}\nSafetyOk: {YesNo(status.SafetyOk)}\nOperatingMode: {status.OperatingMode}\nRemoteFault: {YesNo(status.RemoteFault)}";
    private static string YesNo(bool value) => value ? "Yes" : "No";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(LinearVelocityText))] private float? _actualLinearVelocity;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(LifterHeightText))] private float? _lifterActualHeightMm;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PlcConnectedText))] private bool? _plcConnected;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasConnectionError))] private string? _connectionErrorText;
    private string StaleSuffix => IsOpcUa && LinkState != LinkState.Connected ? " (stale)" : string.Empty;
    public string LinearVelocityText => ActualLinearVelocity is { } value ? $"{value:0.###}{StaleSuffix}" : "--";
    public string LifterHeightText => LifterActualHeightMm is { } value ? $"{value:0.###} mm{StaleSuffix}" : "--";
    public string PlcConnectedText => PlcConnected is { } value ? (value ? "Yes" : "No") + StaleSuffix : "--";
    public bool HasConnectionError => !string.IsNullOrEmpty(ConnectionErrorText);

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
        LinkState.Reconnecting => "OPC UA reconnecting... (stale data)",
        LinkState.Faulted => "Faulted",
        LinkState.Lost => IsOpcUa ? "Link lost (read-only)" : "Link lost - AGV stopped",
        LinkState.Disconnected when IsOpcUa => "Disconnected",
        _ => "No connection"
    };

    public ControllerViewModel(ControllerService service)
    {
        _service = service;
        LinkState = service.State;
        _service.StateChanged += OnStateChanged;
        _service.ControllerTelemetryReceived += OnTelemetry;
        _service.ControllerIdentityReceived += OnIdentity;
        _service.ConnectionError += OnConnectionError;
        if (service.LastControllerIdentity is { } id) Plate = id.Plate;
        if (service.LastControllerTelemetry is { } t) ApplyTelemetry(t);
    }

    private void OnIdentity(ControllerIdentity id) => MainThread.BeginInvokeOnMainThread(() => Plate = id.Plate);

    private void OnTelemetry(ControllerTelemetry t) => MainThread.BeginInvokeOnMainThread(() => ApplyTelemetry(t));

    private void OnConnectionError(Exception error) => MainThread.BeginInvokeOnMainThread(() => ConnectionErrorText = error.Message);

    private void ApplyTelemetry(ControllerTelemetry t)
    {
        if (t.ActualLinearVelocity is { } velocity) ActualLinearVelocity = velocity;
        if (t.LifterActualHeightMm is { } height) LifterActualHeightMm = height;
        if (t.PlcConnected is { } connected) PlcConnected = connected;
        if (t.RemoteControl is { } remote) RemoteStatus = remote;
        if (t.BatteryPercent is { } battery && t.Errors is not null)
        {
            HasTelemetry = true;
            BatteryPercent = battery;
            ErrorsText = string.Join(", ", t.ActiveErrorTexts());
        }
        if (t.Status is { } status)
        {
            EStopActive = status.Flags.HasFlag(ControllerStatusFlags.EStopActive);
            Fault = status.Flags.HasFlag(ControllerStatusFlags.Fault);
            Ready = status.Flags.HasFlag(ControllerStatusFlags.Ready);
            ActualSpeed = status.ActualSpeed;
            ActualRotation = status.ActualRotation;
        }
    }

    private void OnStateChanged(LinkState s) =>
        MainThread.BeginInvokeOnMainThread(() =>
        {
            LinkState = s;
            if (IsOpcUa && s == LinkState.Connected)
            {
                RemoteStatus = _service.GetRemoteControlStatus();
                ConnectionErrorText = null;
            }
            if (s != LinkState.Connected) ResetJoystick();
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
    private Task RequestControlAsync() => ChangeOwnershipAsync(true);

    [RelayCommand]
    private Task ReleaseControlAsync() => ChangeOwnershipAsync(false);

    private async Task ChangeOwnershipAsync(bool request)
    {
        OwnershipBusy = true;
        ConnectionErrorText = null;
        try
        {
            if (request) await _service.RequestControlAsync();
            else await _service.ReleaseControlAsync();
        }
        catch (Exception ex)
        {
            ConnectionErrorText = $"Ownership command failed: {ex.Message}";
        }
        finally { OwnershipBusy = false; }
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
        _service.ControllerTelemetryReceived -= OnTelemetry;
        _service.ControllerIdentityReceived -= OnIdentity;
        _service.ConnectionError -= OnConnectionError;
        _ = _service.DisconnectAsync();
    }
}

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KionController.Core.Connections;
using KionController.Core.Services;

namespace KionController.App.ViewModels;

public partial class ControllerViewModel : ObservableObject
{
    private readonly ControllerService _service;
    private double _x, _y;
    private bool _joystickInteracting;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanControl), nameof(CanUseDiagnosticJoystick), nameof(LinkText), nameof(LinearVelocityText), nameof(LifterHeightText), nameof(PlcConnectedText), nameof(RemoteStatusText), nameof(RemoteLinearSpeedText), nameof(RemoteAngularSpeedText), nameof(KinematicLimitsText), nameof(CommandFreshText), nameof(CanRequestControl), nameof(CanReleaseControl), nameof(SimulationCommandMode), nameof(IsReadOnlyOpcUa), nameof(ProtocolText))]
    private LinkState _linkState;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanControl))]
    private bool _eStopActive;

    [ObservableProperty] private bool _fault;
    [ObservableProperty] private bool _ready;
    [ObservableProperty] private double _speedLimit = ClampSpeedLimit(Preferences.Default.Get("speed_limit", 100.0));
    public IReadOnlyList<double> SpeedLimitOptions { get; } = [0, 10, 20, 30, 40, 50, 60, 70, 80, 90, 100];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SpeedText))] private short _actualSpeed;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SpeedText))] private short _actualRotation;

    public bool IsOpcUa => _service.ConnectionType == ControllerConnectionType.OpcUa;
    public bool SimulationCommandMode => _service.SimulationCommandMode;
    public bool IsReadOnlyOpcUa => IsOpcUa && !SimulationCommandMode;
    public bool CanSendCommands => !IsOpcUa;
    public string ProtocolText => IsOpcUa ? (SimulationCommandMode ? "OPC UA (PLCSIM commands)" : "OPC UA (ownership and read-only motion diagnostics)") : "TCP";
    public bool CanControl => _service.SupportsDriveCommands && LinkState == LinkState.Connected && !EStopActive;
    public bool CanUseDiagnosticJoystick => IsOpcUa && LinkState == LinkState.Connected &&
        (!SimulationCommandMode || (RemoteStatus?.RemoteDriveEnabled == true && KinematicLimits?.MaxLinearSpeed is >= 0 && KinematicLimits?.MaxAngularSpeed is >= 0));
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RemoteStatusText), nameof(CanRequestControl), nameof(CanUseDiagnosticJoystick))]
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
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RemoteLinearSpeedText))] private short? _remoteLinearSpeed;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RemoteAngularSpeedText))] private short? _remoteAngularSpeed;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CommandFreshText))] private bool? _acaCommandFresh;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(KinematicLimitsText), nameof(CanUseDiagnosticJoystick))] private ControllerKinematicLimits? _kinematicLimits;
    [ObservableProperty] private double _joystickLinearPercent;
    [ObservableProperty] private double _joystickAngularPercent;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RequestedLinearSpeedText))] private short? _requestedLinearSpeed = 0;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RequestedAngularSpeedText))] private short? _requestedAngularSpeed = 0;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasConnectionError))] private string? _connectionErrorText;
    private string StaleSuffix => IsOpcUa && LinkState != LinkState.Connected ? " (stale)" : string.Empty;
    public string LinearVelocityText => ActualLinearVelocity is { } value ? $"{value:0.###}{StaleSuffix}" : "--";
    public string LifterHeightText => LifterActualHeightMm is { } value ? $"{value:0.###} mm{StaleSuffix}" : "--";
    public string PlcConnectedText => PlcConnected is { } value ? (value ? "Yes" : "No") + StaleSuffix : "--";
    public string RemoteLinearSpeedText => RemoteLinearSpeed is { } value ? $"{value} mm/s{StaleSuffix}" : "--";
    public string RemoteAngularSpeedText => RemoteAngularSpeed is { } value ? $"{value} mrad/s{StaleSuffix}" : "--";
    public string CommandFreshText => AcaCommandFresh is { } value ? YesNo(value) + StaleSuffix : "--";
    public string SimulationSequenceText => _service.SimulationCommittedSequence?.ToString() ?? "--";
    public string SimulationDeadmanText => YesNo(_service.SimulationDeadman);
    public string RequestedLinearSpeedText => RequestedLinearSpeed is { } value ? $"{value} mm/s" : "Unavailable (PLC limit missing or invalid)";
    public string RequestedAngularSpeedText => RequestedAngularSpeed is { } value ? $"{value} mrad/s" : "Unavailable (PLC limit missing or invalid)";
    public string KinematicLimitsText => KinematicLimits is not { } limits ? "Unavailable" :
        $"Max linear speed: {FormatLimit(limits.MaxLinearSpeed, "mm/s")}\n" +
        $"Max angular speed: {FormatLimit(limits.MaxAngularSpeed, "mrad/s")}\n" +
        $"Max linear acceleration: {FormatLimit(limits.MaxLinearAcceleration, "mm/s²")}\n" +
        $"Max linear deceleration: {FormatLimit(limits.MaxLinearDeceleration, "mm/s²")}\n" +
        $"Max angular acceleration: {FormatLimit(limits.MaxAngularAcceleration, "mrad/s²")}\n" +
        $"Max angular deceleration: {FormatLimit(limits.MaxAngularDeceleration, "mrad/s²")}";
    private string FormatLimit(short? value, string unit) => value is { } number ? $"{number} {unit}{StaleSuffix}" : "--";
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
        _service.SimulationDiagnosticsChanged += OnSimulationDiagnosticsChanged;
        if (service.LastControllerIdentity is { } id) Plate = id.Plate;
        if (service.LastControllerTelemetry is { } t) ApplyTelemetry(t);
    }

    private void OnIdentity(ControllerIdentity id) => MainThread.BeginInvokeOnMainThread(() => Plate = id.Plate);

    private void OnTelemetry(ControllerTelemetry t) => MainThread.BeginInvokeOnMainThread(() => ApplyTelemetry(t));

    private void OnConnectionError(Exception error) => MainThread.BeginInvokeOnMainThread(() => ConnectionErrorText = error.Message);

    private void OnSimulationDiagnosticsChanged() => MainThread.BeginInvokeOnMainThread(() =>
    {
        OnPropertyChanged(nameof(SimulationSequenceText));
        OnPropertyChanged(nameof(SimulationDeadmanText));
        if (_service.SimulationLastError is { } error)
        {
            ResetJoystick();
            ConnectionErrorText = $"Simulation command failed: {error.Message}";
        }
    });

    private void ApplyTelemetry(ControllerTelemetry t)
    {
        if (t.ActualLinearVelocity is { } velocity) ActualLinearVelocity = velocity;
        if (t.LifterActualHeightMm is { } height) LifterActualHeightMm = height;
        if (t.PlcConnected is { } connected) PlcConnected = connected;
        if (t.RemoteControl is { } remote) RemoteStatus = remote;
        if (t.RemoteLinearSpeed is { } linear) RemoteLinearSpeed = linear;
        if (t.RemoteAngularSpeed is { } angular) RemoteAngularSpeed = angular;
        if (t.KinematicLimits is { } limits) KinematicLimits = limits;
        if (t.ACACommandFresh is { } fresh) AcaCommandFresh = fresh;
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

    private static double ClampSpeedLimit(double value) => double.IsFinite(value) ? Math.Clamp(value, 0.0, 100.0) : 0.0;

    partial void OnSpeedLimitChanged(double value)
    {
        var clamped = ClampSpeedLimit(value);
        if (value != clamped) { SpeedLimit = clamped; return; }
        Preferences.Default.Set("speed_limit", clamped);
        Push();
    }

    partial void OnKinematicLimitsChanged(ControllerKinematicLimits? value) => Push();

    private void UpdateRequestedSpeeds()
    {
        RequestedLinearSpeed = JoystickMath.RequestedSpeed(JoystickLinearPercent, SpeedLimit, KinematicLimits?.MaxLinearSpeed);
        RequestedAngularSpeed = JoystickMath.RequestedSpeed(JoystickAngularPercent, SpeedLimit, KinematicLimits?.MaxAngularSpeed);
    }

    /// <summary>x = steering/rotation, y = forward/backward, both in -1..1.</summary>
    public async Task OnJoystickAsync(double x, double y, bool interacting, bool started)
    {
        _joystickInteracting = interacting;
        _x = x; _y = y;
        Push(started);
        if (SimulationCommandMode && !interacting)
        {
            try { await _service.EndSimulationJoystickAsync(); }
            catch (Exception ex) { ConnectionErrorText = $"Simulation stop failed: {ex.Message}"; }
        }
    }

    private void ResetJoystick() { _joystickInteracting = false; _x = 0; _y = 0; Push(); }

    private void Push(bool started = false)
    {
        var (linearPercent, angularPercent) = JoystickMath.ShapeAxes(_x, _y);
        JoystickLinearPercent = linearPercent;
        JoystickAngularPercent = angularPercent;
        UpdateRequestedSpeeds();
        if (IsOpcUa)
        {
            if (SimulationCommandMode && _joystickInteracting && CanUseDiagnosticJoystick &&
                RequestedLinearSpeed is { } linear && RequestedAngularSpeed is { } angular)
            {
                try { _service.SetSimulationJoystick(linear, angular, started); }
                catch (Exception ex) { _joystickInteracting = false; ConnectionErrorText = $"Simulation command unavailable: {ex.Message}"; }
            }
            return;
        }
        if (!CanControl) { _service.SetMove(0, 0); return; }
        var scale = SpeedLimit / 100.0 * 10.0;
        // Preserve the legacy TCP rotation sign while diagnostics use the ROS convention.
        _service.SetMove((short)(linearPercent * scale), (short)(-angularPercent * scale));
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

    public async Task OnPageAppearingAsync()
    {
        if (!SimulationCommandMode) return;
        try { await _service.SetSimulationPageActiveAsync(true); }
        catch (Exception ex) { ConnectionErrorText = $"Simulation publisher unavailable: {ex.Message}"; }
    }

    public async Task OnPageLeavingAsync()
    {
        ResetJoystick();
        try
        {
            if (SimulationCommandMode) await _service.SetSimulationPageActiveAsync(false);
        }
        catch (Exception ex) { ConnectionErrorText = $"Simulation stop failed: {ex.Message}"; }
        try { await _service.DisconnectAsync(); }
        catch (Exception ex) { ConnectionErrorText = $"Disconnect failed: {ex.Message}"; }
        finally
        {
            _service.StateChanged -= OnStateChanged;
            _service.ControllerTelemetryReceived -= OnTelemetry;
            _service.ControllerIdentityReceived -= OnIdentity;
            _service.ConnectionError -= OnConnectionError;
            _service.SimulationDiagnosticsChanged -= OnSimulationDiagnosticsChanged;
        }
    }
}

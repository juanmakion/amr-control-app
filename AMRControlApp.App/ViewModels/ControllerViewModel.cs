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

    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanControl), nameof(CanUseDiagnosticJoystick), nameof(LinkText), nameof(IpAddressText), nameof(BatteryText), nameof(LinearVelocityText), nameof(AngularVelocityText), nameof(RemoteActualSpeedText), nameof(RemoteActualLinearSpeedText), nameof(RemoteActualAngularSpeedText), nameof(RemoteActualXSpeedText), nameof(RemoteActualYSpeedText), nameof(LifterHeightText), nameof(PlcConnectedText), nameof(RemoteStatusText), nameof(OperatingModeText), nameof(RemoteLinearSpeedText), nameof(RemoteAngularSpeedText), nameof(AcceptedLinearSpeedText), nameof(AcceptedAngularSpeedText), nameof(AcceptedXSpeedText), nameof(AcceptedYSpeedText), nameof(KinematicLimitsText), nameof(JoystickOkText), nameof(CanRequestControl), nameof(CanReleaseControl), nameof(ControlGranted), nameof(ControlStatusText), nameof(ControlStatusColor), nameof(ControlButtonText), nameof(CanToggleControl), nameof(ProtocolText))]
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
    
    public bool CanSendCommands => !IsOpcUa;
    public string ProtocolText => IsOpcUa ? "OPC UA" : "TCP";
    public bool CanControl => _service.SupportsDriveCommands && LinkState == LinkState.Connected && !EStopActive;
    public bool CanUseDiagnosticJoystick => IsOpcUa && LinkState == LinkState.Connected &&
        (RemoteStatus is { IsMaintenance: true, RemoteDriveEnabled: true } &&
         RemoteHasLinearSpeedSetpoint == true && RemoteHasAngularSpeedSetpoint == true &&
         KinematicLimits?.MaxLinearSpeed is >= 0 && KinematicLimits?.MaxAngularSpeed is >= 0);
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RemoteStatusText), nameof(OperatingModeText), nameof(CanRequestControl), nameof(CanUseDiagnosticJoystick), nameof(ControlGranted), nameof(ControlStatusText), nameof(ControlStatusColor), nameof(ControlButtonText), nameof(CanToggleControl))]
    private ControllerRemoteControlState? _remoteStatus;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanRequestControl), nameof(CanReleaseControl), nameof(CanToggleControl))]
    private bool _ownershipBusy;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ControlButtonText), nameof(CanToggleControl))]
    private bool _controlRequested;
    public bool CanRequestControl => IsOpcUa && LinkState == LinkState.Connected && !OwnershipBusy && RemoteStatus?.CommunicationOk == true;
    public bool CanReleaseControl => IsOpcUa && LinkState == LinkState.Connected && !OwnershipBusy;
    public bool ControlGranted => LinkState == LinkState.Connected && RemoteStatus is { ACAControlAccepted: true, ACAControlActive: true };
    public string ControlStatusText => LinkState != LinkState.Connected || RemoteStatus is null ? "CONTROL: --" : ControlGranted ? "CONTROL: YES" : "CONTROL: NO";
    public Color ControlStatusColor => LinkState != LinkState.Connected || RemoteStatus is null ? Color.FromArgb("#526879") : ControlGranted ? Color.FromArgb("#087443") : Color.FromArgb("#B42318");
    private bool ShouldReleaseControl => ControlRequested || (LinkState == LinkState.Connected && RemoteStatus is { ACAControlAccepted: true } or { ACAControlActive: true });
    public string ControlButtonText => ShouldReleaseControl ? "RELEASE" : "REQUEST";
    public bool CanToggleControl => ShouldReleaseControl ? CanReleaseControl : CanRequestControl;
    public string OperatingModeText => ControllerDisplay.Mode(RemoteStatus?.OperatingMode) + StaleSuffix;
    public string IpAddressText => string.IsNullOrWhiteSpace(_service.ActiveAddress) ? "--" : _service.ActiveAddress;
    public string RemoteStatusText => RemoteStatus is not { } status ? "PLC ownership status unavailable" :
        $"PLC ownership status{StaleSuffix}\nControlOwner: {status.ControlOwner}\nACAControlAccepted: {YesNo(status.ACAControlAccepted)}\nACAControlActive: {YesNo(status.ACAControlActive)}\nCommunicationOk: {YesNo(status.CommunicationOk)}\nRemoteDriveEnabled: {YesNo(status.RemoteDriveEnabled)}\nSafetyOk: {YesNo(status.SafetyOk)}\n{ControllerDisplay.Mode(status.OperatingMode)}\nRemoteFault: {YesNo(status.RemoteFault)}";
    private static string YesNo(bool value) => value ? "Yes" : "No";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(LinearVelocityText))] private float? _actualLinearVelocity;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AngularVelocityText))] private float? _actualAngularVelocity;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RemoteActualSpeedText), nameof(RemoteActualLinearSpeedText))] private float? _remoteActualLinearSpeed;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RemoteActualSpeedText), nameof(RemoteActualAngularSpeedText))] private float? _remoteActualAngularSpeed;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RemoteActualSpeedText), nameof(RemoteActualXSpeedText))] private float? _remoteActualXSpeed;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RemoteActualSpeedText), nameof(RemoteActualYSpeedText))] private float? _remoteActualYSpeed;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AcceptedLinearSpeedText))] private int? _remoteLinearSpeedSetpoint;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AcceptedAngularSpeedText))] private int? _remoteAngularSpeedSetpoint;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AcceptedXSpeedText))] private int? _remoteXSpeedSetpoint;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AcceptedYSpeedText))] private int? _remoteYSpeedSetpoint;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AcceptedLinearSpeedText), nameof(CanUseDiagnosticJoystick))] private bool? _remoteHasLinearSpeedSetpoint;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AcceptedAngularSpeedText), nameof(CanUseDiagnosticJoystick))] private bool? _remoteHasAngularSpeedSetpoint;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AcceptedXSpeedText))] private bool? _remoteHasXSpeedSetpoint;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AcceptedYSpeedText))] private bool? _remoteHasYSpeedSetpoint;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(BrandText))] private short? _brandCode;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ModelText))] private string? _model;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SerialNumberText))] private string? _serialNumber;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(LifterHeightText))] private float? _lifterActualHeightMm;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PlcConnectedText))] private bool? _plcConnected;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RemoteLinearSpeedText))] private short? _remoteLinearSpeed;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RemoteAngularSpeedText))] private short? _remoteAngularSpeed;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(JoystickOkText))] private bool? _joystickOk;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(KinematicLimitsText), nameof(CanUseDiagnosticJoystick))] private ControllerKinematicLimits? _kinematicLimits;
    [ObservableProperty] private double _joystickLinearPercent;
    [ObservableProperty] private double _joystickAngularPercent;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RequestedLinearSpeedText))] private short? _requestedLinearSpeed = 0;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RequestedAngularSpeedText))] private short? _requestedAngularSpeed = 0;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(LinearExpansionText))] private bool _isLinearExpanded;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasConnectionError))] private string? _connectionErrorText;
    private string StaleSuffix => IsOpcUa && LinkState != LinkState.Connected ? " (stale)" : string.Empty;
    public string LinearVelocityText => $"{ControllerDisplay.Speed(ActualLinearVelocity)} m/s{StaleSuffix}";
    public string AngularVelocityText => $"{ControllerDisplay.Speed(ActualAngularVelocity)} rad/s{StaleSuffix}";
    public string RemoteActualSpeedText => RemoteActualLinearSpeed is null && RemoteActualAngularSpeed is null &&
        RemoteActualXSpeed is null && RemoteActualYSpeed is null ? "--"
        : $"Linear {RemoteActualLinearSpeedText} m/s, Angular {RemoteActualAngularSpeedText} rad/s, " +
          $"X {RemoteActualXSpeedText} m/s, Y {RemoteActualYSpeedText} m/s";
    public string RemoteActualLinearSpeedText => ControllerDisplay.Speed(RemoteActualLinearSpeed) + StaleSuffix;
    public string RemoteActualAngularSpeedText => ControllerDisplay.Speed(RemoteActualAngularSpeed) + StaleSuffix;
    public string RemoteActualXSpeedText => ControllerDisplay.Speed(RemoteActualXSpeed) + StaleSuffix;
    public string RemoteActualYSpeedText => ControllerDisplay.Speed(RemoteActualYSpeed) + StaleSuffix;
    public string LifterHeightText => LifterActualHeightMm is { } value ? $"{value:0.###} mm{StaleSuffix}" : "--";
    public string PlcConnectedText => PlcConnected is { } value ? (value ? "Yes" : "No") + StaleSuffix : "--";
    public string RemoteLinearSpeedText => ControllerDisplay.Speed(RemoteLinearSpeed) + StaleSuffix;
    public string RemoteAngularSpeedText => ControllerDisplay.Speed(RemoteAngularSpeed) + StaleSuffix;
    public string AcceptedLinearSpeedText => ControllerDisplay.AcceptedSpeed(RemoteLinearSpeedSetpoint, RemoteHasLinearSpeedSetpoint) + StaleSuffix;
    public string AcceptedAngularSpeedText => ControllerDisplay.AcceptedSpeed(RemoteAngularSpeedSetpoint, RemoteHasAngularSpeedSetpoint, 10000) + StaleSuffix;
    public string AcceptedXSpeedText => ControllerDisplay.AcceptedSpeed(RemoteXSpeedSetpoint, RemoteHasXSpeedSetpoint) + StaleSuffix;
    public string AcceptedYSpeedText => ControllerDisplay.AcceptedSpeed(RemoteYSpeedSetpoint, RemoteHasYSpeedSetpoint) + StaleSuffix;
    public string JoystickOkText => JoystickOk is { } value ? YesNo(value) + StaleSuffix : "--";
    public string JoystickSequenceText => _service.JoystickCommittedSequence?.ToString() ?? "--";
    public string JoystickDeadmanText => YesNo(_service.JoystickCommittedDeadman);
    public string RequestedLinearSpeedText => ControllerDisplay.Speed(RequestedLinearSpeed);
    public string RequestedAngularSpeedText => ControllerDisplay.Speed(RequestedAngularSpeed);
    public string LinearExpansionText => IsLinearExpanded ? "v" : ">";
    public string BrandText => ControllerDisplay.Brand(BrandCode);
    public string ModelText => string.IsNullOrWhiteSpace(Model) ? "--" : Model.Trim();
    public string SerialNumberText => string.IsNullOrWhiteSpace(SerialNumber) ? "--" : SerialNumber.Trim();
    public string KinematicLimitsText => KinematicLimits is not { } limits ? "Unavailable" :
        $"Max linear speed: {FormatLimit(limits.MaxLinearSpeed, "m/s", 1000)}\n" +
        $"Max angular speed: {FormatLimit(limits.MaxAngularSpeed, "rad/s", 1000)}\n" +
        $"Max linear acceleration: {FormatLimit(limits.MaxLinearAcceleration, "mm/s�")}\n" +
        $"Max linear deceleration: {FormatLimit(limits.MaxLinearDeceleration, "mm/s�")}\n" +
        $"Max angular acceleration: {FormatLimit(limits.MaxAngularAcceleration, "mrad/s�")}\n" +
        $"Max angular deceleration: {FormatLimit(limits.MaxAngularDeceleration, "mrad/s�")}";
    private string FormatLimit(short? value, string unit, double unitsPerSi = 1) => value is { } number
        ? $"{ControllerDisplay.Speed(number, unitsPerSi)} {unit}{StaleSuffix}" : "--";
    public bool HasConnectionError => !string.IsNullOrEmpty(ConnectionErrorText);

    [ObservableProperty, NotifyPropertyChangedFor(nameof(BatteryProgress), nameof(BatteryFillWidth), nameof(BatteryText), nameof(BatteryLow))]
    private double _batteryPercent;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(BatteryFillWidth), nameof(BatteryText), nameof(BatteryLow))] private bool _hasTelemetry;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PlateText))] private string _plate = string.Empty;
    public string PlateText => string.IsNullOrEmpty(Plate) ? "--" : Plate;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasErrors))] private string _errorsText = string.Empty;

    public double BatteryProgress => BatteryPercent / 100.0;
    public double BatteryFillWidth => HasTelemetry ? Math.Clamp(BatteryProgress, 0, 1) * 34 : 0;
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
        _service.JoystickDiagnosticsChanged += OnJoystickDiagnosticsChanged;
        if (service.LastControllerIdentity is { } id) Plate = id.Plate;
        if (service.LastControllerTelemetry is { } t) ApplyTelemetry(t);
    }

    private void OnIdentity(ControllerIdentity id) => MainThread.BeginInvokeOnMainThread(() => Plate = id.Plate);

    partial void OnRemoteStatusChanged(ControllerRemoteControlState? value)
    {
        if (!CanUseDiagnosticJoystick) ResetJoystick();
    }

    partial void OnRemoteHasLinearSpeedSetpointChanged(bool? value)
    {
        if (!CanUseDiagnosticJoystick) ResetJoystick();
    }

    partial void OnRemoteHasAngularSpeedSetpointChanged(bool? value)
    {
        if (!CanUseDiagnosticJoystick) ResetJoystick();
    }

    private void OnTelemetry(ControllerTelemetry t) => MainThread.BeginInvokeOnMainThread(() =>
    {
        if (!IsOpcUa || _service.State == LinkState.Connected) ApplyTelemetry(t);
    });

    private void OnConnectionError(Exception error) => MainThread.BeginInvokeOnMainThread(() => ConnectionErrorText = error.Message);

    private void OnJoystickDiagnosticsChanged() => MainThread.BeginInvokeOnMainThread(() =>
    {
        OnPropertyChanged(nameof(JoystickSequenceText));
        OnPropertyChanged(nameof(JoystickDeadmanText));
        if (_service.JoystickCommandError is { } error)
        {
            ResetJoystick();
            ConnectionErrorText = $"Joystick command failed: {error.Message}";
        }
    });

    private void ApplyTelemetry(ControllerTelemetry t)
    {
        if (t.ActualLinearVelocity is { } velocity) ActualLinearVelocity = velocity;
        if (t.ActualAngularVelocity is { } angularVelocity) ActualAngularVelocity = angularVelocity;
        if (t.RemoteActualLinearSpeed is { } remoteLinear) RemoteActualLinearSpeed = remoteLinear;
        if (t.RemoteActualAngularSpeed is { } remoteAngular) RemoteActualAngularSpeed = remoteAngular;
        if (t.RemoteActualXSpeed is { } remoteX) RemoteActualXSpeed = remoteX;
        if (t.RemoteActualYSpeed is { } remoteY) RemoteActualYSpeed = remoteY;
        if (t.RemoteLinearSpeedSetpoint is { } linearSetpoint) RemoteLinearSpeedSetpoint = linearSetpoint;
        if (t.RemoteAngularSpeedSetpoint is { } angularSetpoint) RemoteAngularSpeedSetpoint = angularSetpoint;
        if (t.RemoteXSpeedSetpoint is { } xSetpoint) RemoteXSpeedSetpoint = xSetpoint;
        if (t.RemoteYSpeedSetpoint is { } ySetpoint) RemoteYSpeedSetpoint = ySetpoint;
        if (t.RemoteHasLinearSpeedSetpoint is { } hasLinear) RemoteHasLinearSpeedSetpoint = hasLinear;
        if (t.RemoteHasAngularSpeedSetpoint is { } hasAngular) RemoteHasAngularSpeedSetpoint = hasAngular;
        if (t.RemoteHasXSpeedSetpoint is { } hasX) RemoteHasXSpeedSetpoint = hasX;
        if (t.RemoteHasYSpeedSetpoint is { } hasY) RemoteHasYSpeedSetpoint = hasY;
        if (IsOpcUa)
        {
            BrandCode = t.BrandCode;
            Model = t.Model;
            SerialNumber = t.SerialNumber;
            HasTelemetry = t.BatteryPercent.HasValue;
        }
        else
        {
            if (t.BrandCode is { } brand) BrandCode = brand;
            if (t.Model is { } model) Model = model;
            if (t.SerialNumber is { } serial) SerialNumber = serial;
        }
        if (t.LifterActualHeightMm is { } height) LifterActualHeightMm = height;
        if (t.PlcConnected is { } connected) PlcConnected = connected;
        if (t.RemoteControl is { } remote) RemoteStatus = remote;
        if (t.RemoteLinearSpeed is { } linear) RemoteLinearSpeed = linear;
        if (t.RemoteAngularSpeed is { } angular) RemoteAngularSpeed = angular;
        if (t.KinematicLimits is { } limits) KinematicLimits = limits;
        if (t.JoystickOk is { } fresh) JoystickOk = fresh;
        if (t.BatteryPercent is { } battery)
        {
            HasTelemetry = true;
            BatteryPercent = battery;
        }
        if (t.Errors is { } errors)
        {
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
            if (s != LinkState.Connected)
            {
                ControlRequested = false;
                ResetJoystick();
                if (IsOpcUa)
                {
                    BrandCode = null;
                    Model = null;
                    SerialNumber = null;
                    HasTelemetry = false;
                }
            }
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
        if (!interacting)
        {
            try { await _service.EndJoystickInteractionAsync(); }
            catch (Exception ex) { ConnectionErrorText = $"Joystick stop failed: {ex.Message}"; }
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
            if ( _joystickInteracting && CanUseDiagnosticJoystick &&
                RequestedLinearSpeed is { } linear && RequestedAngularSpeed is { } angular)
            {
                try { _service.SetJoystickCommand(linear, angular, started); }
                catch (Exception ex) { _joystickInteracting = false; ConnectionErrorText = $"Joystick command unavailable: {ex.Message}"; }
            }
            if (_joystickInteracting)
                ConnectionErrorText = JoystickMath.ZeroSpeedReason(JoystickLinearPercent, SpeedLimit, KinematicLimits?.MaxLinearSpeed, "MaxLinearSpeed")
                    ?? JoystickMath.ZeroSpeedReason(JoystickAngularPercent, SpeedLimit, KinematicLimits?.MaxAngularSpeed, "MaxAngularSpeed")
                    ?? ConnectionErrorText;
            return;
        }
        if (!CanControl) { _service.SetMove(0, 0); return; }
        var scale = SpeedLimit / 100.0 * 10.0;
        // Preserve the legacy TCP rotation sign while diagnostics use the ROS convention.
        _service.SetMove((short)(linearPercent * scale), (short)(-angularPercent * scale));
    }

    [RelayCommand]
    private void ToggleLinearExpanded() => IsLinearExpanded = !IsLinearExpanded;

    [RelayCommand]
    private Task RequestControlAsync() => ChangeOwnershipAsync(true);

    [RelayCommand]
    private Task ReleaseControlAsync() => ChangeOwnershipAsync(false);

    [RelayCommand]
    private Task ToggleControlAsync() => ChangeOwnershipAsync(!ShouldReleaseControl);

    private async Task ChangeOwnershipAsync(bool request)
    {
        OwnershipBusy = true;
        ConnectionErrorText = null;
        try
        {
            if (request) await _service.RequestControlAsync();
            else await _service.ReleaseControlAsync();
            ControlRequested = request && LinkState == LinkState.Connected;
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
        try { await _service.SetJoystickPageActiveAsync(true); }
        catch (Exception ex) { ConnectionErrorText = $"Joystick publisher unavailable: {ex.Message}"; }
    }

    public async Task OnPageLeavingAsync()
    {
        ResetJoystick();
        try
        {
             await _service.SetJoystickPageActiveAsync(false);
        }
        catch (Exception ex) { ConnectionErrorText = $"Joystick stop failed: {ex.Message}"; }
        try { await _service.DisconnectAsync(); }
        catch (Exception ex) { ConnectionErrorText = $"Disconnect failed: {ex.Message}"; }
        finally
        {
            _service.StateChanged -= OnStateChanged;
            _service.ControllerTelemetryReceived -= OnTelemetry;
            _service.ControllerIdentityReceived -= OnIdentity;
            _service.ConnectionError -= OnConnectionError;
            _service.JoystickDiagnosticsChanged -= OnJoystickDiagnosticsChanged;
        }
    }
}

using KionController.Core.Services;
using KionController.Core.Connections;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace KionController.App.ViewModels;

public partial class ConnectionViewModel : ObservableObject
{
    private readonly ControllerService _service;
    private readonly KnownAgvStore _store;

    public string[] ConnectionTypes { get; } = ["TCP", "OPC UA"];
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsTcp), nameof(IsOpcUa))]
    private int _connectionTypeIndex;
    public bool IsTcp => ConnectionTypeIndex == 0;
    public bool IsOpcUa => ConnectionTypeIndex == 1;
    [ObservableProperty] private string _endpointUrl = "opc.tcp://192.168.100.2:4840";
    [ObservableProperty] private string? _username;
    [ObservableProperty] private string? _password;
    [ObservableProperty] private bool _allowUnsecuredEndpoint;
    [ObservableProperty] private bool _enablePlcSimMotionCommands;
#if PLCSIM_COMMANDS
    public bool HasPlcSimCommandsBuild => true;
#else
    public bool HasPlcSimCommandsBuild => false;
#endif

    [ObservableProperty] private string _host = Preferences.Default.Get("last_host", "192.168.0.231");
    [ObservableProperty] private int _port = Preferences.Default.Get("last_port", 5840);
    [ObservableProperty] private bool _useTls = Preferences.Default.Get("last_tls", true);
    [ObservableProperty] private string? _pinnedThumbprint = Preferences.Default.Get<string?>("last_pin", null);
    [ObservableProperty] private bool _showAdvanced;
    [ObservableProperty] private string? _pin;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsNotBusy))] private bool _isBusy;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasError))] private string? _error;

    public bool IsNotBusy => !IsBusy;
    public bool HasError => !string.IsNullOrEmpty(Error);
    [ObservableProperty] private ConnectionSettings? _selectedKnown;

    public List<ConnectionSettings> KnownAgvs { get; private set; } = [];

    public ConnectionViewModel(ControllerService service, KnownAgvStore store)
    {
        _service = service;
        _store = store;
        KnownAgvs = [.. _store.Load()];
    }

    partial void OnSelectedKnownChanged(ConnectionSettings? value)
    {
        if (value is null) return;
        ConnectionTypeIndex = value.Type == ControllerConnectionType.OpcUa ? 1 : 0;
        Host = value.Host;
        Port = value.Port;
        UseTls = value.UseTls;
        PinnedThumbprint = value.PinnedThumbprint;
        EndpointUrl = value.OpcUaEndpointUrl ?? "opc.tcp://192.168.100.2:4840";
        Username = value.OpcUaUsername?? "UserRemote";
        AllowUnsecuredEndpoint = value.OpcUaAllowUnsecuredEndpoint;
        EnablePlcSimMotionCommands = false;
        Password = null;
    }

    partial void OnConnectionTypeIndexChanged(int value)
    {
        Password = null;
        EnablePlcSimMotionCommands = false;
    }

    [RelayCommand]
    private async Task ConnectAsync()
    {
        if (IsBusy) return;
        if (IsTcp && string.IsNullOrWhiteSpace(Pin))
        {
            Error = "Enter the AGV PIN.";
            return;
        }
        IsBusy = true;
        Error = null;
        try
        {
            var settings = IsTcp
                ? new ConnectionSettings(Host.Trim(), Port, UseTls,
                    string.IsNullOrWhiteSpace(PinnedThumbprint) ? null : PinnedThumbprint.Trim()) { Pin = Pin?.Trim() }
                : new ConnectionSettings(string.Empty)
                {
                    Type = ControllerConnectionType.OpcUa,
                    OpcUaEndpointUrl = EndpointUrl.Trim(),
                    OpcUaUsername = string.IsNullOrWhiteSpace(Username) ? null : Username.Trim(),
                    // TODO: Retrieve credentials through SecureStorage; never save this temporary password.
                    OpcUaPassword = Password,
                    OpcUaAllowUnsecuredEndpoint = AllowUnsecuredEndpoint,
                    EnablePlcSimMotionCommands = HasPlcSimCommandsBuild && EnablePlcSimMotionCommands,
                    OpcUaPublishingInterval = SelectedKnown?.Type == ControllerConnectionType.OpcUa
                        ? SelectedKnown.OpcUaPublishingInterval : TimeSpan.FromMilliseconds(100),
                    OpcUaSamplingInterval = SelectedKnown?.Type == ControllerConnectionType.OpcUa
                        ? SelectedKnown.OpcUaSamplingInterval : TimeSpan.FromMilliseconds(50),
                    OpcUaQueueSize = SelectedKnown?.Type == ControllerConnectionType.OpcUa ? SelectedKnown.OpcUaQueueSize : 1,
                    OpcUaDiscardOldest = SelectedKnown?.Type != ControllerConnectionType.OpcUa || SelectedKnown.OpcUaDiscardOldest,
                    OpcUaConnectionTimeout = SelectedKnown?.Type == ControllerConnectionType.OpcUa
                        ? SelectedKnown.OpcUaConnectionTimeout : TimeSpan.FromSeconds(5),
                    OpcUaReconnectDelay = SelectedKnown?.Type == ControllerConnectionType.OpcUa
                        ? SelectedKnown.OpcUaReconnectDelay : TimeSpan.FromSeconds(1),
                    OpcUaMaxReconnectDelay = SelectedKnown?.Type == ControllerConnectionType.OpcUa
                        ? SelectedKnown.OpcUaMaxReconnectDelay : TimeSpan.FromSeconds(8)
                };
            await _service.ConnectAsync(settings);
            if (IsTcp)
            {
                Preferences.Default.Set("last_host", settings.Host);
                Preferences.Default.Set("last_port", settings.Port);
                Preferences.Default.Set("last_tls", settings.UseTls);
                Preferences.Default.Set("last_pin", settings.PinnedThumbprint ?? string.Empty);
            }
            _store.Add(settings with { OpcUaPassword = null });
            KnownAgvs = [.. _store.Load()];
            OnPropertyChanged(nameof(KnownAgvs));
            await Shell.Current.GoToAsync("controller");
        }
        catch (UnauthorizedAccessException ex)
        {
            Pin = null;
            Error = ex.Message;
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
        finally
        {
            Password = null;
            IsBusy = false;
        }
    }
}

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
    private int _connectionTypeIndex = 1;
    public bool IsTcp => ConnectionTypeIndex == 0;
    public bool IsOpcUa => ConnectionTypeIndex == 1;
    [ObservableProperty] private string _opcUaAddress = "192.168.100.2";
    [ObservableProperty] private string _opcUaPort = "4840";
    private Uri? _selectedOpcUaEndpoint;
    public string SavedEndpointSuffix => _selectedOpcUaEndpoint is { } endpoint &&
        (endpoint.AbsolutePath != "/" || !string.IsNullOrEmpty(endpoint.Query) || !string.IsNullOrEmpty(endpoint.Fragment))
        ? $"Saved endpoint suffix: {endpoint.PathAndQuery}{endpoint.Fragment}" : string.Empty;
    [ObservableProperty] private string? _username = "UserRemote";
    [ObservableProperty] private string? _password;
#if DEBUG
    [ObservableProperty] private bool _allowUnsecuredEndpoint = true;
#else
    [ObservableProperty] private bool _allowUnsecuredEndpoint;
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
        if (value.Type == ControllerConnectionType.OpcUa)
        {
            if (Uri.TryCreate(value.OpcUaEndpointUrl, UriKind.Absolute, out var endpoint) &&
                endpoint.Scheme == "opc.tcp" && !string.IsNullOrEmpty(endpoint.Host) &&
                string.IsNullOrEmpty(endpoint.UserInfo) && endpoint.Port is > 0 and <= 65535)
            {
                _selectedOpcUaEndpoint = endpoint;
                OpcUaAddress = endpoint.Host.Trim('[', ']');
                OpcUaPort = endpoint.Port.ToString();
                Error = null;
            }
            else
            {
                _selectedOpcUaEndpoint = null;
                OpcUaAddress = string.Empty;
                OpcUaPort = "4840";
                Error = "The saved OPC UA endpoint is invalid. Enter an IP address and port.";
            }
        }
        OnPropertyChanged(nameof(SavedEndpointSuffix));
        Username = value.OpcUaUsername?? "UserRemote";
        AllowUnsecuredEndpoint = value.OpcUaAllowUnsecuredEndpoint;        
        Password = null;
    }

    partial void OnConnectionTypeIndexChanged(int value)
    {
        Password = null;        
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
            string? endpointUrl = null;
            if (IsOpcUa)
            {
                var address = OpcUaAddress?.Trim() ?? string.Empty;
                if (Uri.CheckHostName(address) == UriHostNameType.Unknown)
                    throw new ArgumentException("Enter a valid OPC UA IP address or host name.");
                if (!int.TryParse(OpcUaPort, out var port) || port is < 1 or > 65535)
                    throw new ArgumentException("Enter an OPC UA port between 1 and 65535.");
                var builder = _selectedOpcUaEndpoint is null
                    ? new UriBuilder("opc.tcp", address, port)
                    : new UriBuilder(_selectedOpcUaEndpoint) { Host = address, Port = port };
                endpointUrl = builder.Uri.AbsoluteUri;
            }
            var settings = IsTcp
                ? new ConnectionSettings(Host.Trim(), Port, UseTls,
                    string.IsNullOrWhiteSpace(PinnedThumbprint) ? null : PinnedThumbprint.Trim()) { Pin = Pin?.Trim() }
                : new ConnectionSettings(string.Empty)
                {
                    Type = ControllerConnectionType.OpcUa,
                    OpcUaEndpointUrl = endpointUrl,
                    OpcUaUsername = string.IsNullOrWhiteSpace(Username) ? null : Username.Trim(),
                    // TODO: Retrieve credentials through SecureStorage; never save this temporary password.
                    OpcUaPassword = Password,
                    OpcUaAllowUnsecuredEndpoint = AllowUnsecuredEndpoint,                    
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

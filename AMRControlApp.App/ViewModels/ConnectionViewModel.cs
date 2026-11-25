using KionController.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace KionController.App.ViewModels;

public partial class ConnectionViewModel : ObservableObject
{
    private readonly ControllerService _service;
    private readonly KnownAgvStore _store;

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
        Host = value.Host;
        Port = value.Port;
        UseTls = value.UseTls;
        PinnedThumbprint = value.PinnedThumbprint;
    }

    [RelayCommand]
    private async Task ConnectAsync()
    {
        if (IsBusy) return;
        if (string.IsNullOrWhiteSpace(Pin))
        {
            Error = "Enter the AGV PIN.";
            return;
        }
        IsBusy = true;
        Error = null;
        try
        {
            var settings = new ConnectionSettings(Host.Trim(), Port, UseTls,
                string.IsNullOrWhiteSpace(PinnedThumbprint) ? null : PinnedThumbprint.Trim())
            {
                Pin = string.IsNullOrWhiteSpace(Pin) ? null : Pin.Trim()
            };
            await _service.ConnectAsync(settings);
            Preferences.Default.Set("last_host", settings.Host);
            Preferences.Default.Set("last_port", settings.Port);
            Preferences.Default.Set("last_tls", settings.UseTls);
            Preferences.Default.Set("last_pin", settings.PinnedThumbprint ?? string.Empty);
            _store.Add(settings);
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
            IsBusy = false;
        }
    }
}

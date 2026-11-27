using System.Threading.Channels;
using KionController.Core.Connections;
using KionController.Core.Services;

namespace KionController.Core.Tests;

public class JoystickCommandConnectionTests
{
    private sealed class Factory(IControllerConnection connection) : IControllerConnectionFactory
    {
        public IControllerConnection Create(ConnectionSettings settings) => connection;
    }

    private sealed class FakeConnection : IControllerConnection, IJoystickCommandConnection
    {
        private readonly Channel<ControllerUpdate> _updates = Channel.CreateUnbounded<ControllerUpdate>();
        public ControllerConnectionState State { get; private set; }
        public bool IsConnected => State == ControllerConnectionState.Connected;
        public bool SupportsDriveCommands => false;
        public event Action<ControllerConnectionState>? StateChanged;
        public bool JoystickCommandMode => IsConnected;
        public ushort? JoystickCommittedSequence { get; private set; }
        public bool JoystickCommittedDeadman { get; private set; }
        public Exception? JoystickCommandError => null;
        public event Action? JoystickDiagnosticsChanged;
        public List<string> Calls { get; } = [];
        public (short Linear, short Angular, bool Started) LastCommand { get; private set; }

        public Task ConnectAsync(CancellationToken cancellationToken = default)
        {
            State = ControllerConnectionState.Connected;
            StateChanged?.Invoke(State);
            return Task.CompletedTask;
        }
        public Task DisconnectAsync(CancellationToken cancellationToken = default)
        {
            State = ControllerConnectionState.Disconnected;
            StateChanged?.Invoke(State);
            return Task.CompletedTask;
        }
        public Task SendCommandAsync(DriveCommand command, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public async Task<ControllerUpdate?> ReceiveAsync(CancellationToken cancellationToken = default) =>
            await _updates.Reader.ReadAsync(cancellationToken);
        public ValueTask DisposeAsync() => new(DisconnectAsync());
        public Task SetJoystickPageActiveAsync(bool active)
        {
            Calls.Add(active ? "page-active" : "page-inactive");
            return Task.CompletedTask;
        }
        public void SetJoystickCommand(short linear, short angular, bool isNewInteraction)
        {
            Calls.Add("command");
            LastCommand = (linear, angular, isNewInteraction);
        }
        public Task EndJoystickInteractionAsync()
        {
            Calls.Add("stop");
            return Task.CompletedTask;
        }
        public void ReportCommit(ushort sequence, bool deadman)
        {
            JoystickCommittedSequence = sequence;
            JoystickCommittedDeadman = deadman;
            JoystickDiagnosticsChanged?.Invoke();
        }
    }

    [Fact]
    public void Opcua_exposes_joystick_capability()
    {
        Assert.True(typeof(IJoystickCommandConnection).IsAssignableFrom(typeof(KionController.Core.Connections.OpcUa.OpcUaControllerConnection)));
    }

    [Fact]
    public async Task Service_forwards_joystick_capability_without_transport_specific_dependency()
    {
        var connection = new FakeConnection();
        await using var service = new ControllerService(new Factory(connection));
        await service.ConnectAsync(new ConnectionSettings("unused") { Type = ControllerConnectionType.OpcUa });
        Assert.True(service.JoystickCommandMode);
        var notifications = 0;
        service.JoystickDiagnosticsChanged += () => notifications++;
        await service.SetJoystickPageActiveAsync(true);
        service.SetJoystickCommand(125, -30, true);
        Assert.Equal(((short)125, (short)-30, true), connection.LastCommand);
        connection.ReportCommit(42, true);
        Assert.Equal((ushort)42, service.JoystickCommittedSequence);
        Assert.True(service.JoystickCommittedDeadman);
        Assert.Equal(1, notifications);
        await service.EndJoystickInteractionAsync();
        await service.SetJoystickPageActiveAsync(false);
        Assert.Equal(new[] { "page-active", "command", "stop", "page-inactive" }, connection.Calls);
        await service.DisconnectAsync();
        connection.ReportCommit(43, false);
        Assert.Equal(1, notifications);
        Assert.False(service.JoystickCommandMode);
    }

    [Fact]
    public async Task Unavailable_command_capability_does_not_send_commands()
    {
        await using var service = new ControllerService();
        Assert.False(service.JoystickCommandMode);
        Assert.Throws<NotSupportedException>(() => service.SetJoystickCommand(1, 2, true));
        Assert.Throws<NotSupportedException>(() => { _ = service.SetJoystickPageActiveAsync(true); });
        await service.EndJoystickInteractionAsync();
    }
}

using KionController.Core.Connections.Tcp;
using KionController.Core.Connections.OpcUa;
using KionController.Core.Services;

namespace KionController.Core.Connections;

public interface IControllerConnectionFactory
{
    IControllerConnection Create(ConnectionSettings settings);
}

public sealed class ControllerConnectionFactory : IControllerConnectionFactory
{
    public IControllerConnection Create(ConnectionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return settings.Type switch
        {
            ControllerConnectionType.Tcp => new TcpControllerConnection(settings),
            ControllerConnectionType.OpcUa => new OpcUaControllerConnection(settings),
            _ => throw new ArgumentOutOfRangeException(nameof(settings), settings.Type, "Unknown controller connection type.")
        };
    }
}

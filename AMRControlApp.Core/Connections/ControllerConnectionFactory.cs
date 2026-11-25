using KionController.Core.Connections.Tcp;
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
            ControllerConnectionType.OpcUa => throw new NotSupportedException("OPC UA connection is not implemented yet."),
            _ => throw new ArgumentOutOfRangeException(nameof(settings), settings.Type, "Unknown controller connection type.")
        };
    }
}

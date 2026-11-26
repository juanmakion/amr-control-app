namespace KionController.Core.Connections;

internal interface ISimulationCommandConnection
{
    bool SimulationCommandMode { get; }
    ushort? SimulationCommittedSequence { get; }
    bool SimulationDeadman { get; }
    Exception? SimulationLastError { get; }
    event Action? SimulationDiagnosticsChanged;
    Task SetSimulationPageActiveAsync(bool active);
    void SetSimulationJoystick(short linear, short angular, bool isNewInteraction);
    Task EndSimulationJoystickAsync();
}

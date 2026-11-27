namespace KionController.Core.Connections;

/// <summary>Connection capability for an explicitly enabled joystick command channel.</summary>
internal interface IJoystickCommandConnection
{
    bool JoystickCommandMode { get; }
    ushort? JoystickCommittedSequence { get; }
    bool JoystickCommittedDeadman { get; }
    Exception? JoystickCommandError { get; }
    event Action? JoystickDiagnosticsChanged;
    Task SetJoystickPageActiveAsync(bool active);
    void SetJoystickCommand(short linear, short angular, bool isNewInteraction);
    Task EndJoystickInteractionAsync();
}

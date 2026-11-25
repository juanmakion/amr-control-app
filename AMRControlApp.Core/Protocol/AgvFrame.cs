namespace KionController.Core.Protocol;

public enum FrameType : byte { Command = 1, Status = 2, Telemetry = 3, Auth = 4, AuthResult = 5, Identity = 6 }

[Flags]
public enum CommandFlags : ushort { None = 0, EStop = 1, Reset = 2, Enable = 4 }

[Flags]
public enum StatusFlags : ushort { None = 0, EStopActive = 1, Ready = 2, Fault = 4, Enabled = 8 }

public readonly record struct AgvFrame(
    FrameType Type,
    uint Seq,
    long TimestampMs,
    short A,
    short B,
    ushort Flags);

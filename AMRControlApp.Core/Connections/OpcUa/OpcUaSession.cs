using KionController.Core.Services;
using Opc.Ua;
using Opc.Ua.Client;
using System.Security.Cryptography;
using System.Text;

namespace KionController.Core.Connections.OpcUa;

internal interface IOpcUaSession : IAsyncDisposable
{
    NamespaceTable NamespaceUris { get; }
    event Action? Lost;
    Task<IReadOnlyList<ReferenceDescription>> BrowseAsync(NodeId node, CancellationToken token);
    Task<IReadOnlyList<DataValue>> ReadAsync(OpcUaNodeSet nodes, CancellationToken token);
    Task<DataValue> ReadCommandValueAsync(NodeId node, CancellationToken token) => throw new NotSupportedException();
    Task WriteCommandValueAsync(NodeId node, Variant value, CancellationToken token) => throw new NotSupportedException();
    Task WriteHeartbeatAsync(NodeId node, int value, CancellationToken token);
    Task WriteControlRequestAsync(NodeId node, bool value, CancellationToken token);
    Task<IOpcUaSubscription> SubscribeAsync(OpcUaNodeSet nodes, ConnectionSettings settings, Action<OpcUaField, DataValue> changed, Action lost, CancellationToken token);
}

internal sealed record OpcUaRemoteNodeSet(NodeId ControlOwner, NodeId ACAControlAccepted, NodeId ACAControlActive,
    NodeId CommunicationOk, NodeId RemoteDriveEnabled, NodeId SafetyOk, NodeId OperatingMode, NodeId RemoteFault,
    NodeId RemoteLinearSpeed, NodeId RemoteAngularSpeed, NodeId MaxLinearSpeed, NodeId MaxAngularSpeed,
    NodeId MaxLinearAcceleration, NodeId MaxLinearDeceleration, NodeId MaxAngularAcceleration, NodeId MaxAngularDeceleration,
    NodeId JoystickOk, NodeId CommunicationHeartbeat, NodeId ACAControlRequest);

/// <summary>Optional nodes: absent ones are null and never block the connection.</summary>
internal sealed record OpcUaOptionalNodes(NodeId? SimulationAngularSpeed, NodeId? RemoteActualLinearSpeed,
    NodeId? RemoteActualAngularSpeed, NodeId? RemoteActualXSpeed = null, NodeId? RemoteActualYSpeed = null,
    NodeId? RemoteLinearSpeedSetpoint = null, NodeId? RemoteAngularSpeedSetpoint = null,
    NodeId? RemoteXSpeedSetpoint = null, NodeId? RemoteYSpeedSetpoint = null,
    NodeId? RemoteHasLinearSpeedSetpoint = null, NodeId? RemoteHasAngularSpeedSetpoint = null,
    NodeId? RemoteHasXSpeedSetpoint = null, NodeId? RemoteHasYSpeedSetpoint = null,
    NodeId? BrandCode = null, NodeId? Model = null, NodeId? SerialNumber = null, NodeId? BatterySoc = null)
{
    internal IEnumerable<(OpcUaField Field, NodeId Node)> Fields => new (OpcUaField, NodeId?)[]
    {
        (OpcUaField.ActualAngularVelocity, SimulationAngularSpeed),
        (OpcUaField.RemoteActualLinearSpeed, RemoteActualLinearSpeed),
        (OpcUaField.RemoteActualAngularSpeed, RemoteActualAngularSpeed),
        (OpcUaField.RemoteActualXSpeed, RemoteActualXSpeed),
        (OpcUaField.RemoteActualYSpeed, RemoteActualYSpeed),
        (OpcUaField.RemoteLinearSpeedSetpoint, RemoteLinearSpeedSetpoint),
        (OpcUaField.RemoteAngularSpeedSetpoint, RemoteAngularSpeedSetpoint),
        (OpcUaField.RemoteXSpeedSetpoint, RemoteXSpeedSetpoint),
        (OpcUaField.RemoteYSpeedSetpoint, RemoteYSpeedSetpoint),
        (OpcUaField.RemoteHasLinearSpeedSetpoint, RemoteHasLinearSpeedSetpoint),
        (OpcUaField.RemoteHasAngularSpeedSetpoint, RemoteHasAngularSpeedSetpoint),
        (OpcUaField.RemoteHasXSpeedSetpoint, RemoteHasXSpeedSetpoint),
        (OpcUaField.RemoteHasYSpeedSetpoint, RemoteHasYSpeedSetpoint),
        (OpcUaField.BrandCode, BrandCode),
        (OpcUaField.Model, Model),
        (OpcUaField.SerialNumber, SerialNumber),
        (OpcUaField.BatterySoc, BatterySoc)
    }.Where(x => x.Item2 is not null).Select(x => (x.Item1, x.Item2!.Value));
}

internal sealed record OpcUaNodeSet(NodeId SimulationCommunicationOk, NodeId ActualLinearVelocity, NodeId LifterActualHeight,
    OpcUaRemoteNodeSet Remote, OpcUaOptionalNodes? Optional = null)
{
    internal IEnumerable<(OpcUaField Field, NodeId Node)> Fields => RequiredFields.Concat(Optional?.Fields ?? []);

    private IEnumerable<(OpcUaField Field, NodeId Node)> RequiredFields =>
    [
        (OpcUaField.SimulationCommunicationOk, SimulationCommunicationOk),
        (OpcUaField.ActualLinearVelocity, ActualLinearVelocity),
        (OpcUaField.LifterActualHeight, LifterActualHeight),
        (OpcUaField.ControlOwner, Remote.ControlOwner),
        (OpcUaField.ACAControlAccepted, Remote.ACAControlAccepted),
        (OpcUaField.ACAControlActive, Remote.ACAControlActive),
        (OpcUaField.CommunicationOk, Remote.CommunicationOk),
        (OpcUaField.RemoteDriveEnabled, Remote.RemoteDriveEnabled),
        (OpcUaField.SafetyOk, Remote.SafetyOk),
        (OpcUaField.OperatingMode, Remote.OperatingMode),
        (OpcUaField.RemoteFault, Remote.RemoteFault),
        (OpcUaField.RemoteLinearSpeed, Remote.RemoteLinearSpeed),
        (OpcUaField.RemoteAngularSpeed, Remote.RemoteAngularSpeed),
        (OpcUaField.MaxLinearSpeed, Remote.MaxLinearSpeed),
        (OpcUaField.MaxAngularSpeed, Remote.MaxAngularSpeed),
        (OpcUaField.MaxLinearAcceleration, Remote.MaxLinearAcceleration),
        (OpcUaField.MaxLinearDeceleration, Remote.MaxLinearDeceleration),
        (OpcUaField.MaxAngularAcceleration, Remote.MaxAngularAcceleration),
        (OpcUaField.MaxAngularDeceleration, Remote.MaxAngularDeceleration),
        (OpcUaField.JoystickOk, Remote.JoystickOk)
    ];
}

internal static class OpcUaMapping
{
    private static readonly NodeId Root = new("ServerInterfaces", 3);

    internal static async Task<OpcUaNodeSet> ResolveAsync(IOpcUaSession session, CancellationToken token)
    {
        var rootChildren = await session.BrowseAsync(Root, token);
        var telemetry = Find(rootChildren, "AMRSimulation", session.NamespaceUris);
        var children = await session.BrowseAsync(telemetry, token);
        var simCommunication = Find(children, "Communication", session.NamespaceUris);
        var simCommunicationChildren = await session.BrowseAsync(simCommunication, token);
        var connected = Find(simCommunicationChildren, "Ok", session.NamespaceUris, "Communication/Ok");
        var system = FindSystem(children, session.NamespaceUris);
        var systemChildren = await session.BrowseAsync(system, token);
        var kinematics = Find(systemChildren, "Kinematics", session.NamespaceUris, "AMRSystemSimulated/Kinematics");
        var kinematicsChildren = await session.BrowseAsync(kinematics, token);
        var velocity = Find(kinematicsChildren, "LinearSpeed", session.NamespaceUris, "AMRSystemSimulated/Kinematics/LinearSpeed");
        var carrier = Find(systemChildren, "Carrier0", session.NamespaceUris, "AMRSystemSimulated/Carrier0");
        var carrierChildren = await session.BrowseAsync(carrier, token);
        var height = Find(carrierChildren, "Position", session.NamespaceUris, "AMRSystemSimulated/Carrier0/Position");
        var simAngular = TryFind(kinematicsChildren, "AngularSpeed", session.NamespaceUris);
        var remote = Find(rootChildren, "AMRRemoteControl", session.NamespaceUris);
        var remoteChildren = await session.BrowseAsync(remote, token);
        var remoteSystem = Find(remoteChildren, "AMRSystemRemote", session.NamespaceUris);
        var remoteSystemChildren = await session.BrowseAsync(remoteSystem, token);
        var remoteStatus = Find(remoteSystemChildren, "Status", session.NamespaceUris, "AMRSystemRemote/Status");
        var operationMode = Find(await session.BrowseAsync(remoteStatus, token), "OperationMode", session.NamespaceUris, "AMRSystemRemote/Status/OperationMode");
        var (limitChildren, limitsPath) = await FindLimitsAsync(session, remoteChildren, remoteSystemChildren, token);
        NodeId Limit(string name) => Find(limitChildren, name, session.NamespaceUris, $"{limitsPath}/{name}");
        var communication = Find(remoteChildren, "Communication", session.NamespaceUris);
        var communicationChildren = await session.BrowseAsync(communication, token);
        var joystickCommunication = Find(remoteChildren, "JoystickCommunication", session.NamespaceUris);
        var joystickCommunicationChildren = await session.BrowseAsync(joystickCommunication, token);
        return new(connected, velocity, height, new OpcUaRemoteNodeSet(
            Find(remoteChildren, "ControlOwner", session.NamespaceUris),
            Find(remoteChildren, "ACAControlAccepted", session.NamespaceUris),
            Find(remoteChildren, "ACAControlActive", session.NamespaceUris),
            Find(communicationChildren, "Ok", session.NamespaceUris, "Communication/Ok"),
            Find(remoteChildren, "RemoteDriveEnabled", session.NamespaceUris),
            Find(remoteChildren, "SafetyOk", session.NamespaceUris),
            operationMode,
            Find(remoteChildren, "RemoteFault", session.NamespaceUris),
            Find(remoteChildren, "RemoteLinearSpeed", session.NamespaceUris),
            Find(remoteChildren, "RemoteAngularSpeed", session.NamespaceUris),
            Limit("MaxLinearSpeed"),
            Limit("MaxAngularSpeed"),
            Limit("MaxLinearAcceleration"),
            Limit("MaxLinearDeceleration"),
            Limit("MaxAngularAcceleration"),
            Limit("MaxAngularDeceleration"),
            Find(joystickCommunicationChildren, "Ok", session.NamespaceUris, "JoystickCommunication/Ok"),
            Find(communicationChildren, "Heartbeat", session.NamespaceUris, "Communication/Heartbeat"),
            Find(remoteChildren, "ACAControlRequest", session.NamespaceUris)),
            await ResolveOptionalAsync(session, remoteSystemChildren, simAngular, token));
    }

    // The PLC has moved the kinematic limits between interfaces; the first container holding any Max* node wins.
    private static async Task<(IReadOnlyList<ReferenceDescription> Children, string Path)> FindLimitsAsync(IOpcUaSession session,
        IReadOnlyList<ReferenceDescription> remoteChildren, IReadOnlyList<ReferenceDescription> remoteSystemChildren, CancellationToken token)
    {
        (IReadOnlyList<ReferenceDescription> Start, string Prefix, string[] Steps)[] candidates =
        [
            (remoteSystemChildren, "AMRSystemRemote", ["Config", "KinematicsLimits"]),
            (remoteSystemChildren, "AMRSystemRemote", ["KinematicsLimits"]),
            (remoteChildren, "AMRRemoteControl", ["Config", "KinematicsLimits"]),
            (remoteChildren, "AMRRemoteControl", ["KinematicsLimits"]),
            (remoteChildren, "AMRRemoteControl", []),
        ];
        var tried = new List<string>();
        foreach (var (start, prefix, steps) in candidates)
        {
            var current = start;
            var path = prefix;
            var ok = true;
            foreach (var step in steps)
            {
                path += "/" + step;
                if (TryFind(current, step, session.NamespaceUris) is not { } next) { ok = false; break; }
                current = await session.BrowseAsync(next, token);
            }
            if (!ok) { tried.Add(path); continue; }
            if (current.Any(x => x.BrowseName.Name == "MaxLinearSpeed" || x.BrowseName.Name == "MaxAngularSpeed")) return (current, path);
            tried.Add(path);
        }
        throw new InvalidDataException(
            $"OPC UA required node 'AMRSystemRemote/Config/KinematicsLimits/MaxLinearSpeed' was not found (kinematic limits searched in: {string.Join(", ", tried)}).");
    }
    private static async Task<OpcUaOptionalNodes?> ResolveOptionalAsync(IOpcUaSession session,
        IReadOnlyList<ReferenceDescription> remoteSystemChildren, NodeId? simAngular, CancellationToken token)
    {
        NodeId? linear = null, angular = null, x = null, y = null;
        IReadOnlyList<ReferenceDescription> kinematicsChildren = [];
        if (TryFind(remoteSystemChildren, "Kinematics", session.NamespaceUris) is { } kinematics)
        {
            kinematicsChildren = await session.BrowseAsync(kinematics, token);
            linear = TryFind(kinematicsChildren, "LinearSpeed", session.NamespaceUris);
            angular = TryFind(kinematicsChildren, "AngularSpeed", session.NamespaceUris);
            x = TryFind(kinematicsChildren, "XSpeed", session.NamespaceUris);
            y = TryFind(kinematicsChildren, "YSpeed", session.NamespaceUris);
        }
        IReadOnlyList<ReferenceDescription> identity = [];
        if (TryFind(remoteSystemChildren, "Identification", session.NamespaceUris) is { } identification)
            identity = await session.BrowseAsync(identification, token);
        IReadOnlyList<ReferenceDescription> battery = [];
        if (TryFind(remoteSystemChildren, "Battery", session.NamespaceUris) is { } batteryNode)
            battery = await session.BrowseAsync(batteryNode, token);
        NodeId? FindOptional(IReadOnlyList<ReferenceDescription> children, string name) => TryFind(children, name, session.NamespaceUris);
        NodeId? setpointLinear = FindOptional(kinematicsChildren, "LinearSpeedSetpoint");
        NodeId? setpointAngular = FindOptional(kinematicsChildren, "AngularSpeedSetpoint");
        NodeId? setpointX = FindOptional(kinematicsChildren, "XSpeedSetpoint");
        NodeId? setpointY = FindOptional(kinematicsChildren, "YSpeedSetpoint");
        NodeId? hasLinear = FindOptional(kinematicsChildren, "HasLinearSpeedSetpoint");
        NodeId? hasAngular = FindOptional(kinematicsChildren, "HasAngularSpeedSetpoint");
        NodeId? hasX = FindOptional(kinematicsChildren, "HasXSpeedSetpoint");
        NodeId? hasY = FindOptional(kinematicsChildren, "HasYSpeedSetpoint");
        NodeId? brand = FindOptional(identity, "Brand");
        NodeId? model = FindOptional(identity, "Model");
        NodeId? serial = FindOptional(identity, "SerialNumber");
        NodeId? soc = FindOptional(battery, "SOC");
        return new NodeId?[] { simAngular, linear, angular, x, y, setpointLinear, setpointAngular, setpointX, setpointY,
            hasLinear, hasAngular, hasX, hasY, brand, model, serial, soc }.All(node => node is null)
            ? null
            : new OpcUaOptionalNodes(simAngular, linear, angular, x, y, setpointLinear, setpointAngular, setpointX,
                setpointY, hasLinear, hasAngular, hasX, hasY, brand, model, serial, soc);
    }

    private static NodeId FindSystem(IReadOnlyList<ReferenceDescription> children, NamespaceTable namespaceUris) =>
        TryFind(children, "AMRSystemSimulated", namespaceUris)
        ?? throw new InvalidDataException("OPC UA required node 'AMRSystemSimulated' was not found.");

    internal static NodeId? TryFind(IReadOnlyList<ReferenceDescription> children, string name, NamespaceTable namespaceUris) =>
        children.Any(x => x.BrowseName.Name == name) ? Find(children, name, namespaceUris) : null;

    internal static NodeId Find(IReadOnlyList<ReferenceDescription> children, string name, NamespaceTable namespaceUris, string? label = null)
    {
        var display = label ?? name;
        var matches = children.Where(x => x.BrowseName.Name == name).ToArray();
        if (matches.Length == 0) throw new InvalidDataException($"OPC UA required node '{display}' was not found.");
        if (matches.Length != 1) throw new InvalidDataException($"OPC UA node '{display}' is ambiguous.");
        var expanded = matches[0].NodeId;
        if (expanded.ServerIndex != 0) throw new InvalidDataException($"OPC UA node '{display}' is not local to the session.");
        var id = ExpandedNodeId.ToNodeId(expanded, namespaceUris, false);
        if (id.IsNull) throw new InvalidDataException($"OPC UA node '{display}' cannot be resolved in the session namespace table.");
        return id;
    }

    internal static ControllerTelemetry Convert(IReadOnlyList<DataValue> values) => Convert(values, null);

    internal static ControllerTelemetry Convert(IReadOnlyList<DataValue> values, OpcUaNodeSet? nodes)
    {
        var optional = nodes?.Optional?.Fields.Select(x => x.Field).ToArray() ?? [];
        if (values.Count != 20 + optional.Length) throw new InvalidDataException("OPC UA read did not return the expected number of values.");
        string[] names = ["Communication/Ok", "AMRSystemSimulated/Kinematics/LinearSpeed", "AMRSystemSimulated/Carrier0/Position"];
        for (var i = 0; i < 3; i++)
            if (!StatusCode.IsGood(values[i].StatusCode))
                throw new InvalidDataException($"OPC UA node '{names[i]}' has non-good status {values[i].StatusCode}.");
        if (!values[0].WrappedValue.TryGetValue(out bool connected))
            throw new InvalidDataException("OPC UA node 'Communication/Ok' must be a Boolean.");
        var telemetry = new ControllerTelemetry(ActualLinearVelocity: Float(values[1].WrappedValue.AsBoxedObject(), names[1]),
            LifterActualHeightMm: Float(values[2].WrappedValue.AsBoxedObject(), names[2]), PlcConnected: connected)
        {
            RemoteControl = new ControllerRemoteControlState(
                ReadByte(values[3], "ControlOwner"), ReadBoolean(values[4], "ACAControlAccepted"),
                ReadBoolean(values[5], "ACAControlActive"), ReadBoolean(values[6], "Communication/Ok"),
                ReadBoolean(values[7], "RemoteDriveEnabled"), ReadBoolean(values[8], "SafetyOk"),
                ReadByte(values[9], "AMRSystemRemote/Status/OperationMode"), ReadBoolean(values[10], "RemoteFault")),
            RemoteLinearSpeed = ReadInt16(values[11], "RemoteLinearSpeed"),
            RemoteAngularSpeed = ReadInt16(values[12], "RemoteAngularSpeed"),
            KinematicLimits = new ControllerKinematicLimits(
                ReadLimit(values[13], "AMRSystemRemote/Config/KinematicsLimits/MaxLinearSpeed"), ReadLimit(values[14], "AMRSystemRemote/Config/KinematicsLimits/MaxAngularSpeed"),
                ReadLimit(values[15], "AMRSystemRemote/Config/KinematicsLimits/MaxLinearAcceleration"), ReadLimit(values[16], "AMRSystemRemote/Config/KinematicsLimits/MaxLinearDeceleration"),
                ReadLimit(values[17], "AMRSystemRemote/Config/KinematicsLimits/MaxAngularAcceleration"), ReadLimit(values[18], "AMRSystemRemote/Config/KinematicsLimits/MaxAngularDeceleration")),
            JoystickOk = StatusCode.IsGood(values[19].StatusCode) ? ReadBoolean(values[19], "JoystickCommunication/Ok") : null
        };
        for (var i = 0; i < optional.Length; i++)
            telemetry = ApplyOptional(telemetry, optional[i], values[20 + i]);
        return telemetry;
    }

    // Optional nodes never fail the connection; invalid effective-setpoint flags fail closed.
    private static ControllerTelemetry ApplyOptional(ControllerTelemetry snapshot, OpcUaField field, DataValue value)
    {
        if (!StatusCode.IsGood(value.StatusCode)) return InvalidOptionalValue(snapshot, field);
        try
        {
            return field switch
            {
                OpcUaField.ActualAngularVelocity => snapshot with { ActualAngularVelocity = Float(value.WrappedValue.AsBoxedObject(), field.ToString()) / 10f },
                OpcUaField.RemoteActualLinearSpeed => snapshot with { RemoteActualLinearSpeed = Float(value.WrappedValue.AsBoxedObject(), field.ToString()) },
                OpcUaField.RemoteActualAngularSpeed => snapshot with { RemoteActualAngularSpeed = Float(value.WrappedValue.AsBoxedObject(), field.ToString()) / 10f },
                OpcUaField.RemoteActualXSpeed => snapshot with { RemoteActualXSpeed = Float(value.WrappedValue.AsBoxedObject(), field.ToString()) },
                OpcUaField.RemoteActualYSpeed => snapshot with { RemoteActualYSpeed = Float(value.WrappedValue.AsBoxedObject(), field.ToString()) },
                OpcUaField.RemoteLinearSpeedSetpoint => snapshot with { RemoteLinearSpeedSetpoint = ReadInt32(value, field.ToString()) },
                OpcUaField.RemoteAngularSpeedSetpoint => snapshot with { RemoteAngularSpeedSetpoint = ReadInt32(value, field.ToString()) },
                OpcUaField.RemoteXSpeedSetpoint => snapshot with { RemoteXSpeedSetpoint = ReadInt32(value, field.ToString()) },
                OpcUaField.RemoteYSpeedSetpoint => snapshot with { RemoteYSpeedSetpoint = ReadInt32(value, field.ToString()) },
                OpcUaField.RemoteHasLinearSpeedSetpoint => snapshot with { RemoteHasLinearSpeedSetpoint = ReadBoolean(value, field.ToString()) },
                OpcUaField.RemoteHasAngularSpeedSetpoint => snapshot with { RemoteHasAngularSpeedSetpoint = ReadBoolean(value, field.ToString()) },
                OpcUaField.RemoteHasXSpeedSetpoint => snapshot with { RemoteHasXSpeedSetpoint = ReadBoolean(value, field.ToString()) },
                OpcUaField.RemoteHasYSpeedSetpoint => snapshot with { RemoteHasYSpeedSetpoint = ReadBoolean(value, field.ToString()) },
                OpcUaField.BrandCode => snapshot with { BrandCode = ReadInt16(value, "AMRSystemRemote/Identification/Brand") },
                OpcUaField.Model => snapshot with { Model = ReadString(value, "AMRSystemRemote/Identification/Model") },
                OpcUaField.SerialNumber => snapshot with { SerialNumber = ReadString(value, "AMRSystemRemote/Identification/SerialNumber") },
                OpcUaField.BatterySoc => snapshot with { BatteryPercent = ReadBatterySoc(value) },
                _ => snapshot
            };
        }
        catch (InvalidDataException) { return InvalidOptionalValue(snapshot, field); }
    }

    private static ControllerTelemetry InvalidOptionalValue(ControllerTelemetry snapshot, OpcUaField field)
    {
        if (IsSetpointValidityField(field)) return SetSetpointValidity(snapshot, field, false);
        if (field is OpcUaField.BrandCode or OpcUaField.Model or OpcUaField.SerialNumber or OpcUaField.BatterySoc)
        {
            System.Diagnostics.Trace.TraceWarning("OPC UA metadata '{0}' is unavailable or invalid.", field);
            return field switch
            {
                OpcUaField.BrandCode => snapshot with { BrandCode = null },
                OpcUaField.Model => snapshot with { Model = null },
                OpcUaField.SerialNumber => snapshot with { SerialNumber = null },
                _ => snapshot with { BatteryPercent = null }
            };
        }
        return snapshot;
    }

    private static bool IsSetpointValidityField(OpcUaField field) =>
        field is OpcUaField.RemoteHasLinearSpeedSetpoint or OpcUaField.RemoteHasAngularSpeedSetpoint;

    private static ControllerTelemetry SetSetpointValidity(ControllerTelemetry snapshot, OpcUaField field, bool value) =>
        field == OpcUaField.RemoteHasLinearSpeedSetpoint
            ? snapshot with { RemoteHasLinearSpeedSetpoint = value }
            : snapshot with { RemoteHasAngularSpeedSetpoint = value };

    private static string Describe(DataValue value) => value.WrappedValue.TypeInfo is { } info ? $"{info.BuiltInType}{(info.ValueRank >= 0 ? "[]" : "")}" : "Null";

    private static short ReadInt16(DataValue value, string name)
    {
        if (!StatusCode.IsGood(value.StatusCode)) throw new InvalidDataException($"OPC UA node '{name}' has non-good status {value.StatusCode}.");
        if (!value.WrappedValue.TryGetValue(out short result))
            throw new InvalidDataException($"OPC UA node '{name}' must be an Int16 but has type {Describe(value)}.");
        return result;
    }

    private static short ReadLimit(DataValue value, string name)
    {
        if (!StatusCode.IsGood(value.StatusCode)) throw new InvalidDataException($"OPC UA node '{name}' has non-good status {value.StatusCode}.");
        if (value.WrappedValue.TryGetValue(out short small)) return small;
        if (value.WrappedValue.TryGetValue(out int number) && number is >= short.MinValue and <= short.MaxValue) return (short)number;
        throw new InvalidDataException($"OPC UA node '{name}' must be a DInt within Int16 range but has type {Describe(value)}.");
    }

    private static int ReadInt32(DataValue value, string name)
    {
        if (!StatusCode.IsGood(value.StatusCode)) throw new InvalidDataException($"OPC UA node '{name}' has non-good status {value.StatusCode}.");
        if (!value.WrappedValue.TryGetValue(out int result))
            throw new InvalidDataException($"OPC UA node '{name}' must be an Int32 but has type {Describe(value)}.");
        return result;
    }

    private static string ReadString(DataValue value, string name)
    {
        if (!StatusCode.IsGood(value.StatusCode)) throw new InvalidDataException($"OPC UA node '{name}' has non-good status {value.StatusCode}.");
        if (!value.WrappedValue.TryGetValue(out string? result))
            throw new InvalidDataException($"OPC UA node '{name}' must be a String but has type {Describe(value)}.");
        return result;
    }

    private static double ReadBatterySoc(DataValue value)
    {
        var soc = ReadInt16(value, "AMRSystemRemote/Battery/SOC");
        if (soc is < 0 or > 100)
            throw new InvalidDataException("OPC UA node 'AMRSystemRemote/Battery/SOC' must be between 0 and 100 percent.");
        return soc;
    }

    private static bool ReadBoolean(DataValue value, string name)
    {
        if (!StatusCode.IsGood(value.StatusCode)) throw new InvalidDataException($"OPC UA node '{name}' has non-good status {value.StatusCode}.");
        if (!value.WrappedValue.TryGetValue(out bool result))
            throw new InvalidDataException($"OPC UA node '{name}' must be a Boolean but has type {Describe(value)}.");
        return result;
    }

    private static byte ReadByte(DataValue value, string name)
    {
        if (!StatusCode.IsGood(value.StatusCode)) throw new InvalidDataException($"OPC UA node '{name}' has non-good status {value.StatusCode}.");
        if (!value.WrappedValue.TryGetValue(out byte result))
            throw new InvalidDataException($"OPC UA node '{name}' must be a Byte but has type {Describe(value)}.");
        return result;
    }

    internal static ControllerTelemetry Apply(ControllerTelemetry snapshot, OpcUaField field, DataValue value)
    {
        if (field >= OpcUaField.ActualAngularVelocity) return ApplyOptional(snapshot, field, value);
        if (!StatusCode.IsGood(value.StatusCode)) throw new InvalidDataException($"OPC UA node '{field}' has non-good status.");
        if (field == OpcUaField.SimulationCommunicationOk)
        {
            if (!value.WrappedValue.TryGetValue(out bool connected)) throw new InvalidDataException("OPC UA node 'Communication/Ok' must be a Boolean.");
            return snapshot with { PlcConnected = connected };
        }
        if (field == OpcUaField.ActualLinearVelocity || field == OpcUaField.LifterActualHeight)
        {
            var number = Float(value.WrappedValue.AsBoxedObject(), field.ToString());
            return field == OpcUaField.ActualLinearVelocity ? snapshot with { ActualLinearVelocity = number } : snapshot with { LifterActualHeightMm = number };
        }
        if (field == OpcUaField.RemoteLinearSpeed)
            return snapshot with { RemoteLinearSpeed = ReadInt16(value, field.ToString()) };
        if (field == OpcUaField.RemoteAngularSpeed)
            return snapshot with { RemoteAngularSpeed = ReadInt16(value, field.ToString()) };
        if (field == OpcUaField.JoystickOk)
            return snapshot with { JoystickOk = ReadBoolean(value, field.ToString()) };
        if (field is >= OpcUaField.MaxLinearSpeed and <= OpcUaField.MaxAngularDeceleration)
        {
            var number = ReadLimit(value, $"AMRSystemRemote/Config/KinematicsLimits/{field}");
            var limits = snapshot.KinematicLimits ?? new ControllerKinematicLimits();
            limits = field switch
            {
                OpcUaField.MaxLinearSpeed => limits with { MaxLinearSpeed = number },
                OpcUaField.MaxAngularSpeed => limits with { MaxAngularSpeed = number },
                OpcUaField.MaxLinearAcceleration => limits with { MaxLinearAcceleration = number },
                OpcUaField.MaxLinearDeceleration => limits with { MaxLinearDeceleration = number },
                OpcUaField.MaxAngularAcceleration => limits with { MaxAngularAcceleration = number },
                OpcUaField.MaxAngularDeceleration => limits with { MaxAngularDeceleration = number },
                _ => throw new InvalidDataException($"Unknown OPC UA field '{field}'.")
            };
            return snapshot with { KinematicLimits = limits };
        }
        var remote = snapshot.RemoteControl ?? new ControllerRemoteControlState(0, false, false, false, false, false, 0, false);
        remote = field switch
        {
            OpcUaField.ControlOwner => remote with { ControlOwner = ReadByte(value, field.ToString()) },
            OpcUaField.ACAControlAccepted => remote with { ACAControlAccepted = ReadBoolean(value, field.ToString()) },
            OpcUaField.ACAControlActive => remote with { ACAControlActive = ReadBoolean(value, field.ToString()) },
            OpcUaField.CommunicationOk => remote with { CommunicationOk = ReadBoolean(value, field.ToString()) },
            OpcUaField.RemoteDriveEnabled => remote with { RemoteDriveEnabled = ReadBoolean(value, field.ToString()) },
            OpcUaField.SafetyOk => remote with { SafetyOk = ReadBoolean(value, field.ToString()) },
            OpcUaField.OperatingMode => remote with { OperatingMode = ReadByte(value, field.ToString()) },
            OpcUaField.RemoteFault => remote with { RemoteFault = ReadBoolean(value, field.ToString()) },
            _ => throw new InvalidDataException($"Unknown OPC UA field '{field}'.")
        };
        return snapshot with { RemoteControl = remote };
    }

    private static float Float(object? value, string name)
    {
        double number = value switch
        {
            sbyte v => v, byte v => v, short v => v, ushort v => v, int v => v, uint v => v,
            long v => v, ulong v => v, float v => v, double v => v, decimal v => (double)v,
            _ => throw new InvalidDataException($"OPC UA node '{name}' must be numeric.")
        };
        if (!double.IsFinite(number) || number > float.MaxValue || number < -float.MaxValue)
            throw new InvalidDataException($"OPC UA node '{name}' is outside the finite Float range.");
        return (float)number;
    }
}

internal sealed class SdkOpcUaSession : IOpcUaSession
{
    private readonly ISession _session;
    private readonly byte[]? _passwordBytes;
    private readonly object _healthSync = new();
    private Action? _lost;
    private bool _healthLost, _closed;
    internal SdkOpcUaSession(ISession session, byte[]? passwordBytes)
    {
        _session = session; _passwordBytes = passwordBytes;
        _session.KeepAlive += OnKeepAlive;
    }
    public NamespaceTable NamespaceUris => _session.NamespaceUris;
    public event Action? Lost
    {
        add
        {
            bool lost;
            lock (_healthSync) { _lost += value; lost = _healthLost && !_closed; }
            if (lost) value?.Invoke();
        }
        remove { lock (_healthSync) _lost -= value; }
    }

    private void OnKeepAlive(ISession session, KeepAliveEventArgs e)
    {
        if (!ServiceResult.IsBad(e.Status)) return;
        Action? lost;
        lock (_healthSync)
        {
            if (_closed || _healthLost) return;
            _healthLost = true;
            lost = _lost;
        }
        try { lost?.Invoke(); }
        catch { System.Diagnostics.Trace.TraceWarning("OPC UA keepalive callback failed."); }
    }

    internal static ApplicationConfiguration CreateConfiguration(ITelemetryContext telemetry, int milliseconds, bool allowUntrustedDevelopmentCertificate = false)
    {
        var pki = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AMRControlApp", "pki");
        return new ApplicationConfiguration(telemetry)
        {
            ApplicationName = "AMRControlApp",
            ApplicationUri = "urn:AMRControlApp:OpcUaClient",
            ApplicationType = ApplicationType.Client,
            SecurityConfiguration = new SecurityConfiguration
            {
                // TODO: Remove temporary trust bypass before enabling production OPC UA connections.
                AutoAcceptUntrustedCertificates = allowUntrustedDevelopmentCertificate,
                ApplicationCertificate = new CertificateIdentifier { StoreType = "Directory", StorePath = Path.Combine(pki, "own") },
                TrustedIssuerCertificates = new CertificateTrustList { StoreType = "Directory", StorePath = Path.Combine(pki, "issuer") },
                TrustedPeerCertificates = new CertificateTrustList { StoreType = "Directory", StorePath = Path.Combine(pki, "trusted") },
                RejectedCertificateStore = new CertificateStoreIdentifier { StoreType = "Directory", StorePath = Path.Combine(pki, "rejected") }
            },
            TransportConfigurations = [],
            TransportQuotas = new TransportQuotas { OperationTimeout = milliseconds },
            ClientConfiguration = new ClientConfiguration { DefaultSessionTimeout = 60000 }
        };
    }

    internal static async Task<IOpcUaSession> OpenAsync(ConnectionSettings settings, CancellationToken token)
    {
        var milliseconds = (int)Math.Clamp(Math.Ceiling(settings.OpcUaConnectionTimeout.TotalMilliseconds), 1, int.MaxValue);
        var telemetry = DefaultTelemetry.Create(_ => { });
        var config = CreateConfiguration(telemetry, milliseconds, settings.OpcUaAllowUnsecuredEndpoint);
        await config.ValidateAsync(ApplicationType.Client, token);
        var endpoint = await CoreClientUtils.SelectEndpointAsync(config, settings.OpcUaEndpointUrl!, false, milliseconds, telemetry, token) ?? throw new InvalidOperationException("No OPC UA endpoint was discovered.");
        if (endpoint.SecurityMode != MessageSecurityMode.None || endpoint.SecurityPolicyUri != SecurityPolicies.None)
            throw new NotSupportedException("Only OPC UA endpoints with SecurityMode None and SecurityPolicy None are supported; no insecure fallback is performed.");
        var endpointConfig = EndpointConfiguration.Create(config);
        endpointConfig.OperationTimeout = milliseconds;
        var configured = new ConfiguredEndpoint(null, endpoint, endpointConfig);
        IUserIdentity identity;
        byte[]? bytes = null;
        if (string.IsNullOrEmpty(settings.OpcUaUsername)) identity = new UserIdentity();
        else
        {
            bytes = Encoding.UTF8.GetBytes(settings.OpcUaPassword ?? string.Empty);
            identity = new UserIdentity(settings.OpcUaUsername, bytes);
        }
        // Never refresh the selected endpoint: the SDK must use the endpoint we checked.
        try
        {
            var session = await new DefaultSessionFactory(telemetry).CreateAsync(config, configured, false, "AMRControlApp", 60000, identity, default, token);
            return new SdkOpcUaSession(session, bytes);
        }
        catch
        {
            if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
            throw;
        }
    }

    public async Task<IReadOnlyList<ReferenceDescription>> BrowseAsync(NodeId node, CancellationToken token)
    {
        var browser = new Browser(_session, new BrowserOptions
        {
            BrowseDirection = BrowseDirection.Forward,
            ReferenceTypeId = ReferenceTypeIds.HierarchicalReferences,
            IncludeSubtypes = true,
            ResultMask = (uint)BrowseResultMask.All
        }) { ContinueUntilDone = true };
        var references = await browser.BrowseAsync(node, token);
        return (ReferenceDescription[]?)references ?? [];
    }

    public async Task<IReadOnlyList<DataValue>> ReadAsync(OpcUaNodeSet nodes, CancellationToken token)
    {
        ReadValueId[] request = nodes.Fields.Select(field => new ReadValueId
        { NodeId = field.Node, AttributeId = Attributes.Value }).ToArray();
        var result = await _session.ReadAsync(null, 0, TimestampsToReturn.Neither, request, token);
        if (result.ResponseHeader is null || !StatusCode.IsGood(result.ResponseHeader.ServiceResult))
            throw new InvalidDataException("OPC UA read returned a non-good service status.");
        return (DataValue[]?)result.Results ?? [];
    }

    public async Task<DataValue> ReadCommandValueAsync(NodeId node, CancellationToken token)
    {
        ReadValueId[] request = [new() { NodeId = node, AttributeId = Attributes.Value }];
        var result = await _session.ReadAsync(null, 0, TimestampsToReturn.Neither, request, token);
        var values = (DataValue[]?)result.Results;
        if (result.ResponseHeader is null || !StatusCode.IsGood(result.ResponseHeader.ServiceResult) || values is null || values.Length != 1)
            throw new InvalidDataException("OPC UA joystick command read failed.");
        return values[0];
    }

    public Task WriteCommandValueAsync(NodeId node, Variant value, CancellationToken token) =>
        WriteValueAsync(node, value, "joystick command", token);

    public Task WriteHeartbeatAsync(NodeId node, int value, CancellationToken token) =>
        WriteValueAsync(node, Variant.From(value), "Communication/Heartbeat", token);

    public Task WriteControlRequestAsync(NodeId node, bool value, CancellationToken token) =>
        WriteValueAsync(node, Variant.From(value), "ACAControlRequest", token);

    private async Task WriteValueAsync(NodeId node, Variant value, string name, CancellationToken token)
    {
        WriteValue[] request = [new() { NodeId = node, AttributeId = Attributes.Value, Value = new DataValue(value) }];
        var result = await _session.WriteAsync(null, request, token);
        if (result.ResponseHeader is null || !StatusCode.IsGood(result.ResponseHeader.ServiceResult))
            throw new InvalidDataException($"OPC UA {name} write returned a non-good service status.");
        var statuses = (StatusCode[]?)result.Results;
        if (statuses is null || statuses.Length != 1)
            throw new InvalidDataException($"OPC UA {name} write returned an invalid result count.");
        if (!StatusCode.IsGood(statuses[0]))
            throw new ServiceResultException(statuses[0], $"OPC UA {name} write failed.");
    }

    public Task<IOpcUaSubscription> SubscribeAsync(OpcUaNodeSet nodes, ConnectionSettings settings,
        Action<OpcUaField, DataValue> changed, Action lost, CancellationToken token) =>
        SdkOpcUaSubscription.CreateAsync(_session, nodes, settings, changed, lost, token);

    public async ValueTask DisposeAsync()
    {
        lock (_healthSync) { _closed = true; _lost = null; }
        _session.KeepAlive -= OnKeepAlive;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try { await _session.CloseAsync(1000, true, timeout.Token); }
        finally
        {
            try { _session.Dispose(); }
            finally { if (_passwordBytes is not null) CryptographicOperations.ZeroMemory(_passwordBytes); }
        }
    }
}


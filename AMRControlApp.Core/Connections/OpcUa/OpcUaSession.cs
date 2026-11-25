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
    Task<IOpcUaSubscription> SubscribeAsync(OpcUaNodeSet nodes, ConnectionSettings settings, Action<OpcUaField, DataValue> changed, Action lost, CancellationToken token);
}

internal sealed record OpcUaNodeSet(NodeId Connected, NodeId ActualLinearVelocity, NodeId LifterActualHeight);

internal static class OpcUaMapping
{
    private static readonly NodeId Root = new("ServerInterfaces", 3);

    internal static async Task<OpcUaNodeSet> ResolveAsync(IOpcUaSession session, CancellationToken token)
    {
        var rootChildren = await session.BrowseAsync(Root, token);
        var simulation = Find(rootChildren, "AMRSimulation", session.NamespaceUris);
        var children = await session.BrowseAsync(simulation, token);
        return new(Find(children, "Connected", session.NamespaceUris),
            Find(children, "ActualLinearVelocity", session.NamespaceUris),
            Find(children, "LifterActualHeight", session.NamespaceUris));
    }

    private static NodeId Find(IReadOnlyList<ReferenceDescription> children, string name, NamespaceTable namespaceUris)
    {
        var matches = children.Where(x => x.BrowseName.Name == name).ToArray();
        if (matches.Length == 0) throw new InvalidDataException($"OPC UA required node '{name}' was not found.");
        if (matches.Length != 1) throw new InvalidDataException($"OPC UA node '{name}' is ambiguous.");
        var expanded = matches[0].NodeId;
        if (expanded.ServerIndex != 0) throw new InvalidDataException($"OPC UA node '{name}' is not local to the session.");
        var id = ExpandedNodeId.ToNodeId(expanded, namespaceUris, false);
        if (id.IsNull) throw new InvalidDataException($"OPC UA node '{name}' cannot be resolved in the session namespace table.");
        return id;
    }

    internal static ControllerTelemetry Convert(IReadOnlyList<DataValue> values)
    {
        if (values.Count != 3) throw new InvalidDataException("OPC UA read did not return three values.");
        string[] names = ["Connected", "ActualLinearVelocity", "LifterActualHeight"];
        for (var i = 0; i < 3; i++)
            if (!StatusCode.IsGood(values[i].StatusCode))
                throw new InvalidDataException($"OPC UA node '{names[i]}' has non-good status {values[i].StatusCode}.");
        if (!values[0].WrappedValue.TryGetValue(out bool connected))
            throw new InvalidDataException("OPC UA node 'Connected' must be a Boolean.");
        return new ControllerTelemetry(ActualLinearVelocity: Float(values[1].WrappedValue.AsBoxedObject(), names[1]),
            LifterActualHeightMm: Float(values[2].WrappedValue.AsBoxedObject(), names[2]), PlcConnected: connected);
    }

    internal static ControllerTelemetry Apply(ControllerTelemetry snapshot, OpcUaField field, DataValue value)
    {
        if (!StatusCode.IsGood(value.StatusCode)) throw new InvalidDataException($"OPC UA node '{field}' has non-good status.");
        if (field == OpcUaField.Connected)
        {
            if (!value.WrappedValue.TryGetValue(out bool connected)) throw new InvalidDataException("OPC UA node 'Connected' must be a Boolean.");
            return snapshot with { PlcConnected = connected };
        }
        var number = Float(value.WrappedValue.AsBoxedObject(), field.ToString());
        return field == OpcUaField.ActualLinearVelocity ? snapshot with { ActualLinearVelocity = number } : snapshot with { LifterActualHeightMm = number };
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
        ReadValueId[] request = [new() { NodeId = nodes.Connected, AttributeId = Attributes.Value },
            new() { NodeId = nodes.ActualLinearVelocity, AttributeId = Attributes.Value },
            new() { NodeId = nodes.LifterActualHeight, AttributeId = Attributes.Value }];
        var result = await _session.ReadAsync(null, 0, TimestampsToReturn.Neither, request, token);
        if (result.ResponseHeader is null || !StatusCode.IsGood(result.ResponseHeader.ServiceResult))
            throw new InvalidDataException("OPC UA read returned a non-good service status.");
        return (DataValue[]?)result.Results ?? [];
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


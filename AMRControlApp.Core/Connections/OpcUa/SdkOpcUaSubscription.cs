using KionController.Core.Services;
using Opc.Ua;
using Opc.Ua.Client;

namespace KionController.Core.Connections.OpcUa;

internal enum OpcUaField { Connected, ActualLinearVelocity, LifterActualHeight }

internal interface IOpcUaSubscription : IAsyncDisposable { }

internal sealed class SdkOpcUaSubscription : IOpcUaSubscription
{
    private readonly ISession _session;
    private readonly Subscription _subscription;
    private readonly List<MonitoredItem> _items = [];
    private readonly Action<OpcUaField, DataValue> _changed;
    private int _closed;

    private SdkOpcUaSubscription(ISession session, ConnectionSettings settings, Action<OpcUaField, DataValue> changed)
    {
        _session = session;
        _changed = changed;
#pragma warning disable CS0618 // The SDK classic subscription API requires its session template.
        _subscription = CreateSubscription(session.DefaultSubscription, settings);
#pragma warning restore CS0618
    }

    internal static Subscription CreateSubscription(Subscription template, ConnectionSettings settings) => new(template, false)
    {
        PublishingInterval = checked((int)Math.Ceiling(settings.OpcUaPublishingInterval.TotalMilliseconds))
    };

    internal static async Task<IOpcUaSubscription> CreateAsync(ISession session, OpcUaNodeSet nodes,
        ConnectionSettings settings, Action<OpcUaField, DataValue> changed, CancellationToken token)
    {
        var result = new SdkOpcUaSubscription(session, settings, changed);
        try
        {
            if (!session.AddSubscription(result._subscription)) throw new InvalidOperationException("Could not add OPC UA subscription.");
            foreach (var item in CreateItems(result._subscription, nodes, settings))
            {
                item.Notification += result.OnNotification;
                result._items.Add(item);
                result._subscription.AddItem(item);
            }
            await result._subscription.CreateAsync(token);
            foreach (var item in result._items)
                if (!item.Status.Created || !ServiceResult.IsGood(item.Status.Error))
                    throw new InvalidDataException($"OPC UA monitored item '{item.Handle}' could not be created.");
            return result;
        }
        catch { await result.DisposeAsync(); throw; }
    }

    internal static IReadOnlyList<MonitoredItem> CreateItems(Subscription subscription, OpcUaNodeSet nodes, ConnectionSettings settings)
    {
        return new[] { (OpcUaField.Connected, nodes.Connected),
            (OpcUaField.ActualLinearVelocity, nodes.ActualLinearVelocity), (OpcUaField.LifterActualHeight, nodes.LifterActualHeight) }
            .Select(pair => new MonitoredItem(subscription.DefaultItem, false, false)
            {
                StartNodeId = pair.Item2, AttributeId = Attributes.Value,
                SamplingInterval = checked((int)Math.Ceiling(settings.OpcUaSamplingInterval.TotalMilliseconds)),
                QueueSize = settings.OpcUaQueueSize, DiscardOldest = settings.OpcUaDiscardOldest,
                Handle = pair.Item1
            }).ToArray();
    }

    private void OnNotification(MonitoredItem item, MonitoredItemNotificationEventArgs e)
    {
        try
        {
            foreach (var value in item.DequeueValues())
                if (Volatile.Read(ref _closed) == 0 && item.Handle is OpcUaField field) _changed(field, value);
        }
        catch { System.Diagnostics.Trace.TraceWarning("OPC UA data change callback failed."); }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        foreach (var item in _items) item.Notification -= OnNotification;
        try
        {
            if (_subscription.Created)
            {
                _subscription.RemoveItems(_items);
                try { await _subscription.ApplyChangesAsync(CancellationToken.None); }
                finally { await _subscription.DeleteAsync(true, CancellationToken.None); }
            }
        }
        finally
        {
            try { await _session.RemoveSubscriptionAsync(_subscription, CancellationToken.None); }
            finally { _subscription.Dispose(); }
        }
    }
}

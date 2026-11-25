using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using KionController.Core.Protocol;

namespace KionController.Core.Transport;

public sealed class TlsTcpTransport : IAsyncDisposable
{
    private TcpClient? _tcp;
    private SslStream? _ssl;

    /// <summary>
    /// Requires a connected TCP client and an authenticated TLS or usable plain stream.
    /// TcpClient.Connected does not detect remote disconnection; reception or a watchdog does.
    /// </summary>
    public bool IsConnected
    {
        get
        {
            var tcp = _tcp;
            var ssl = _ssl;
            var plain = _plain;
            try
            {
                return tcp?.Connected == true &&
                    (ssl is not null ? ssl.IsAuthenticated && ssl.CanRead && ssl.CanWrite
                        : plain is not null && plain.CanRead && plain.CanWrite);
            }
            catch (ObjectDisposedException) { return false; }
        }
    }

    /// <param name="useTls">False only for lab/testing networks.</param>
    /// <param name="pinnedThumbprint">SHA-256 thumbprint (hex) of the PLC certificate. If null, default validation is used.</param>
    public async Task ConnectAsync(string host, int port, bool useTls, string? pinnedThumbprint, CancellationToken ct)
    {
        await DisposeAsync();
        try
        {
            _tcp = new TcpClient { NoDelay = true };
            await _tcp.ConnectAsync(host, port, ct);

            var net = _tcp.GetStream();
            if (!useTls)
            {
                _plain = net;
                return;
            }

            _ssl = new SslStream(net, false, (_, cert, _, errors) =>
            {
                if (string.IsNullOrWhiteSpace(pinnedThumbprint)) return errors == SslPolicyErrors.None;
                if (cert is null) return false;
                var hash = Convert.ToHexString(SHA256.HashData(cert.GetRawCertData()));
                return string.Equals(hash, pinnedThumbprint.Replace(":", "").Replace(" ", ""), StringComparison.OrdinalIgnoreCase);
            });

            await _ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
            }, ct);
        }
        catch
        {
            try { await DisposeAsync(); }
            catch (Exception cleanupError) { System.Diagnostics.Trace.TraceError("TCP cleanup failed: {0}", cleanupError); }
            throw;
        }
    }

    private Stream? _plain;
    private Stream Stream => (Stream?)_ssl ?? _plain ?? throw new InvalidOperationException("Not connected");

    public async Task SendAsync(AgvFrame frame, CancellationToken ct)
    {
        var buf = new byte[FrameCodec.FrameSize];
        FrameCodec.Encode(frame, buf);
        await Stream.WriteAsync(buf, ct);
        await Stream.FlushAsync(ct);
    }

    /// <summary>Returns null if the remote side closed the connection.</summary>
    public async Task<AgvFrame?> ReceiveAsync(CancellationToken ct)
    {
        var buf = new byte[FrameCodec.FrameSize];
        int read = 0;
        while (read < buf.Length)
        {
            int n = await Stream.ReadAsync(buf.AsMemory(read), ct);
            if (n == 0) return null;
            read += n;
        }
        return FrameCodec.TryDecode(buf, out var f) ? f : throw new InvalidDataException("Invalid frame");
    }

    public async ValueTask DisposeAsync()
    {
        var ssl = Interlocked.Exchange(ref _ssl, null);
        var plain = Interlocked.Exchange(ref _plain, null);
        var tcp = Interlocked.Exchange(ref _tcp, null);
        try
        {
            if (ssl is not null) await ssl.DisposeAsync();
        }
        finally
        {
            try
            {
                if (plain is not null) await plain.DisposeAsync();
            }
            finally { tcp?.Dispose(); }
        }
    }
}

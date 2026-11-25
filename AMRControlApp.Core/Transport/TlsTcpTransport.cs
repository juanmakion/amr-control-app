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

    public bool IsConnected => _tcp?.Connected == true && _ssl is not null;

    /// <param name="useTls">False only for lab/testing networks.</param>
    /// <param name="pinnedThumbprint">SHA-256 thumbprint (hex) of the PLC certificate. If null, default validation is used.</param>
    public async Task ConnectAsync(string host, int port, bool useTls, string? pinnedThumbprint, CancellationToken ct)
    {
        _tcp = new TcpClient { NoDelay = true };
        await _tcp.ConnectAsync(host, port, ct);

        var net = _tcp.GetStream();
        if (!useTls)
        {
            _ssl = null;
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
        if (_ssl is not null) await _ssl.DisposeAsync();
        if (_plain is not null) await _plain.DisposeAsync();
        _tcp?.Dispose();
        _ssl = null; _plain = null; _tcp = null;
    }
}

using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using KionController.Core.Connections;
using KionController.Core.Connections.Tcp;
using KionController.Core.Protocol;
using KionController.Core.Services;

namespace KionController.Core.Tests;

public class TcpControllerConnectionTests
{
    [Fact]
    public async Task Plain_tcp_service_sends_immediate_emergency_stop()
    {
        using var listener = StartListener(out var port);
        await using var service = new ControllerService();
        var connecting = service.ConnectAsync(new ConnectionSettings("127.0.0.1", port, false));
        using var server = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await connecting.WaitAsync(TimeSpan.FromSeconds(5));
        service.SetMove(500, -250);
        await service.EmergencyStopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        AgvFrame frame;
        do { frame = await ReadFrameAsync(server.GetStream()); } while ((frame.Flags & (ushort)CommandFlags.EStop) == 0);
        Assert.Equal(FrameType.Command, frame.Type);
        Assert.Equal((short)0, frame.A);
        Assert.Equal((short)0, frame.B);
        Assert.Equal(0, frame.Flags & (ushort)CommandFlags.Enable);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Pin_handshake_accepts_or_rejects(bool accepted)
    {
        using var listener = StartListener(out var port);
        await using var connection = new TcpControllerConnection(new ConnectionSettings("127.0.0.1", port, false) { Pin = "4711" });
        var connecting = connection.ConnectAsync();
        using var server = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var stream = server.GetStream();
        var auth = await ReadFrameAsync(stream);
        Assert.Equal(FrameType.Auth, auth.Type);
        Assert.Equal(4711, auth.TimestampMs);
        await WriteFrameAsync(stream, new AgvFrame(FrameType.Status, 9, 10, 0, 0, 0));
        await WriteFrameAsync(stream, AuthFrames.CreateResult(accepted));
        if (accepted)
        {
            await connecting.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(connection.IsConnected);
            Assert.Equal(ControllerConnectionState.Connected, connection.State);
        }
        else
        {
            var error = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => connecting.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal("Incorrect PIN.", error.Message);
            Assert.False(connection.IsConnected);
        }
    }

    [Fact]
    public async Task Maps_commands_and_incoming_frames_without_changing_wire_protocol()
    {
        using var listener = StartListener(out var port);
        await using var connection = new TcpControllerConnection(new ConnectionSettings("127.0.0.1", port, false));
        var connecting = connection.ConnectAsync();
        using var server = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await connecting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(connection.IsConnected);
        var stream = server.GetStream();
        await connection.SendCommandAsync(new DriveCommand(450, -300, false, true, true, 42));
        var command = await ReadFrameAsync(stream);
        Assert.Equal(FrameType.Command, command.Type);
        Assert.Equal((uint)42, command.Seq);
        Assert.Equal((short)450, command.A);
        Assert.Equal((short)-300, command.B);
        Assert.Equal((ushort)(CommandFlags.Reset | CommandFlags.Enable), command.Flags);

        await WriteFrameAsync(stream, new AgvFrame(FrameType.Status, 17, 987654, 300, -20, (ushort)(StatusFlags.Ready | StatusFlags.Fault | StatusFlags.Enabled)));
        var status = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Null(status.BatteryPercent);
        Assert.NotNull(status.Status);
        Assert.Equal((short)300, status.Status.ActualSpeed);
        Assert.Equal((short)-20, status.Status.ActualRotation);
        Assert.Equal(ControllerStatusFlags.Ready | ControllerStatusFlags.Fault | ControllerStatusFlags.Enabled, status.Status.Flags);
        Assert.Equal((uint)17, status.Status.Sequence);
        Assert.Equal(987654, status.Status.TimestampMs);

        await WriteFrameAsync(stream, new AgvTelemetry(72.5, AgvErrors.LowBattery | AgvErrors.AgvFault).ToFrame(2));
        var telemetry = Assert.IsType<ControllerTelemetry>(await connection.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(72.5, telemetry.BatteryPercent);
        Assert.Equal(ControllerErrors.LowBattery | ControllerErrors.AgvFault, telemetry.Errors);
        Assert.Null(telemetry.Status);
        Assert.Equal(new[] { "AGV fault", "Low battery" }, telemetry.ActiveErrorTexts());

        await WriteFrameAsync(stream, new AgvIdentity("AGV-0042").ToFrame());
        var identity = Assert.IsType<ControllerIdentity>(await connection.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("AGV-0042", identity.Plate);
        server.Close();
        Assert.Null(await connection.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(ControllerConnectionState.Lost, connection.State);
    }

    [Fact]
    public async Task Tls_connection_accepts_pinned_certificate_and_sends_commands()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var selfSigned = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var cert = X509CertificateLoader.LoadPkcs12(selfSigned.Export(X509ContentType.Pfx), null);
        var thumbprint = Convert.ToHexString(SHA256.HashData(cert.RawData));
        using var listener = StartListener(out var port);
        await using var connection = new TcpControllerConnection(new ConnectionSettings("127.0.0.1", port, true, thumbprint));
        var connecting = connection.ConnectAsync();
        using var server = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await using var ssl = new SslStream(server.GetStream());
        await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = cert, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 }).WaitAsync(TimeSpan.FromSeconds(5));
        await connecting.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(connection.IsConnected);
        await connection.SendCommandAsync(new DriveCommand(12, -34, false, false, true, 7));
        var frame = await ReadFrameAsync(ssl);
        Assert.Equal(FrameType.Command, frame.Type);
        Assert.Equal((uint)7, frame.Seq);
        Assert.Equal((short)12, frame.A);
        Assert.Equal((short)-34, frame.B);
    }

    private static TcpListener StartListener(out int port)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        port = ((IPEndPoint)listener.LocalEndpoint).Port;
        return listener;
    }

    private static async Task<AgvFrame> ReadFrameAsync(Stream stream)
    {
        var bytes = new byte[FrameCodec.FrameSize];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await stream.ReadExactlyAsync(bytes, timeout.Token);
        Assert.True(FrameCodec.TryDecode(bytes, out var frame));
        return frame;
    }

    private static async Task WriteFrameAsync(Stream stream, AgvFrame frame)
    {
        var bytes = new byte[FrameCodec.FrameSize];
        FrameCodec.Encode(frame, bytes);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await stream.WriteAsync(bytes, timeout.Token);
        await stream.FlushAsync(timeout.Token);
    }
}

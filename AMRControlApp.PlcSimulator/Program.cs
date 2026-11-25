using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using KionController.Core.Protocol;

// PLC simulator for AMRControlApp (protocol v1). Mirrors the logic of Plc/FB_AgvRemote.scl.
// Usage: AMRControlApp.PlcSimulator [port] [--no-tls]
// Keys: P = toggle PLC safety circuit (hardware E-Stop), F = toggle AGV fault, Q = quit

int port = args.Select(a => int.TryParse(a, out var p) ? p : 0).FirstOrDefault(p => p > 0, 5840);
bool useTls = !args.Contains("--no-tls");
string? requiredPin = args.Contains("--no-pin") ? null : args.FirstOrDefault(a => a.StartsWith("--pin="))?[6..] ?? "1234";

var sim = new PlcState(requiredPin);
string plate = args.FirstOrDefault(a => a.StartsWith("--plate="))?[8..] ?? "AGV-0042";
Console.WriteLine(requiredPin is null ? "PIN check DISABLED (test only)." : $"PIN required: {requiredPin} (change with --pin=XXXX, disable with --no-pin)");
X509Certificate2? cert = null;

if (useTls)
{
    cert = CreateCertificate();
    Console.WriteLine($"TLS enabled. Certificate SHA-256 thumbprint (use it for pinning):\n  {Convert.ToHexString(SHA256.HashData(cert.RawData))}");
}
else
{
    Console.WriteLine("TLS DISABLED (test only).");
}

var listener = new TcpListener(IPAddress.Any, port);
listener.Start();
Console.WriteLine($"Listening on port {port}. Keys: P = safety circuit, F = AGV fault, Q = quit");

using var cts = new CancellationTokenSource();
var acceptTask = AcceptLoopAsync(cts.Token);
var uiTask = Task.Run(() => UiLoop(cts));
await Task.WhenAny(uiTask, acceptTask);
cts.Cancel();
listener.Stop();
return;

async Task AcceptLoopAsync(CancellationToken ct)
{
    int active = 0;
    while (!ct.IsCancellationRequested)
    {
        TcpClient client;
        try { client = await listener.AcceptTcpClientAsync(ct); }
        catch { return; }

        // Single controlling user: refuse any other connection while one is active.
        if (Interlocked.CompareExchange(ref active, 1, 0) != 0)
        {
            Console.WriteLine($"\nRejected second client {client.Client.RemoteEndPoint}");
            client.Dispose();
            continue;
        }

        _ = Task.Run(async () =>
        {
            try { await HandleClientAsync(client, ct); }
            catch (Exception ex) { Console.WriteLine($"\nSession ended: {ex.Message}"); }
            finally
            {
                client.Dispose();
                sim.OnDisconnect();
                Interlocked.Exchange(ref active, 0);
            }
        }, ct);
    }
}

async Task HandleClientAsync(TcpClient client, CancellationToken ct)
{
    client.NoDelay = true;
    Console.WriteLine($"\nClient connected: {client.Client.RemoteEndPoint}");
    sim.OnConnect();

    Stream stream = client.GetStream();
    if (useTls)
    {
        var ssl = new SslStream(stream, false);
        await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificate = cert,
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
        }, ct);
        stream = ssl;
    }

    using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
    var send = SendLoopAsync(stream, sessionCts.Token);
    var recv = ReceiveLoopAsync(stream, sessionCts.Token);
    await Task.WhenAny(send, recv);
    sessionCts.Cancel();
    await Task.WhenAll(Quiet(send), Quiet(recv));
}

static async Task Quiet(Task t) { try { await t; } catch { } }

async Task ReceiveLoopAsync(Stream stream, CancellationToken ct)
{
    var buf = new byte[FrameCodec.FrameSize];
    while (!ct.IsCancellationRequested)
    {
        int read = 0;
        while (read < buf.Length)
        {
            int n = await stream.ReadAsync(buf.AsMemory(read), ct);
            if (n == 0) return;
            read += n;
        }
        if (!FrameCodec.TryDecode(buf, out var f)) { sim.BadFrames++; continue; }
        if (f.Type == FrameType.Command) sim.OnCommand(f);
        else if (f.Type == FrameType.Auth) sim.OnAuth(f);
        else sim.BadFrames++;
    }
}

async Task SendLoopAsync(Stream stream, CancellationToken ct)
{
    using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
    var buf = new byte[FrameCodec.FrameSize];
    int tick = 0;
    uint telemetrySeq = 0;
    while (await timer.WaitForNextTickAsync(ct))
    {
        if (sim.TakeAuthReply() is { } ok)
        {
            FrameCodec.Encode(AuthFrames.CreateResult(ok), buf);
            await stream.WriteAsync(buf, ct);
            await stream.FlushAsync(ct);
            if (!ok) return; // wrong PIN: drop the session
        }

        var status = sim.Step(0.1);
        FrameCodec.Encode(status, buf);
        await stream.WriteAsync(buf, ct);
        await stream.FlushAsync(ct);

        if (tick++ % 5 == 0)
        {
            if (tick % 20 == 1)
            {
                FrameCodec.Encode(new AgvIdentity(plate).ToFrame(), buf);
                await stream.WriteAsync(buf, ct);
            }
            FrameCodec.Encode(sim.Telemetry().ToFrame(++telemetrySeq), buf);
            await stream.WriteAsync(buf, ct);
            await stream.FlushAsync(ct);
        }
        if (sim.SilentFor > TimeSpan.FromSeconds(3)) return; // drop dead client
    }
}

void UiLoop(CancellationTokenSource source)
{
    while (!source.IsCancellationRequested)
    {
        while (Console.KeyAvailable)
        {
            switch (char.ToUpperInvariant(Console.ReadKey(true).KeyChar))
            {
                case 'P': sim.SafetyOk = !sim.SafetyOk; break;
                case 'F': sim.AgvFault = !sim.AgvFault; break;
                case 'B': sim.DrainBattery(10); break;
                case 'Q': source.Cancel(); return;
            }
        }
        Console.Write($"\r{sim.Describe(),-120}");
        Thread.Sleep(100);
    }
}

static X509Certificate2 CreateCertificate()
{
    using var rsa = RSA.Create(2048);
    var req = new CertificateRequest("CN=KION PLC Simulator", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    var san = new SubjectAlternativeNameBuilder();
    san.AddDnsName("localhost");
    san.AddIpAddress(IPAddress.Loopback);
    foreach (var ip in Dns.GetHostAddresses(Dns.GetHostName()).Where(a => a.AddressFamily == AddressFamily.InterNetwork))
        san.AddIpAddress(ip);
    req.CertificateExtensions.Add(san.Build());
    req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
    using var self = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
    return X509CertificateLoader.LoadPkcs12(self.Export(X509ContentType.Pfx), null);
}

/// <summary>Simulated PLC logic (same rules as FB_AgvRemote).</summary>
sealed class PlcState(string? requiredPin)
{
    private bool _authed;
    private bool? _authReply;
    private double _battery = 100;

    private readonly object _lock = new();
    private uint _lastSeq;
    private long _lastFrameTicks;
    private bool _connected;
    private bool _estopLatched;
    private bool _cmdEnable;
    private double _cmdSpeed, _cmdRot, _actSpeed, _actRot;

    public bool SafetyOk { get; set; } = true;
    public bool AgvFault { get; set; }
    public int BadFrames { get; set; }

    public TimeSpan SilentFor => TimeSpan.FromMilliseconds(Environment.TickCount64 - Interlocked.Read(ref _lastFrameTicks));
    private bool WatchdogExpired => !_connected || SilentFor > TimeSpan.FromMilliseconds(500);

    public void OnConnect()
    {
        lock (_lock) { _connected = true; _lastSeq = 0; _estopLatched = false; _authed = requiredPin is null; _authReply = null; }
        Interlocked.Exchange(ref _lastFrameTicks, Environment.TickCount64);
    }

    public void OnDisconnect()
    {
        lock (_lock) { _connected = false; _cmdSpeed = 0; _cmdRot = 0; _cmdEnable = false; }
    }

    public void OnAuth(AgvFrame f)
    {
        lock (_lock)
        {
            bool ok = requiredPin is null || (AuthFrames.TryParsePin(requiredPin, out var expected) && f.TimestampMs == expected);
            _authed = ok;
            _authReply = ok;
        }
    }

    public bool? TakeAuthReply()
    {
        lock (_lock) { var r = _authReply; _authReply = null; return r; }
    }

    public void DrainBattery(double percent)
    {
        lock (_lock) _battery = Math.Max(0, _battery - percent);
    }

    public AgvTelemetry Telemetry()
    {
        lock (_lock)
        {
            var errors = AgvErrors.None;
            if (!SafetyOk) errors |= AgvErrors.SafetyCircuitOpen;
            if (AgvFault) errors |= AgvErrors.AgvFault;
            if (_battery < 20) errors |= AgvErrors.LowBattery;
            if (_connected && WatchdogExpired) errors |= AgvErrors.CommWatchdog;
            return new AgvTelemetry(_battery, errors);
        }
    }

    public void OnCommand(AgvFrame f)
    {
        lock (_lock)
        {
            if (!_authed) { _authReply = false; return; } // PIN not verified: reject and drop the session
            if (f.Seq == _lastSeq) return; // only new sequence numbers count as heartbeat
            _lastSeq = f.Seq;
            Interlocked.Exchange(ref _lastFrameTicks, Environment.TickCount64);

            _cmdSpeed = f.A;
            _cmdRot = f.B;
            if ((f.Flags & (ushort)CommandFlags.EStop) != 0) _estopLatched = true;
            if ((f.Flags & (ushort)CommandFlags.Reset) != 0 && SafetyOk) _estopLatched = false;
            _cmdEnable = (f.Flags & (ushort)CommandFlags.Enable) != 0;
        }
    }

    /// <summary>Advances the simulated AGV and builds the status frame.</summary>
    public AgvFrame Step(double dt)
    {
        lock (_lock)
        {
            bool safe = !(WatchdogExpired || _estopLatched || !SafetyOk || AgvFault);
            double tSpeed = safe && _cmdEnable ? _cmdSpeed : 0;
            double tRot = safe && _cmdEnable ? _cmdRot : 0;

            // Acceleration ramp: 2000 units/s; immediate stop on unsafe condition.
            double maxDelta = 2000 * dt;
            _actSpeed = safe ? Approach(_actSpeed, tSpeed, maxDelta) : 0;
            _actRot = safe ? Approach(_actRot, tRot, maxDelta) : 0;
            _battery = Math.Max(0, _battery - dt * (0.02 + Math.Abs(_actSpeed) / 1000.0 * 0.3));

            ushort flags = 0;
            if (_estopLatched || !SafetyOk) flags |= (ushort)StatusFlags.EStopActive;
            if (!AgvFault && SafetyOk) flags |= (ushort)StatusFlags.Ready;
            if (AgvFault) flags |= (ushort)StatusFlags.Fault;
            if (_cmdEnable && safe) flags |= (ushort)StatusFlags.Enabled;

            return new AgvFrame(FrameType.Status, _lastSeq, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                (short)Math.Round(_actSpeed), (short)Math.Round(_actRot), flags);
        }
    }

    public string Describe()
    {
        lock (_lock)
        {
            return $"{(_connected ? "CONNECTED" : "waiting  ")} seq={_lastSeq} cmd=({_cmdSpeed:0},{_cmdRot:0}) act=({_actSpeed:0},{_actRot:0}) " +
                   $"estop={(_estopLatched ? "LATCHED" : "no")} safety={(SafetyOk ? "OK" : "OPEN")} fault={(AgvFault ? "YES" : "no")} wd={(WatchdogExpired ? "TIMEOUT" : "ok")} bat={_battery:0}% auth={(_authed ? "yes" : "NO")} bad={BadFrames}";
        }
    }

    private static double Approach(double current, double target, double maxDelta) =>
        Math.Abs(target - current) <= maxDelta ? target : current + Math.Sign(target - current) * maxDelta;
}

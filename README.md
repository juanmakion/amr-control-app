# AMRControlApp

## Controller connections

`ControllerService` owns command timing, the status watchdog and reconnection. It creates a new `IControllerConnection` for each session using `IControllerConnectionFactory`. The TCP adapter translates domain commands and updates to and from the existing 24-byte protocol; `IControllerConnection.ReceiveAsync` supplies sequential partial telemetry and identity updates, with null indicating a closed connection. The application uses domain updates, while legacy protocol events remain available temporarily.

TCP remains the default for saved connections without a connection type. The optional PIN is never saved. A TCP session can use TLS with normal certificate validation or a pinned SHA-256 certificate fingerprint; plain TCP is intended only for lab/testing networks. `TcpClient.Connected` alone cannot detect a remote disconnect: reception and the service watchdog perform operational detection.

Commands use the existing -1000 to 1000 scale (tenths of a percent), are sent every 100 ms and restart at zero movement on connection or reconnection. The 500 ms watchdog measures status freshness, not battery-only telemetry. These application mechanisms are not a substitute for an independently engineered safety system.

## OPC UA read-only development connection

Select **OPC UA** on the connection page and enter the endpoint URL (default `opc.tcp://192.168.100.2:4840`) and optional username/password. This iteration requires an explicit **Allow unsecured endpoint and untrusted certificate (development only)** opt-in and supports only an endpoint with no message security. Temporarily, this opt-in also accepts untrusted server certificates without adding them manually to the trust store. Other certificate checks remain enabled; the server may still require a certificate to protect the user token. Use an isolated test network: server identity is not trusted and messages or credentials may be transmitted without encryption. Secure endpoints are not silently downgraded. Remove this temporary trust bypass before production use; TCP certificate validation is unchanged.

The adapter browses from the known Siemens server-interface root `ns=3;s=ServerInterfaces`, finds `AMRSimulation` by BrowseName, and resolves only `Connected`, `ActualLinearVelocity` and `LifterActualHeight`. Variable NodeIds are resolved again per session, not hardcoded. Reads are validated when connecting and then polled every 500 ms by default (`OpcUaPublishingInterval`); there are no subscriptions or writes. `ActualLinearVelocity` is shown as the server's numeric value without translating it to the legacy TCP percentage scale. `LifterActualHeightMm` and `PlcConnected` are optional domain fields so TCP does not need to supply them.

The OPC UA connection is read-only: joystick, E-Stop and reset controls are disabled, and `SendCommandAsync` throws `NotSupportedException`. The TCP command timer, status watchdog and automatic reconnect policy are not applied to this read-only session; a read failure is reported as a lost connection and requires a manual reconnect.

Passwords are supplied by the UI in memory, excluded from JSON serialization, and never written to Preferences or `KnownAgvStore`. The form clears the password after each attempt; secure credential acquisition through SecureStorage remains a TODO. `ConnectionSettings` keeps its existing OPC UA endpoint/username and TimeSpan interval, reconnect-delay and timeout properties; the reconnect delay is reserved and unused by this iteration.

Future work requires explicit `Basic256Sha256`/`SignAndEncrypt`, client certificates and trust, plus a separately specified control, heartbeat, deadman and ownership contract. None of those control features are implemented here.
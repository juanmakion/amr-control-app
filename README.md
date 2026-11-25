# AMRControlApp

## Controller connections

`ControllerService` owns command timing, the status watchdog and reconnection. It creates a new `IControllerConnection` for each session using `IControllerConnectionFactory`. The TCP adapter translates domain commands and updates to and from the existing 24-byte protocol; `IControllerConnection.ReceiveAsync` supplies sequential partial telemetry and identity updates, with null indicating a closed connection. The application uses domain updates, while legacy protocol events remain available temporarily.

TCP remains the default for saved connections without a connection type. The optional PIN is never saved. A TCP session can use TLS with normal certificate validation or a pinned SHA-256 certificate fingerprint; plain TCP is intended only for lab/testing networks. `TcpClient.Connected` alone cannot detect a remote disconnect: reception and the service watchdog perform operational detection.

Commands use the existing -1000 to 1000 scale (tenths of a percent), are sent every 100 ms and restart at zero movement on connection or reconnection. The 500 ms watchdog measures status freshness, not battery-only telemetry. These application mechanisms are not a substitute for an independently engineered safety system.

OPC UA configuration fields and a connection type are reserved for future work; selecting OPC UA currently raises `NotSupportedException`. Before implementing it, define the PLC node mapping, authentication and certificate policy, command consistency, heartbeat and watchdog semantics, operator arbitration, and reconnect behavior. Do not persist OPC UA passwords in `ConnectionSettings`.
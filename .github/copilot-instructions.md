# amr-control-app – instrucciones para Copilot

## Rol en el sistema AMR
App .NET MAUI de control remoto del AMR. Es el cliente OPC UA del PLC (interfaces definidas en el repo `amr-interfaces-vci`): pide el control, envía heartbeat y comandos de joystick y muestra la telemetría/feedback del PLC. Los nombres de nodos deben coincidir exactamente con el PLC.

## Flujo de trabajo
- Rama de integración: `dev`. Hacer `git fetch` y rebasar antes de empujar.
- Push directo y solo fast-forward: `git push origin HEAD:dev`. Nunca `--force`. No abrir PR salvo petición expresa.
- Commits con trailer `Co-authored-by: Copilot App <223556219+Copilot@users.noreply.github.com>`.
- Responder en español, breve.

## Estructura (solución `AMRControlApp.sln`)
- `AMRControlApp.App`: UI MAUI; `ViewModels/ControllerViewModel.cs` (textos `JoystickOkText`, `JoystickSequenceText`...).
- `AMRControlApp.Core/Connections/OpcUa/`:
  - `OpcUaSession.cs`: resolución de nodos (`OpcUaMapping.ResolveAsync`/`Find`), `Convert`/`Apply`, lecturas tipadas y mensajes de error.
  - `OpcUaControllerConnection.cs`: ciclo de conexión, heartbeat (`PeriodicTimer` 100 ms), petición/liberación de control.
  - `OpcUaJoystickCommands.cs`: comandos del joystick y escritura de `JoystickCommunication/Heartbeat`.
  - `SdkOpcUaSubscription.cs`: suscripción y enum `OpcUaField`.
  - `OpcUaSimulationCommands.cs`: comandos de AMRSimulation.
- `Core/Services/JoystickCommandPublisher.cs`: publicador del joystick (periodo 100 ms, contador `int` con wrap libre).
- `AMRControlApp.PlcSimulator`: simulador TCP propio (no OPC UA).
- `AMRControlApp.Core.Tests`: `OpcUa*Tests.cs`; el fake principal es `OpcUaConnectionTests.FakeSession`; `OpcUaReconnectionTests` tiene `SessionDouble`; datos comunes en `OpcUaRemoteTestData` (`OpcUaRemoteContractTests.cs`).

## Comandos
- Build core: `dotnet build AMRControlApp.Core`
- Tests: `dotnet test AMRControlApp.Core.Tests`
- Solo OPC UA y joystick: `dotnet test AMRControlApp.Core.Tests --filter "FullyQualifiedName~OpcUa|FullyQualifiedName~Joystick"`

## Contrato OPC UA que consume
Raíz `ns=3;s=ServerInterfaces`; se resuelve por BrowseName (no hay NodeIds fijos).
- `AMRRemoteControl/Communication/{Heartbeat, Timeout, Ok}`: Heartbeat DInt (lo escribe la app cada 100 ms), Ok Bool (PLC), Timeout Time 500 ms (PLC; la app no lo usa).
- `AMRRemoteControl/JoystickCommunication/{Heartbeat, Ok, Timeout}`: Heartbeat DInt (+1 por ciclo de comando, wrap libre), Ok Bool (PLC), Timeout 500 ms.
- `AMRSimulation/Communication/{Heartbeat, Timeout, Ok}`: la app lee `Ok` y `AMRSystemSimulated` (AMR_System): `Kinematics/{LinearSpeed mm/s, AngularSpeed 0,1 mrad/s}`, `Carrier0/Position` mm, todo DInt. No existe el nodo `Connected`.
- `AMRRemoteControl/AMRSystemRemote` (AMR_System, solo lectura): `Status/OperationMode` (Byte) es OBLIGATORIO (ya no existe `OperatingMode` en la raíz); `Kinematics/LinearSpeed|AngularSpeed` son OPCIONALES y se ignoran si faltan (`OpcUaOptionalNodes`, añadidos tras los 20 campos de `Fields`).
- Sin cambios: `ACAControlRequest/Accepted/Active`, `ControlOwner`, `RemoteDriveEnabled`, `SafetyOk`, `RemoteFault`, `ACACommandLinearSpeed/AngularSpeed`, `ACADeadman`, `RemoteLinearSpeed/AngularSpeed`, límites `Max*` (obligatorios; se buscan en `AMRSystemRemote/Config/KinematicsLimits`, luego `AMRSystemRemote/KinematicsLimits`, `AMRRemoteControl/[Config/]KinematicsLimits` y la raíz; DInt, se aceptan si caben en Int16).
- El PLC aplica velocidades solo con `RemoteDriveEnabled` AND `ACADeadman` AND `JoystickCommunication/Ok`.
- Intervalos de la app (100 ms) muy por debajo del timeout PLC (500 ms); mantenerlo.
- Nombres obsoletos que no deben reaparecer: `ACAHeartbeat`, `ACACommunicationOk`, `ACACommandSequence`, `ACACommandFresh`, `GatewayHeartbeat`, `GatewayAvailable`, `Connected`.

## Trampas conocidas
- Había ~47 tests fallando antes de estos cambios; hoy en el filtro OpcUa/Joystick fallan 42 por el fake (`"required node 'ACACommandLinearSpeed' was not found"`: falta llamar a `AddCommandNodes()`) y uno TCP por timeout. Comparar siempre contra esa línea base.
- En los fakes, `CommandValues` usa el nombre como BrowseName y como NodeId (`"node-"+name`); el heartbeat del joystick se registra como `JoystickHeartbeat` (BrowseName real `Heartbeat` bajo `JoystickCommunication`) para no chocar con `Communication/Heartbeat`. Ver `OpcUaRemoteTestData.BrowseName/Key`.
- `JoystickCommunication/Ok` puede llegar con estado no bueno al inicio (PLC sin valor): se tolera como `null`; el tipo erróneo sigue siendo error.
- Windows con CRLF (`core.autocrlf`): al editar por script conservar los saltos de línea; `git push` escribe en stderr aunque tenga éxito (verificar con `git rev-parse origin/dev`).
- `grep` sobre todo el repo puede agotar tiempo; usar `git grep`.

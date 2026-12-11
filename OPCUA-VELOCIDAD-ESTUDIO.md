# Estudio: diagnóstico de velocidad y arquitectura OPC UA

Este documento describe los puntos relevantes para diagnosticar el control OPC UA. La aplicación escribe consignas de movimiento; las pruebas deben hacerse con el controlador de movimiento aislado y sin posibilidad de movimiento físico.

## Flujo actual

1. `AMRControlApp.App\Controls\JoystickView.cs` emite las coordenadas del joystick y vuelve al centro al soltarlo o cancelar la interacción.
2. `AMRControlApp.App\Views\ControllerPage.xaml.cs` entrega los eventos al ViewModel.
3. `AMRControlApp.Core\Services\JoystickMath.cs` aplica la zona muerta y la curva cuadrática. `ShapeAxes` utiliza positivo para avance e izquierda; `RequestedSpeed` calcula un valor diagnóstico en unidades del PLC, limitado y redondeado.
4. `AMRControlApp.App\ViewModels\ControllerViewModel.cs`, en `Push` y `UpdateRequestedSpeeds`, calcula `RequestedLinearSpeed` a partir del joystick, el límite de velocidad de la UI y `MaxLinearSpeed` recibido del PLC. El resultado es `short?` y está en mm/s. Si falta un límite válido, un valor no nulo no debe suponerse disponible.
5. `RequestedAngularSpeed` se calcula con `MaxAngularSpeed` en mrad/s (`AMR_KinematicsLimits.s7res`). El transporte OPC UA multiplica por 10 al escribir el DInt `SetpointsRemote/Kinematics/AngularSpeed`, cuya unidad es 0,1 mrad/s. El OB divide por 10 para el FB y multiplica por 10 para el setpoint efectivo de AMRSystem. Escribir 1000 sin esta conversión producía 100 mrad/s aceptados, en vez de 1000.
6. `AMRControlApp.App\Views\ControllerPage.xaml` muestra JOYSTICK, ACCEPTED (los `*SpeedSetpoint` de AMRSystemRemote, condicionados por sus `Has*Setpoint`) y REAL. La velocidad real remota se lee de `AMRSystemRemote/Kinematics`, no de la consigna. La UI convierte a m/s y rad/s, siempre con tres decimales y unidades en la columna final. Una escritura aceptada no demuestra que el PLC haya ejecutado el movimiento.

## Puntos de arquitectura que estudiar

- `AMRControlApp.Core\Services\ControllerService.cs` es la frontera utilizada por el ViewModel; la UI no necesita conocer tipos del SDK OPC UA. `IRemoteControlConnection` muestra el patrón de capacidad opcional que usa el control de propiedad existente.
- `AMRControlApp.Core\Connections\OpcUa\OpcUaJoystickCommands.cs` resuelve por BrowseName y escribe `SetpointsRemote/Kinematics/{LinearSpeed,AngularSpeed}` como DInt, con sus indicadores `HasLinearSpeed` y `HasAngularSpeed`.
- `AMRControlApp.Core\Connections\OpcUa\OpcUaControllerConnection.cs` administra la sesión actual, heartbeat, pérdida y reconexión. Sus generaciones de sesión y su sincronización son relevantes para evitar procesar operaciones asociadas a sesiones obsoletas. No debe crearse una segunda sesión paralela.
- `AMRControlApp.Core\Connections\ControllerModels.cs` contiene los límites y la telemetría existente. `RemoteLinearSpeed` no es una confirmación implícita de movimiento real.
- `AMRControlApp.Core.Tests\JoystickMathTests.cs` y los tests `OpcUa*Tests.cs` proporcionan patrones de pruebas con dobles, sin requerir un PLC real.

## Cuestiones para una revisión de seguridad

Antes de habilitar una ruta de movimiento, revisar con los responsables del PLC y de seguridad la autoridad de `RemoteDriveEnabled`, la liberación del mando, las condiciones de parada, la desconexión, las reconexiones y los fallos de escritura. Verificar de forma independiente que la pérdida de la aplicación o de la comunicación no deja movimiento activo, y que una reconexión no reanuda una orden anterior. Un heartbeat de conexión por sí solo no demuestra que el joystick o la interfaz sigan respondiendo.

Confirmar en el servidor los tipos y unidades del contrato de consignas. No convertir silenciosamente un diagnóstico no disponible en una orden válida. Mantener el feedback del PLC separado de la intención de la aplicación y revisar los resultados en un entorno de simulación aislado antes de cualquier integración con un vehículo.

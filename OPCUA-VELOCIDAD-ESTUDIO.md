# Estudio: diagnóstico de velocidad y arquitectura OPC UA

Este documento identifica los puntos existentes para estudiar una futura integración. **La versión actual es de diagnóstico: no escribe comandos de movimiento al PLC.** Las pruebas deben hacerse con el controlador de movimiento aislado y sin posibilidad de movimiento físico.

## Flujo actual

1. `AMRControlApp.App\Controls\JoystickView.cs` emite las coordenadas del joystick y vuelve al centro al soltarlo o cancelar la interacción.
2. `AMRControlApp.App\Views\ControllerPage.xaml.cs` entrega los eventos al ViewModel.
3. `AMRControlApp.Core\Services\JoystickMath.cs` aplica la zona muerta y la curva cuadrática. `ShapeAxes` utiliza positivo para avance e izquierda; `RequestedSpeed` calcula un valor diagnóstico en unidades del PLC, limitado y redondeado.
4. `AMRControlApp.App\ViewModels\ControllerViewModel.cs`, en `Push` y `UpdateRequestedSpeeds`, calcula `RequestedLinearSpeed` a partir del joystick, el límite de velocidad de la UI y `MaxLinearSpeed` recibido del PLC. El resultado es `short?` y está en mm/s. Si falta un límite válido, un valor no nulo no debe suponerse disponible.
5. `AMRControlApp.App\Views\ControllerPage.xaml` muestra por separado la velocidad solicitada **diagnóstica** y `RemoteLinearSpeed`, el valor efectivo notificado por el PLC. Una escritura eventualmente aceptada no demostraría que el PLC ha aceptado ni ejecutado el movimiento.

## Puntos de arquitectura que estudiar

- `AMRControlApp.Core\Services\ControllerService.cs` es la frontera utilizada por el ViewModel; la UI no necesita conocer tipos del SDK OPC UA. `IRemoteControlConnection` muestra el patrón de capacidad opcional que usa el control de propiedad existente.
- `AMRControlApp.Core\Connections\OpcUa\OpcUaSession.cs` concentra la resolución por BrowseName y las operaciones de sesión. El nodo `ACACommandLinearSpeed` pertenece al contrato del PLC, pero el código actual no lo resuelve ni lo escribe. Es necesario verificar su publicación, tipo y permisos reales en el servidor antes de cualquier evolución.
- `AMRControlApp.Core\Connections\OpcUa\OpcUaControllerConnection.cs` administra la sesión actual, heartbeat, pérdida y reconexión. Sus generaciones de sesión y su sincronización son relevantes para evitar procesar operaciones asociadas a sesiones obsoletas. No debe crearse una segunda sesión paralela.
- `AMRControlApp.Core\Connections\ControllerModels.cs` contiene los límites y la telemetría existente. `RemoteLinearSpeed` es feedback del PLC, no una confirmación implícita de un valor solicitado.
- `AMRControlApp.Core.Tests\JoystickMathTests.cs` y los tests `OpcUa*Tests.cs` proporcionan patrones de pruebas con dobles, sin requerir un PLC real.

## Cuestiones para una revisión de seguridad

Antes de habilitar una ruta de movimiento, revisar con los responsables del PLC y de seguridad la autoridad de `RemoteDriveEnabled`, la liberación del mando, las condiciones de parada, la desconexión, las reconexiones y los fallos de escritura. Verificar de forma independiente que la pérdida de la aplicación o de la comunicación no deja movimiento activo, y que una reconexión no reanuda una orden anterior. Un heartbeat de conexión por sí solo no demuestra que el joystick o la interfaz sigan respondiendo.

Confirmar el tipo OPC UA publicado para `ACACommandLinearSpeed` y las unidades en el servidor. No convertir silenciosamente un diagnóstico no disponible en una orden válida. Mantener el feedback del PLC separado de la intención de la aplicación y revisar los resultados en un entorno de simulación aislado antes de cualquier integración con un vehículo.

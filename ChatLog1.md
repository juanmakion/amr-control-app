## :bust_in_silhouette:  (16/10/2026 9:10)
TEngo un proyecto creado en TiaPortal 21. como importo este scl?
## :speech_balloon: GitHub Copilot
Para importar el `.scl` en TIA Portal V21 como fuente externa:

**1. Preparar el DB de datos (primero)**
El bloque usa `"DB_AgvRemote"` con `RxBuf` y `TxBuf` (Array[0..23] of Byte). Debe existir antes de compilar el FB.
- Árbol del proyecto → *Program blocks* → *Add new block* → Data block → nombre `DB_AgvRemote`.
- Clic derecho → *Properties* → *Attributes* → desmarcar **Optimized block access** (acceso estándar).
- Declarar `RxBuf : Array[0..23] of Byte` y `TxBuf : Array[0..23] of Byte`.

**2. Importar la fuente SCL**
- En el árbol del proyecto → **External source files** → **Add new external file**.
- Selecciona `FB_AgvRemote.scl` (ruta: `KionController.PlcSimulator\Plc\FB_AgvRemote.scl`).

**3. Generar el bloque**
- Clic derecho sobre el archivo importado → **Generate blocks from source**.
- Se crea `FB_AgvRemote` en *Program blocks*. Revisa los errores en la ventana *Info → General*.

**4. Ajustes habituales (el propio archivo lo indica)**
- `ConnParam.InterfaceId := 64;` debe coincidir con el *Hardware identifier* de la interfaz PROFINET de tu CPU (en *Device configuration → PROFINET interface → System constants*).
- `TCON_IP_v4` en S7-1200 G2 se declara como tipo de sistema; si no lo reconoce, crea un DB con ese tipo o verifica la versión de firmware/instrucciones.
- `ConnParam.ID := 1` y `ID := 1` en TCON/TRCV deben ser consistentes con el ID de conexión.
- El archivo está truncado en mi vista (177 de 297 líneas); la parte de envío (TSEND) puede requerir más ajustes.

**5. Llamar al FB**
- Crea un DB de instancia (`DB_AgvRemoteInst`) y llama al FB desde OB1 o un OB cíclico (ej. OB30 a 100 ms), asignando las entradas (`Enable`, `PlcEStopOK`, `AgvPin`, `Plate`, etc.).

**Notas**
- Si aparecen errores por el uso de `#` en variables o por llamadas de instrucciones, normalmente se debe a diferencias de versión; el código está marcado como "no compilado contra TIA".
- Si quieres, pega aquí los errores de compilación y los corrijo.

___

## :bust_in_silhouette:
NO encuentro •	En el árbol del proyecto → External source files → Add new external file.
## :speech_balloon: GitHub Copilot
En TIA Portal, **External source files** no aparece en el árbol de la CPU, sino en el árbol general del proyecto.

**Dónde está**
1. En el **Project tree** (izquierda), busca la carpeta de tu CPU (por ejemplo `PLC_1 [CPU 1212C...]`).
2. Dentro de ella verás: *Device configuration, Online & diagnostics, Program blocks, Technology objects*, **External source files**, *PLC tags*, etc.
3. Si no la ves, la CPU no está expandida. Haz clic en la flecha junto al nombre de la CPU.

**Si sigue sin aparecer**
- Comprueba que estás en **Project view** y no en *Portal view* (abajo a la izquierda, "Project view").
- Si el árbol está en modo reducido, despliega el panel con la flecha de la barra lateral.
- En V21 puede que la carpeta aparezca solo cuando la CPU tiene el programa cargado en el árbol. Haz clic derecho sobre la CPU y revisa que no sea un "Unspecified CPU".

**Cómo agregar el archivo**
- Clic derecho sobre **External source files** → **Add new external file** (para crear uno vacío) o **Add new external file** → **Import**. Según la versión, el menú ofrece:
  - *Add new external file*: elige el archivo `.scl` desde el disco.
  - *Open*, *New file*, *Import*.
- Selecciona `FB_AgvRemote.scl`.

**Alternativa si no encuentras la opción**
1. En *Program blocks* → **Add new block** → Function block → lenguaje **SCL**, nombre `FB_AgvRemote`.
2. Ábrelo, selecciona todo el contenido y pégalo desde el `.scl`.
   - Debes quitar la cabecera `FUNCTION_BLOCK "FB_AgvRemote"` y la sección `VAR_INPUT...END_VAR` si prefieres declarar la interfaz en la tabla del editor. Si no, es mejor usar el método de fuente externa.

**Otra opción**
- Menú **Project → Import**... no existe para SCL; usa el método de External source files.

Dime qué ves en el árbol bajo tu CPU y te indico el siguiente paso.

___

## :bust_in_silhouette:
ConnParam donde se pune en Static o temp?
## :speech_balloon: GitHub Copilot
`ConnParam` va en **Static**, no en Temp.

**Por qué**
- `TCON` es una instrucción con conexión persistente. Necesita que el parámetro `CONNECT` mantenga su valor entre ciclos mientras la conexión está activa.
- Una variable Temp se pierde al terminar cada ciclo y su contenido es indefinido al inicio del siguiente.

**Dónde está en el archivo**
Ya está declarada en la sección `VAR ... END_VAR` del FB, que corresponde a **Static**:
```
VAR
	ConnParam : TCON_IP_v4;
	statTcon  : TCON;
	...
```

**Si usas el editor de interfaz de TIA**
Si pegas el código en un bloque creado desde el editor (no como fuente externa), declara en la tabla de interfaz:
- Sección **Static**: `ConnParam` (tipo `TCON_IP_v4`) y el resto de variables de la sección `VAR`.
- Sección **Input / Output**: las de `VAR_INPUT` / `VAR_OUTPUT`.

**Notas**
- `statTcon`, `statDiscon`, `statRcv` y `statSnd` también deben ir en Static (en S7-1200 G2 se declaran como instancias multi-instancia de TCON, TDISCON, TRCV, TSEND).
- Alternativa habitual: ponerla en un DB global (`CONNECT := "DB_Conn".ConnParam`). Con Static no hace falta.
- Como el código asigna `ConnParam` en cada ciclo, también funcionaría en Temp, pero Static es la práctica recomendada.

___

## :bust_in_silhouette:
explicame paso a paso el punto 5
## :speech_balloon: GitHub Copilot
**Punto 5: Llamar al FB desde un OB (paso a paso)**

**1. Crear el OB cíclico (recomendado)**
- *Program blocks* → **Add new block** → **Organization block** → **Cyclic interrupt**.
- Nombre `OB_AgvCyclic`, ciclo **100 ms** (el FB envía Status cada 100 ms, y el watchdog es de 500 ms).
- Lenguaje: SCL o LAD, como prefieras.
- Alternativa: usar OB1 (Main), pero el tiempo de ciclo no es fijo.

**2. Crear variables para las entradas**
En *PLC tags* o en un DB global (por ejemplo `DB_AgvIO`) define:
- `AgvEnable` : Bool
- `EStopOK` : Bool (entrada física del circuito de seguridad)
- `ActSpeed`, `ActRotation` : Int (valores reales del AGV)
- `AgvReady`, `AgvFault` : Bool
- `AgvPin` : LInt (PIN configurado, p. ej. 1234)
- `Plate` : String[18] (p. ej. 'KION-001')
- `Battery` : Real (0..100)
- `ExtErrors` : Word
- Salidas: `CmdSpeed`, `CmdRotation` (Int), `CmdEnable`, `Connected`, `LinkTimeout`, `Authenticated` (Bool)

**3. Arrastrar el FB al OB**
- Abre `OB_AgvCyclic`.
- Desde *Program blocks*, arrastra `FB_AgvRemote` al segmento.
- TIA pregunta por el **DB de instancia**: acepta el nombre `FB_AgvRemote_DB` (o `DB_AgvRemoteInst`), tipo **Single instance**.

**4. Conectar parámetros**
En SCL, la llamada sería:
```
"DB_AgvRemoteInst"(
    Enable         := "DB_AgvIO".AgvEnable,
    PlcEStopOK     := "DB_AgvIO".EStopOK,
    ActSpeed       := "DB_AgvIO".ActSpeed,
    ActRotation    := "DB_AgvIO".ActRotation,
    AgvReady       := "DB_AgvIO".AgvReady,
    AgvFault       := "DB_AgvIO".AgvFault,
    AgvPin         := "DB_AgvIO".AgvPin,
    Plate          := "DB_AgvIO".Plate,
    BatteryPercent := "DB_AgvIO".Battery,
    ExtErrors      := "DB_AgvIO".ExtErrors,
    CmdSpeed       => "DB_AgvIO".CmdSpeed,
    CmdRotation    => "DB_AgvIO".CmdRotation,
    CmdEnable      => "DB_AgvIO".CmdEnable,
    Connected      => "DB_AgvIO".Connected,
    LinkTimeout    => "DB_AgvIO".LinkTimeout,
    Authenticated  => "DB_AgvIO".Authenticated);
```
En LAD/FBD, conecta cada pin igual.

**5. Usar las salidas**
- `CmdSpeed` / `CmdRotation` / `CmdEnable` → alimentan tu control del AGV (variador, motores, etc.).
- `LinkTimeout` → úsalo para parar el AGV si se pierde el enlace.

**6. Compilar y cargar**
- Clic derecho en la CPU → **Compile → Hardware and software (only changes)**.
- Corrige errores y haz **Download to device**.

**7. Comprobaciones**
- El PLC debe tener una IP válida y la app debe conectarse al puerto **4840**.
- Verifica `InterfaceId` (hardware ID de la interfaz PROFINET).
- En la CPU: *Protection & Security* → permite *PUT/GET* si fuera necesario y revisa que las comunicaciones abiertas (TCON) estén permitidas.
- Prueba online: observa `Connected` y `Authenticated` en una tabla de observación.

___

## :bust_in_silhouette:
parece que e plc no hace nada. Debo poner enable a true o algo asi?
## :speech_balloon: GitHub Copilot
Sí. `Enable` debe estar a TRUE, porque el FB no abre el puerto sin él.

**Por qué**
En el código: `statTcon(REQ := #Enable AND NOT #dropReq, ...)`. Con `Enable = FALSE`, TCON nunca se ejecuta. No hay escucha en el puerto 4840, `Connected` es FALSE y TRCV no recibe nada.

**Qué hacer**
1. En la llamada al FB, pon `Enable := TRUE` (constante) o enlázalo a una variable que fuerces a TRUE.
2. Fuerza el valor desde una tabla de observación (*Watch table*) con **Modify value** sobre `"DB_AgvIO".AgvEnable`, si usas el DB.
3. Compila y descarga de nuevo, con la CPU en RUN.

**Otras comprobaciones si sigue sin hacer nada**
- **El OB cíclico debe llamar al FB.** Si no está en OB1 o en el OB cíclico, no se ejecuta.
- **`InterfaceId`.** Si 64 no coincide con el Hardware ID de tu interfaz PROFINET, TCON da error. Mira `connError` y `connStatus` en la vista online del DB de instancia.
- **Códigos habituales de `connStatus`:**
  - `16#80A4`: IP o interfaz incorrecta.
  - `16#80A3`: la conexión ya existe o el ID está en uso.
  - `16#8086`: ID inválido.
- **Red.** El PC o la app deben estar en la misma subred que el PLC. Haz ping a la IP del PLC.
- **Puerto 4840.** Es el puerto típico de OPC UA. Si tienes OPC UA activo en la CPU, hay conflicto. Desactívalo o cambia `LocalPort` en el FB y en la app.
- **Estado en RUN.** Una CPU en STOP no ejecuta nada.
- **Simulador.** Si usas `KionController.PlcSimulator` (tu `Program.cs`), este es independiente del PLC real. Comprueba que la app apunta a la IP y al puerto correctos.

**Para depurar**
Abre el DB de instancia en modo online y observa `connDone`, `connBusy`, `connError` y `connStatus`. Pásame esos valores y te digo cuál es la causa.

___

## :bust_in_silhouette:
no veo en rxbuff del PLC ningún cambio
## :speech_balloon: GitHub Copilot
Si `RxBuf` no cambia, TRCV no está recibiendo datos. Revisa en este orden:

**1. Estado de la conexión (lo primero)**
Abre el DB de instancia online y mira `connDone`, `connBusy`, `connError`, `connStatus`.
- `connDone = FALSE` y `connError = FALSE`: TCON está esperando un cliente. Hay que revisar red, IP y puerto.
- `connError = TRUE`: mira `connStatus`. Si es `16#80A4`, `InterfaceId` es incorrecto.
- `connDone = TRUE`: hay cliente conectado. Pasa al punto 3.

**2. Red**
- Haz ping a la IP del PLC desde el PC.
- El cliente debe conectar a `IP_PLC:4840` (TCP).
- Si el PLC tiene OPC UA activo, el puerto 4840 está ocupado. Desactiva OPC UA o cambia `LocalPort` en el FB y en el cliente.
- Revisa el firewall de Windows.
- Si usas `PlcSimulator`, no habla con el PLC real. Comprueba en `Program.cs` que la IP y el puerto apuntan al PLC.

**3. Parámetros de TRCV**
- `ConnectionType := 11` es TCP. Si el cliente usa UDP, no funciona.
- TRCV con `LEN := 24` en modo TCP *ad hoc* o con longitud fija. Con TCP, los datos pueden llegar fragmentados. Verifica que el cliente envía exactamente 24 bytes.
- `RxBuf` debe estar en un DB con acceso estándar (sin *Optimized block access*). Si es optimizado, la compilación falla o el acceso es incorrecto.

**4. Lo que verás en `RxBuf`**
- `rcvNdr` es TRUE solo durante **un ciclo** cuando llegan datos. Es fácil no verlo en una tabla de observación.
- Cada trama entrante sobrescribe `RxBuf`. Si el cliente envía tramas iguales, no verás cambios.
- Observa `rcvStatus` y `rcvError`. `16#8200` significa que TRCV está ocupado.

**5. Comportamiento del protocolo**
- El FB ignora tramas con magic, versión o CRC incorrectos, pero `RxBuf` sí se escribe antes de validar. Si `RxBuf` sigue en ceros, no llega nada.
- Si llega Auth con PIN incorrecto, el PLC cierra la conexión y `RxBuf` se queda con la última trama.

Dime los valores de `connDone`, `connError`, `connStatus` y `rcvStatus`, y la IP/puerto que usa tu cliente, y te indico la causa exacta.

___

## :bust_in_silhouette:
en connStatus tengo 16#7000
## :speech_balloon: GitHub Copilot
`connStatus = 16#7000` es normal: significa **"sin ejecución en curso / idle"**. No es un error.

**Interpretación**
- `16#7000` aparece cuando la instrucción no tiene un trabajo activo (REQ sin flanco, o estado de reposo).
- En TCON, esto suele indicar que **no se ha ejecutado una petición**. Normalmente verías `16#7001` (primera llamada, arrancando) o `16#7002` (en proceso, esperando cliente).

**Causa probable**
`TCON` se dispara con **flanco ascendente** de `REQ`. Si `Enable` ya estaba a TRUE al arrancar la CPU, o si `connDone` y `connBusy` están en FALSE, comprueba lo siguiente:

1. Que `Enable` esté realmente a TRUE **en la llamada** (mira el valor online en el DB de instancia).
2. Que el FB se esté ejecutando cada ciclo. Mira si `Enable` online en el DB de instancia es TRUE.
3. Fuerza un flanco: pon `Enable` a FALSE, espera un ciclo y vuelve a TRUE.

**Qué debería pasar**
- Tras el flanco, `connBusy` pasa a TRUE y `connStatus` a `16#7001`/`16#7002`.
- Cuando un cliente conecta, `connDone = TRUE` y `connStatus = 16#0000`.

**Siguiente paso**
1. Haz el flanco de `Enable` como arriba.
2. Observa `connBusy`, `connDone`, `connError` y `connStatus`.
3. Si pasa a `16#7002` (esperando), conecta el cliente a `IP_PLC:4840`.
4. Si pasa a error, pásame el nuevo código.

**Nota**
Con `ConnectionType := 11` (TCP) y `ActiveEstablished := FALSE`, el PLC queda en escucha. Hasta que el cliente conecte, `connDone` no pasa a TRUE.

___

## :bust_in_silhouette:
Como puedo asegurarme de que se está ejecutando todo? con un contador en el OB ciclico?
## :speech_balloon: GitHub Copilot
Sí, un contador es la forma más simple de comprobar que el OB cíclico se ejecuta. Además conviene añadir un contador dentro del FB y revisar el estado de la CPU.

**1. Contador en el OB cíclico**

Crea en `DB_AgvIO` (o en un DB de diagnóstico) estas variables:
- `ObCounter` : UDInt
- `FbCounter` : UDInt

Al inicio del OB, antes de llamar al FB:
```
"DB_AgvIO".ObCounter := "DB_AgvIO".ObCounter + 1;
```
Si `ObCounter` incrementa online, el OB se ejecuta. Con un ciclo de 100 ms debe subir unas 10 unidades por segundo.

**2. Contador dentro del FB**

Si `ObCounter` sube pero el FB no parece actuar, añade una variable estática `runCount : UDInt` en el FB. Pon esta línea al principio del `BEGIN`:
```
#runCount := #runCount + 1;
```
Si sube, el FB se ejecuta. Si no sube, la llamada no se hace o está dentro de una condición falsa.

**3. Comprobaciones adicionales**
- **Estado de la CPU:** el LED RUN/STOP debe estar en verde fijo, sin LED de error rojo.
- **Online & diagnostics → Diagnostic buffer:** revisa si hay errores de ejecución o de OB.
- **Cycle time:** en *Online & diagnostics → Cycle time* comprueba que el OB cíclico no se ve afectado por sobrecarga.
- **Watch table:** crea una tabla con `ObCounter`, `FbCounter`, `Enable`, `connBusy`, `connDone`, `connError`, `connStatus`. Usa **Monitor all** para verlos en directo.
- **Instancia del FB:** el DB de instancia debe estar compilado y cargado. Haz *Download to device* con *Consistent download* si has modificado la interfaz del FB.

**4. Interpretación**
- `ObCounter` sube, `runCount` sube, `connStatus = 16#7000`: todo se ejecuta, pero TCON no recibe flanco en `REQ`. Haz el flanco de `Enable` (FALSE y luego TRUE).
- `ObCounter` no sube: el OB no se ejecuta. Revisa que el OB cíclico exista, esté compilado y descargado, y que la CPU esté en RUN.
- `ObCounter` sube pero `runCount` no: la llamada al FB no está en el OB, o está en una rama no ejecutada.

**5. Nota sobre TCON**
En S7-1200, TCON también puede devolver `16#7000` cuando REQ está en FALSE. Mira que `Enable` sea realmente TRUE online dentro del DB de instancia, no solo en el DB origen.

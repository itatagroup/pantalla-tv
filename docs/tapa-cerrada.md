# Seguir transmitiendo con la tapa del notebook cerrada

El emisor de Windows evita que cerrar la tapa corte la transmisión. Casilla en la
ventana (tarjeta de ajustes) y en el menú de la bandeja: **«Seguir transmitiendo con la tapa cerrada»**, marcada por
defecto. Se guarda en `ajustes.json` como `SeguirConTapaCerrada`. Como los demás ajustes de la emisión, se cambia con las
transmisiones detenidas. El comando de consola `--cli` hace lo mismo (se apaga con `--sin-tapa`).

## Qué hace

Mientras haya **al menos una transmisión en curso**:

1. Pone la acción de «cerrar la tapa» del plan de energía activo en **No hacer nada**, enchufado y con batería.
2. Pide a Windows que **no suspenda el equipo por inactividad** (una petición de energía, sin tocar la pantalla: el panel
   interno puede apagarse).

Al terminar la última transmisión (o al salir del programa) deja la acción de la tapa **como estaba**.

Reglas que cuidan lo que no es nuestro:

- Solo se anota para devolver el lado (enchufado / batería) que realmente cambió: si ya estaba en «No hacer nada», no se
  toca ni se «devuelve».
- Al devolver, **solo se escribe si el valor sigue como lo dejó el emisor**. Si la persona lo cambió a mano mientras
  transmitía, es suyo y no se pisa.
- Varias transmisiones a la vez cuentan juntas: se devuelve al detener la última.
- **Cierre brusco** (el programa muere transmitiendo): antes de cambiar nada se escribe la marca
  `%AppData%\PantallaTv\tapa-cerrada.marca` con el PID del dueño, el plan y los valores previos (el mismo patrón que la
  marca del monitor virtual). El siguiente arranque la lee y devuelve la acción, salvo que el dueño siga vivo (otra copia
  del programa transmitiendo).
- **Batería**: con batería (no enchufado) y a **15 % o menos**, el emisor detiene todas las transmisiones, devuelve la tapa
  (cerrarla vuelve a suspender el equipo) y avisa con el globo de la bandeja. Se mira cada 15 s; sin dato de batería o
  enchufado no se detiene nada. El comando `--cli` no vigila la batería (es una herramienta de prueba).

Código: `EnergiaTapa.cs` (la lógica, con una interfaz `IEnergiaSistema` para probarla con un falso, y `EnergiaDeWindows` con
las llamadas nativas); `Mando` la cuenta al empezar y terminar cada transmisión y revisa la batería; pruebas en
`EnergiaTapaTests.cs`.

## Mecanismo elegido y por qué

**Acción de la tapa, sin `powercfg.exe`** (API de `powrprof.dll`, plan activo del usuario):

- `PowerGetActiveScheme` → el plan activo.
- `PowerReadACValueIndex` / `PowerReadDCValueIndex` y `PowerWriteACValueIndex` / `PowerWriteDCValueIndex` con el subgrupo
  `GUID_SYSTEM_BUTTON_SUBGROUP` (`4f971e89-eebd-4455-a8de-9e59040e7347`) y el ajuste `GUID_LIDCLOSE_ACTION`
  (`5ca83367-6e45-459f-a27b-476b1d01c936`). Valores: 0 no hacer nada, 1 suspender, 2 hibernar, 3 apagar.
- `PowerSetActiveScheme` con el mismo plan para que el cambio tome efecto ya (solo si sigue siendo el activo: si no,
  activarlo cambiaría de plan).

**No hace falta administrador.** Comprobado en el PC de pruebas (cuenta de usuario normal, sin elevar): leer y escribir ambos valores y
reactivar el plan devuelven 0 (éxito). Esto vale para el plan activo del usuario; una directiva de grupo o un plan
bloqueado por el fabricante podría rechazarlo: en ese caso el emisor lo anota en el registro y transmite igual (cerrar la
tapa la cortaría). No se agregó ninguna elevación nueva.

El ajuste puede estar **oculto** en `powercfg /q` (planes de fabricante): la API lo lee y escribe
igual; `powercfg /qh` lo muestra.

**Suspensión por inactividad**: `PowerCreateRequest` + `PowerSetRequest` con `PowerRequestSystemRequired`, y también
`PowerRequestExecutionRequired`. Se prefirió a `SetThreadExecutionState` porque no depende de un hilo vivo y aparece en
`powercfg /requests` (que pide administrador para verse). No se pide `PowerRequestDisplayRequired`: la pantalla interna
puede apagarse.

**Batería**: `GetSystemPowerStatus` (`ACLineStatus` = 0 sin enchufar, `BatteryFlag` 128 = sin batería, 255 = desconocida,
`BatteryLifePercent` 0 a 100).

### Fuentes (Microsoft Learn)

- Power Policy Settings (GUID de la tapa y del subgrupo de botones):
  `https://learn.microsoft.com/en-us/windows/win32/power/power-policy-settings`
- `PowerGetActiveScheme`: `https://learn.microsoft.com/en-us/windows/win32/api/powersetting/nf-powersetting-powergetactivescheme`
- `PowerReadACValueIndex` / `PowerWriteACValueIndex` (y las DC) y `PowerSetActiveScheme`:
  `https://learn.microsoft.com/en-us/windows/win32/api/powersetting/nf-powersetting-powerwriteacvalueindex`,
  `https://learn.microsoft.com/en-us/windows/win32/api/powersetting/nf-powersetting-powersetactivescheme`
- `PowerCreateRequest` / `PowerSetRequest` / `POWER_REQUEST_TYPE`:
  `https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-powercreaterequest`,
  `https://learn.microsoft.com/en-us/windows/win32/api/winnt/ne-winnt-power_request_type`
- `GetSystemPowerStatus`: `https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-getsystempowerstatus`
- Modo de espera moderno y el moderador de actividad de escritorio (por qué la petición de ejecución):
  `https://learn.microsoft.com/en-us/windows-hardware/design/device-experiences/modern-standby`

Las direcciones se anotaron de memoria al escribir esto (sin conexión desde la sesión): si alguna cambió, el nombre de la API
basta para encontrarla.

## Pantallas al cerrar la tapa

Al cerrar la tapa Windows apaga el panel interno (con «No hacer nada» sigue en el escritorio pero apagado; si hay otra
pantalla conectada, puede quitarlo del escritorio y reordenar). Lo que hace el emisor:

- La captura nativa vuelve a buscar el monitor **por su nombre** de Windows tras un cambio de modo o de topología
  (`TuberiaNativa.BuscarMonitor`) y espera hasta `PlazoMonitor` antes de darlo por desconectado (error reintentable: con
  «Reconectar solo si se corta» lo reintenta). Una pérdida de acceso de DXGI (`ACCESS_LOST`) se rehace sola.
- El **monitor virtual** no depende del panel interno: sigue conectado al escritorio al cerrar la tapa.
- Si se transmite **el panel interno mismo** (el monitor «principal» físico) y Windows lo quita del escritorio al cerrar la
  tapa, esa captura se queda sin pantalla y se corta al pasar el plazo. **No se pudo comprobar** (no se puede cerrar la tapa
  con la sesión corriendo en el equipo). No se rediseñó nada: si pasa, anotarlo (ver la lista de prueba) y tratarlo aparte.
  Recomendación mientras tanto: para transmitir con la tapa cerrada, usar el monitor virtual.

## Hallazgo en el PC de pruebas (28/11/2026)

En el notebook de pruebas el plan activo (de fabricante) ya tenía la acción de la tapa en **No hacer nada** (enchufado y con batería) al
empezar las pruebas. Es decir, con ese plan el cambio de tapa no altera nada y la suspensión que se ve al cerrarla viene de
otro lado: lo más probable es el **Modo de espera moderno (S0)**, que apaga la pantalla y congela los programas de escritorio
(moderador de actividad de escritorio) aunque la tapa esté en «No hacer nada». Por eso el emisor, además, mantiene dos
peticiones de energía (sistema y ejecución requeridos). **Falta comprobar en la práctica** que esas peticiones bastan; es lo
primero que mide la lista de prueba. Si no bastan, el siguiente paso es investigar qué suspende (`powercfg /sleepstudy` y
`powercfg /requests` como administrador) y, si hace falta, mantener también la pantalla encendida en la tele (no el panel).

## Cómo se verificó en el PC de pruebas

Sin cerrar la tapa ni suspender el equipo. Con el plan activo en AC = 1 y DC = 1 (puesto para la prueba, a mano), y lectura
de los valores con las mismas API:

| Momento | Enchufado | Con batería |
|---|---|---|
| Antes de transmitir | 1 | 1 |
| Durante (`--cli --reconectar`, la marca existe) | 0 | 0 |
| Al terminar (`--seg`) | 1 | 1 |
| Durante, y matando el proceso con la marca puesta | 0 | 0 |
| Siguiente arranque del programa | 1 | 1 (marca borrada) |

Al final se dejaron los valores como estaban al empezar (0 y 0).

## Lista de prueba (2 minutos)

Con la tele lista y el programa nuevo instalado o corriendo desde la carpeta de compilación:

1. En la ventana, comprobar que **«Seguir transmitiendo con la tapa cerrada»** está marcada.
2. **Enchufado**: transmitir a la tele (si quieres, el monitor virtual), **cerrar la tapa**, mirar la tele un minuto y abrir la
   tapa. Debería: seguir viéndose y oyéndose en la tele todo el minuto, sin cortes; al abrir, la transmisión sigue.
3. **Con batería** (desenchufado): lo mismo. Debería ser igual. (A 15 % o menos de batería el programa detiene la
   transmisión y avisa con un globo: es lo esperado.)
4. Detener la transmisión, cerrar la tapa unos segundos y abrir: ahora el equipo **sí** se suspende como siempre (la
   configuración volvió a como estaba).
5. Anotar si falla: **qué pantalla se transmitía** (principal o monitor virtual), si estaba **enchufado o con batería**, a
   los cuántos segundos se cortó, si la tele mostró «reconectando» o se quedó congelada, y mandar el **Diagnóstico**
   («Avanzado»). Útil también: `powercfg /sleepstudy` (como administrador) para ver si el equipo entró en espera.
   - Si se corta y vuelve sola al abrir: Windows suspendió el equipo (no bastó la petición de energía).
   - Si se corta con el panel interno como pantalla transmitida: ver «Pantallas al cerrar la tapa».

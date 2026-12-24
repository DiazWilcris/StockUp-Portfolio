# StockUp

**Inventario para Windows y Android con registro de movimientos sin conexión.**

StockUp permite buscar productos, controlar existencias y registrar entradas y salidas aunque la API esté inaccesible. Al recuperar la conexión, puedes enviar la cola del dispositivo y consultar el saldo confirmado y los movimientos que quedaron para revisión.

**C# · .NET MAUI Blazor Hybrid · ASP.NET Core · SQLite**

[Ver el recorrido](#recorrido-con-datos-ficticios) · [Ejecutar la demo](#ejecutar-la-demo) · [Arquitectura](#arquitectura-onion) · [Pruebas](#pruebas)

![Panel de StockUp en Windows con inventario, alertas de mínimo y actividad reciente](docs/capturas/01-panel-windows.png)

## Funcionalidades

| Área | Qué puedes hacer |
| --- | --- |
| Productos | Buscar por nombre o SKU, filtrar por categoría o estado y consultar precios en DOP. |
| Existencias | Importar un inventario inicial desde CSV, registrar cantidades enteras o fraccionarias y recibir avisos de stock bajo. |
| Sincronización | Guardar movimientos localmente, reintentar envíos y revisar salidas que exceden el saldo confirmado. |
| Control de cambios | Consultar el historial y la auditoría, gestionar permisos y solicitar ajustes con aprobación. |

## Recorrido con datos ficticios

Con la API inaccesible, el dispositivo guarda una entrada de **1,25 kg de arroz** y una salida de **2 bolsas de café**. Al reintentar, la API confirma ambos movimientos y el historial muestra el resultado. El saldo confirmado del café pasa de **5 a 3 bolsas**.

| Cola del dispositivo mientras la API está inaccesible | Historial después de sincronizar |
| --- | --- |
| ![Dos movimientos por enviar y aviso de reintento](docs/capturas/04-cola-pendiente.png) | ![Entrada de arroz y salida de café aplicadas en el historial](docs/capturas/03-historial-windows.png) |

[Ver el formulario de salida en vista móvil](docs/capturas/02-registrar-salida-movil.png). Esa captura usa la aplicación de Windows a 420 px de ancho.

## Ejecutar la demo

**Requisitos.** Windows x64, .NET SDK 11.0.101 o un parche compatible con [`global.json`](global.json) y la carga de trabajo de .NET MAUI para Windows en Visual Studio 2026. [Instalación de .NET MAUI](https://learn.microsoft.com/es-es/dotnet/maui/get-started/installation?view=net-maui-11.0)

```powershell
git clone https://github.com/DiazWilcris/StockUp-Portfolio.git
cd StockUp-Portfolio
.\Abrir-StockUp.cmd
```

También puedes abrir [`Abrir-StockUp.cmd`](Abrir-StockUp.cmd) con doble clic. La primera apertura compila la app. Las siguientes reutilizan esa compilación. El lanzador crea una sesión ficticia nueva, inicia la API en `127.0.0.1` y abre el inventario como administrador de la demo. Al cerrar StockUp, el guion detiene la API.

1. En **Productos → Importar inventario inicial**, selecciona [`demo/inventario.csv`](demo/inventario.csv) y confirma las tres altas.
2. En **Sincronización**, pulsa **Sincronizar catálogo**.
3. En **Movimientos**, registra una entrada de **1,25 kg de arroz** y una salida de **2 bolsas de café**.
4. En **Sincronización**, envía los pendientes y consulta el resultado en **Historial**.

<details>
<summary>Opciones de la demo</summary>

- `.\Abrir-StockUp.cmd -Capturas` repite el recorrido de las capturas con un corte simulado de acceso a la API. Requiere Node.js 24.
- `.\Abrir-StockUp.cmd -Recompilar` aplica los cambios del código a la demo.
- `.\Abrir-StockUp.cmd -PedirCredenciales` abre el formulario de sesión. Usa `administrador-lab` y el valor `Administrator` del archivo temporal que indica la consola.
- Para compilar el cliente Android, instala los SDK de Android y Java indicados en la guía de .NET MAUI.

</details>

## Arquitectura Onion

El cliente MAUI guarda catálogo y movimientos en SQLite local. El servidor ASP.NET Core conserva por separado sus existencias y los recibos de sincronización. Las capas de dominio y aplicación contienen las reglas de negocio y el contrato de persistencia.

```mermaid
flowchart LR
    Cliente["Frontend · MAUI Blazor Hybrid"] --> Local[("SQLite del dispositivo")]
    Cliente -->|HTTP| API["API · ASP.NET Core"]
    API --> Aplicacion["Aplicación · operaciones de inventario"]
    Aplicacion --> Dominio["Dominio · productos y existencias"]
    API -. Composición .-> Infra["Infraestructura"]
    Infra -. Implementación del contrato .-> Aplicacion
    Infra --> Central[("SQLite del servidor de pruebas")]
```

| Código | Responsabilidad |
| --- | --- |
| [Frontend](src/frontend/StockUp.App) | Pantallas Razor, almacenamiento local y cliente de sincronización. |
| [Dominio](src/backend/StockUp.Domain) y [Aplicación](src/backend/StockUp.Application) | Reglas de existencias, validación de unidades y operaciones de inventario. |
| [API](src/backend/StockUp.Api) e [Infraestructura](src/backend/StockUp.Infrastructure) | Endpoints, persistencia central, transacciones y auditoría. |
| [Contratos](src/backend/StockUp.Contracts) | Solicitudes y respuestas compartidas por el cliente y la API. |

## Pruebas

Cada movimiento conserva su identificador al reintentar. Si la API aplicó una operación y la respuesta se perdió, el siguiente envío recupera el recibo original. Las pruebas verifican ese caso, los conflictos de existencias y la restauración de un respaldo con datos ficticios.

```powershell
dotnet run --project .\tests\StockUp.Checks -- --sync-http
dotnet run --project .\tests\StockUp.Checks -- --backup-restore
```

[Prueba de sincronización HTTP](tests/StockUp.Checks/SyncHttpDemo.cs) · [Prueba de restauración](tests/StockUp.Checks/BackupRestoreDemo.cs) · [Solución de Visual Studio](StockUp.slnx)

La demo disponible usa SQLite y una API local. PostgreSQL y el despliegue remoto quedan pendientes.

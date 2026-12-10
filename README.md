# FiscalDataPlatform

FiscalDataPlatform es una prueba de concepto educativa que se ejecuta en local. Permite practicar ingeniería de software y desarrollo guiado por especificaciones con datos fiscales sintéticos. La API en .NET 10 y el panel de Angular abarcan la ingesta en Bronze, el procesamiento en Silver y la agregación en Gold.

## Arquitectura

La plataforma combina Clean Architecture en el backend de .NET 10 con un flujo de datos en tres capas, Bronze, Silver y Gold. El panel de Angular usa los mismos endpoints REST que los clientes locales de la API. Durante el desarrollo, el servidor de Angular reenvía las peticiones a `/api/**` a la API mediante un proxy local.

```mermaid
flowchart LR
    dashboard["Panel de Angular"] -->|"HTTP mediante el proxy de desarrollo"| api
    client["Cliente local de la API o de línea de comandos"] -->|"HTTP por la interfaz de bucle local"| api
    subgraph backend["Backend de .NET 10"]
        api["API ASP.NET Core<br/>Rutas y diagnóstico"] --> app["Aplicación<br/>Ingesta, procesamiento, orquestación e interfaces de almacenamiento"]
        api --> infra["Infraestructura<br/>Adaptadores de almacenamiento y publicación atómica"]
        infra -->|"Implementa las interfaces de almacenamiento"| app
        app --> domain["Dominio<br/>Modelo de facturas y validación"]
    end
    infra --> provider{"Proveedor de almacenamiento para las tres capas"}
    provider -->|"FileSystem (predeterminado)"| disk["Directorios privados de Bronze, Silver y Gold"]
    provider -->|"AzureBlob"| azurite["Contenedores privados de Bronze, Silver y Gold<br/>Azurite local con Docker Compose"]
```

Las flechas dentro del backend indican dependencias entre proyectos. Los proyectos de Aplicación y Dominio contienen las reglas que comparten los endpoints de cada etapa y el pipeline. Infraestructura implementa ambos proveedores de almacenamiento. Cada instancia del backend usa un único proveedor para las tres capas y cada proveedor mantiene su propio conjunto de datos. La publicación atómica permite que las peticiones concurrentes y los reintentos reutilicen el resultado ya guardado.

EF Core, la integración continua en Azure DevOps y el alojamiento en la nube quedan para trabajo futuro. El ejemplo de Azure Data Factory explica el pipeline local de .NET mediante conceptos de ADF. Consulta la [correspondencia con ADF](#equivalencia-del-flujo-local-en-azure-data-factory) y la [guía de Azurite](#ejecutar-el-proveedor-blob-con-azurite).

## Diagramas de flujo

### Recorrido completo desde el panel

Al cargar un archivo se crea una ingesta en Bronze. Después puedes ejecutar el pipeline para procesar las ingestas seleccionadas en orden. Si la ejecución se completa, el panel consulta las tres vistas de Gold correspondientes a la misma instantánea.

```mermaid
flowchart TD
    selectFile["Elegir un archivo sintético CSV o JSON"] --> upload["Enviar los bytes originales, el nombre y la clave de idempotencia"]
    upload --> uploadOk{"¿Se completó la carga?"}
    uploadOk -->|"No"| uploadError["Mostrar el error de carga"]
    uploadError -->|"Reintentar con los mismos bytes y la misma clave"| upload
    uploadOk -->|"Sí"| list["Mostrar los metadatos de Bronze y añadir la ingesta a la sesión"]
    list --> selectIds["Seleccionar entre 1 y 100 ingestas en el orden de ejecución"]
    selectIds --> run["Ejecutar el pipeline"]
    run --> response{"Respuesta del pipeline"}
    response -->|"Error HTTP o de conexión"| runError["Mostrar el error de la petición"]
    response -->|"La ejecución falló"| failed["Mostrar el estado de cada actividad y sus códigos de error"]
    response -->|"La ejecución se completó"| completed["Mostrar los estados de las actividades y la referencia de la instantánea"]
    completed --> read["Consultar el resumen, los agregados y la calidad en Gold"]
    read --> same{"¿Todas las consultas devuelven el mismo ID de instantánea esperado?"}
    same -->|"No"| readError["Mostrar el error de lectura de la instantánea"]
    readError -->|"Reintentar la consulta"| read
    same -->|"Sí"| views["Mostrar totales por moneda, desgloses y métricas de calidad"]
    views -->|"Volver a ejecutar la misma selección para reutilizar los resultados"| run
```

### Carga y recuperación en Bronze

Bronze conserva los bytes originales junto con el formato declarado, el nombre del archivo, la fecha y hora UTC, el tamaño y el hash SHA-256. Una clave nueva crea una ingesta independiente aunque los bytes coincidan con los de otra carga.

```mermaid
flowchart TD
    post["Enviar la factura original mediante POST"] --> admit{"¿Son válidos los encabezados, la extensión y el tamaño del cuerpo?"}
    admit -->|"No"| invalid["Devolver un error de admisión"]
    admit -->|"Sí"| hash["Guardar temporalmente los bytes originales y calcular SHA-256"]
    hash --> key{"Resultado para la clave de idempotencia"}
    key -->|"Clave nueva"| publish["Publicar juntos los bytes originales y los metadatos<br/>Devolver 201"]
    key -->|"Mismo nombre y mismos bytes"| replay["Devolver los metadatos originales con 200"]
    key -->|"Nombre o bytes distintos"| conflict["Devolver 409 por conflicto"]
    get["Consultar metadatos o contenido por ID de ingesta mediante GET"] --> exists{"¿Existe una ingesta publicada?"}
    exists -->|"Sí"| result["Devolver los metadatos o los bytes originales"]
    exists -->|"No"| missing["Devolver 404"]
```

### Validación y deduplicación en Silver

Silver procesa cada ingesta con la versión de reglas `v1`. Registra la posición lógica de cada fila aceptada, duplicada o rechazada, junto con los recuentos y los motivos de rechazo.

```mermaid
flowchart TD
    request["Procesar una ingesta de Bronze en Silver v1"] --> source{"¿Existe el origen, respeta el límite de bytes y coincide su SHA-256?"}
    source -->|"No"| failure["Informar de origen ausente, límite excedido o fallo de integridad"]
    source -->|"Sí"| prior{"¿Hay un resultado de Silver compatible con el origen y los límites actuales?"}
    prior -->|"Sí"| replay["Reutilizar el resultado guardado"]
    prior -->|"El resultado guardado falla la comprobación"| failure
    prior -->|"Aún no hay resultado guardado"| parse{"Interpretar CSV o JSON con el límite de registros"}
    parse -->|"Límite excedido"| failure
    parse -->|"Documento irrecuperable"| rejected["Registrar el rechazo del documento y su motivo"]
    parse -->|"Lectura correcta"| validate["Normalizar y validar cada fila<br/>Registrar las filas inválidas"]
    validate --> classify["Agrupar las filas válidas por cliente e ID de factura dentro de la ingesta"]
    classify --> unique["Conservar una fila por grupo equivalente<br/>Marcar las demás como duplicadas"]
    classify --> conflict["Rechazar todas las filas candidatas del grupo en conflicto"]
    unique --> publish["Publicar el resultado de Silver v1"]
    conflict --> publish
    rejected --> publish
    get["Consultar el resultado de Silver v1 mediante GET"] --> lookup["Leer el resultado publicado o devolver 404"]
```

### Orquestación del pipeline

El pipeline parte de los ID de las ingestas de Bronze. La ejecución es síncrona y devuelve un resumen ordenado de las actividades con un ID de correlación. Si ocurre un fallo parcial o se pierde la respuesta, puedes enviar la misma selección para reutilizar los resultados ya publicados.

```mermaid
flowchart TD
    post["Enviar mediante POST los ID de las ingestas de Bronze en orden"] --> valid{"¿La petición contiene entre 1 y 100 ID válidos y únicos?"}
    valid -->|"No"| requestError["Devolver un error HTTP de validación"]
    valid -->|"Sí"| silver["Procesar la siguiente ingesta en Silver v1"]
    silver --> outcome{"Resultado de la actividad de Silver"}
    outcome -->|"Filas procesadas o rechazo del documento publicado"| done["Marcar como completada e indicar si el resultado se publicó o se reutilizó"]
    outcome -->|"Fallo de procesamiento conocido"| failed["Marcar como fallida y registrar el código de error"]
    done --> more{"¿Quedan ingestas seleccionadas?"}
    failed --> more
    more -->|"Sí"| silver
    more -->|"No"| gate{"¿Falló alguna actividad de Silver?"}
    gate -->|"Sí"| blocked["Devolver la ejecución fallida con Gold bloqueado"]
    gate -->|"No"| gold["Generar o reutilizar la instantánea de Gold v1"]
    gold -->|"Éxito"| complete["Devolver la ejecución completada con la referencia de la instantánea"]
    gold -->|"Fallo de procesamiento conocido"| goldFailed["Devolver la ejecución fallida con el código de error de Gold"]
```

El resumen de ejecución con HTTP 200 indica qué actividades se completaron, fallaron o quedaron bloqueadas. El controlador de errores de la API gestiona las excepciones inesperadas. Si el cliente cancela la petición, la cancelación se propaga al procesamiento.

### Conciliación, agregación y consultas en Gold

Gold usa el conjunto de resultados de Silver que se hayan seleccionado y publicado. El ID de la instantánea se deriva de las versiones de las reglas y de la selección de ingestas, con independencia del orden de la petición. Los tres endpoints de consulta leen directamente la instantánea publicada.

```mermaid
flowchart TD
    manifest["Enviar el manifiesto de Gold v1 con los ID de ingesta y Silver v1"] --> load["Validar el manifiesto y leer los resultados publicados de Silver dentro de los límites"]
    load -->|"Origen ausente o límite excedido"| error["Informar del fallo de origen o del límite excedido"]
    load -->|"Orígenes cargados"| exists{"¿Ya se publicó la instantánea?"}
    exists -->|"Sí"| verify{"¿Coinciden el manifiesto y las huellas de los orígenes?"}
    verify -->|"Sí"| replay["Reutilizar la instantánea existente"]
    verify -->|"No"| mismatch["Informar del fallo de integridad"]
    exists -->|"No"| reconcile["Conciliar las facturas aceptadas entre ingestas<br/>Contar una sola vez las copias equivalentes y excluir los conflictos"]
    reconcile --> aggregate["Calcular totales por moneda y desgloses por cliente, mes e IVA efectivo"]
    reconcile --> quality["Contar los rechazos de documentos, los resultados de filas de Silver y las decisiones de Gold"]
    aggregate --> publish["Publicar una instantánea inmutable con las huellas de origen y la trazabilidad"]
    quality --> publish
    get["Consultar la instantánea por ID mediante GET"] --> output["Leer el resumen, los agregados o la calidad publicados<br/>Devolver 404 si no existe"]
```

### Diagnóstico de la API

```mermaid
flowchart LR
    live["GET /health/live"] --> status["Estado del proceso"]
    ready["GET /health/ready"] --> checks{"¿La API está lista para recibir peticiones?"}
    checks -->|"Sí"| ok["200"]
    checks -->|"No"| unavailable["503"]
    openapi["GET /openapi/v1.json en Development"] --> description["Documento OpenAPI"]
    exception["Fallo inesperado antes de iniciar la respuesta"] --> problem["Respuesta 500 Problem Details sin datos internos<br/>Registro estructurado con el mismo ID de traza"]
    abort["El cliente cancela la petición"] --> cancel["Propagar la cancelación al trabajo activo"]
```

La API escribe registros JSON en la consola e instrumenta el procesamiento con actividades y métricas de .NET. Las sondas de salud y el tratamiento de errores se describen en la [especificación de diagnóstico](openspec/specs/api-diagnostics/spec.md).

## Referencia de la API

Las rutas de procesamiento y datos están disponibles en `Development` para peticiones directas a la interfaz de bucle local. El panel accede a ellas mediante su proxy de desarrollo.

| Método y ruta | Operación |
| --- | --- |
| `POST /api/bronze/ingestions` | Cargar un archivo sintético CSV o JSON. |
| `GET /api/bronze/ingestions/{ingestionId}` | Consultar los metadatos de Bronze. |
| `GET /api/bronze/ingestions/{ingestionId}/content` | Descargar los bytes originales. |
| `POST /api/silver/ingestions/{ingestionId}/processing/v1` | Procesar en Silver v1 o reutilizar el resultado. |
| `GET /api/silver/ingestions/{ingestionId}/processing/v1` | Consultar un resultado publicado en Silver. |
| `POST /api/pipelines/bronze-silver-gold` | Ejecutar las actividades de Silver en orden y Gold si se cumplen las condiciones. |
| `POST /api/gold/snapshots/v1` | Generar o reutilizar una instantánea de Gold para una selección explícita de resultados de Silver. |
| `GET /api/gold/snapshots/v1/{snapshotId}` | Consultar el resumen de Gold. |
| `GET /api/gold/snapshots/v1/{snapshotId}/aggregates` | Consultar los totales y desgloses fiscales. |
| `GET /api/gold/snapshots/v1/{snapshotId}/quality` | Consultar los recuentos de calidad de los datos. |
| `GET /health/live` y `GET /health/ready` | Comprobar si el proceso está activo y listo para recibir peticiones. |
| `GET /openapi/v1.json` | Consultar la descripción de la API en `Development`. |

## Requisitos y estado de la configuración

| Área | Estado o trabajo pendiente |
| --- | --- |
| Git y OpenSpec | Git y OpenSpec CLI 2.3.0 están disponibles en el entorno de configuración. Usa el esquema `spec-driven` configurado en `openspec/config.yaml`. |
| .NET | `global.json` selecciona el SDK 10.0.401 con `latestPatch`, que admite parches posteriores dentro de la serie 10.0.4xx. Ejecuta `dotnet --version` desde la raíz del repositorio para comprobar qué SDK se selecciona. Para restaurar las dependencias desde cero se necesita acceso a las fuentes de NuGet. |
| Angular | El panel usa Angular 21 LTS. Las versiones compatibles de Node.js y las instrucciones de instalación están en la sección [Ejecutar el panel de Angular en local](#ejecutar-el-panel-de-angular-en-local). |
| Docker | El proveedor opcional de Azurite necesita Docker en ejecución y Docker Compose. La configuración predeterminada con el sistema de archivos funciona sin Docker. |
| Azure y Azure DevOps | Para el trabajo en la nube que se apruebe, confirma el acceso a la suscripción y al entorno, los límites presupuestarios, las identidades y los permisos, el acceso al repositorio y a CI, y cualquier CLI o conexión de servicio necesaria. La detección de herramientas del entorno dejó Azure CLI pendiente de confirmar. Las tareas locales de especificación son independientes de estos servicios. |

Desde la raíz del repositorio, `openspec list` muestra los cambios planificados y `openspec list --specs` muestra las capacidades actuales. En Windows, usa `openspec.cmd` si PowerShell no puede ejecutar el script de inicio de npm.

## Ejecutar y probar el backend en local

Ejecuta estos comandos desde la raíz del repositorio. Las pruebas unitarias y de integración predeterminadas funcionan sin Docker, bases de datos ni servicios en la nube. Las pruebas opcionales de Azurite requieren activación explícita.

```shell
dotnet --version
dotnet restore FiscalDataPlatform.slnx
dotnet build FiscalDataPlatform.slnx -c Release --no-restore
dotnet test FiscalDataPlatform.slnx -c Release --no-build
dotnet run --project src/FiscalDataPlatform.Api -c Release --no-build -- --environment Development --urls http://localhost:5080
```

Con la API en ejecución, envía peticiones GET a `/health/live` y `/health/ready` en `http://localhost:5080`. Ambas devuelven `200 OK` si el servicio local está operativo. En `Development`, `/openapi/v1.json` sirve el documento OpenAPI.

## Ejecutar el panel de Angular en local

Usa el SDK de .NET seleccionado por `global.json`, Node.js 24.12.0 con npm y un navegador actualizado. Angular 21 también admite Node.js `^20.19.0`, `^22.12.0` o `^24.0.0`. Ejecuta `npm ci` para instalar las versiones fijadas en el archivo de bloqueo. [Compatibilidad de versiones de Angular](https://angular.dev/reference/versions)

Desde la raíz del repositorio, inicia la API en PowerShell con el proveedor de sistema de archivos y los límites de procesamiento predeterminados. Abre una terminal nueva o elimina las variables que hayan cambiado el proveedor o los límites de tamaño.

```powershell
dotnet run --project src/FiscalDataPlatform.Api -c Release --no-launch-profile -- --environment Development --urls http://127.0.0.1:5080
```

En otra terminal, inicia el panel desde la raíz del repositorio.

```powershell
Set-Location src/FiscalDataPlatform.Dashboard
npm ci
npm start
```

Abre `http://localhost:4200`. El servidor de desarrollo de Angular escucha en localhost y reenvía las peticiones a rutas relativas `/api/**` hacia `http://127.0.0.1:5080`. Ambos servidores se ejecutan en el mismo equipo y la API ofrece estas operaciones solo en `Development`.

### Probar el panel paso a paso

1. Carga `samples/bronze/invoices.csv` y `samples/bronze/invoices.json` de uno en uno. Cada carga muestra el ID de ingesta, el nombre del archivo, la fecha y hora UTC, el formato, el tamaño y el hash SHA-256. En la pestaña Red del navegador, comprueba que la petición POST se dirige al origen de Angular con un cuerpo binario y los encabezados `X-Invoice-Filename` e `Idempotency-Key`.
2. Selecciona primero el CSV y luego el JSON y pulsa **Run pipeline**. Al terminar, deben figurar dos actividades de Silver y una de Gold completadas y marcadas como **Published**. Las tres consultas de Gold devuelven el mismo ID de instantánea. Gold muestra dos facturas en EUR con `150.00` de importe neto, `31.50` de IVA y `181.50` de importe bruto. Silver informa de cuatro filas aceptadas, dos duplicadas y cuatro rechazadas. Ejecuta la misma selección otra vez para ver **Replayed** y el mismo ID.
3. Usa los siguientes comandos de PowerShell para crear archivos sintéticos adicionales.

   ```powershell
   $dashboardFixtures = Join-Path ([System.IO.Path]::GetTempPath()) "fiscal-dashboard-$([guid]::NewGuid())"
   New-Item -ItemType Directory -Path $dashboardFixtures | Out-Null
   Set-Content -LiteralPath (Join-Path $dashboardFixtures 'malformed.json') -Value '[' -Encoding ascii
   $dashboardHeader = 'invoice_id,issued_on,customer_id,currency,net_amount,tax_amount,total_amount'
   $dashboardUsdRows = @(
       $dashboardHeader
       'DEMO-USD-01,2026-01-15,DEMO-USD-CUSTOMER,USD,25.00,0.00,25.00'
       'DEMO-USD-02,2026-02-01,DEMO-USD-CUSTOMER,USD,0.00,0.00,0.00'
   )
   Set-Content -LiteralPath (Join-Path $dashboardFixtures 'usd.csv') -Value $dashboardUsdRows -Encoding ascii
   $dashboardLimitRows = @($dashboardHeader) + (@($dashboardUsdRows[1]) * 10001)
   Set-Content -LiteralPath (Join-Path $dashboardFixtures 'silver-limit.csv') -Value $dashboardLimitRows -Encoding ascii
   $dashboardFixtures
   ```

4. Carga `malformed.json` y `usd.csv`. Selecciónalos junto con los dos archivos de ejemplo del repositorio y ejecuta el pipeline. El archivo malformado aparece como **Document rejected** y su actividad de Silver figura como completada. Gold cuenta un documento rechazado y muestra los totales en EUR y USD por separado. Para USD hay dos facturas con `25.00` de importe neto, `0.00` de IVA y `25.00` de importe bruto, con grupos de IVA separados para `0.00%` y **Undefined**.
5. Carga `silver-limit.csv` y ejecuta el pipeline con esa única ingesta. Bronze acepta el archivo. La respuesta HTTP 200 indica que Silver falló con `silver_limit_exceeded` y que Gold quedó bloqueado. El panel omite las consultas a Gold.
6. Con Angular en ejecución, detén la API e intenta cargar un archivo. El panel muestra un error. Reinicia la API, pulsa **Retry upload** y comprueba que se envían la misma clave de idempotencia y los mismos bytes del archivo.
7. Para repetir la prueba con Azurite, detén la API y ejecuta `docker compose up -d` desde la raíz del repositorio. Configura `$env:Storage__Provider = 'AzureBlob'` en la terminal de la API y vuelve a iniciarla con el mismo comando. Actualiza el panel y repite la carga de los dos archivos de ejemplo, la ejecución y el reintento. Los dos proveedores comparten la configuración de Angular. Para volver al sistema de archivos, configura `$env:Storage__Provider = 'FileSystem'` antes de reiniciar la API. Consulta [Ejecutar el proveedor Blob con Azurite](#ejecutar-el-proveedor-blob-con-azurite).

Ejecuta las comprobaciones del frontend desde `src/FiscalDataPlatform.Dashboard`.

```powershell
npm test -- --watch=false
npm run build -- --configuration production
```

El panel conserva los ID de las ingestas cargadas, las selecciones y las claves de reintento pendientes en la página activa. Recargar la página inicia una sesión nueva. Los archivos y las instantáneas publicados permanecen en el proveedor configurado. El pipeline devuelve los estados finales cuando termina la petición. Los límites de carga y procesamiento se definen en la configuración de la API.

## Importar un archivo sintético en Bronze

Inicia la API en `Development` como se indica arriba y conéctate directamente a la interfaz de bucle local. Bronze acepta un cuerpo binario con `application/octet-stream` y determina el formato por la extensión final `.csv` o `.json`. En `X-Invoice-Filename`, usa codificación porcentual para los espacios y los demás caracteres que estén fuera del conjunto de caracteres no reservados de URI. La API conserva todos los bytes admitidos, incluidos los de registros duplicados o inválidos.

Ejecuta este ejemplo en PowerShell con un archivo sintético llamado `synthetic.csv` en el directorio actual.

```powershell
$baseUrl = 'http://localhost:5080'
$importKey = [guid]::NewGuid().ToString()
$metadata = curl.exe --fail-with-body --silent --show-error --request POST `
  --header 'Content-Type: application/octet-stream' `
  --header 'X-Invoice-Filename: synthetic.csv' `
  --header "Idempotency-Key: $importKey" `
  --data-binary '@synthetic.csv' "$baseUrl/api/bronze/ingestions" | ConvertFrom-Json
$ingestionUrl = "$baseUrl/api/bronze/ingestions/$($metadata.ingestionId)"
curl.exe --fail-with-body --silent --show-error $ingestionUrl
curl.exe --fail-with-body --silent --show-error --output retrieved.csv "$ingestionUrl/content"
(Get-FileHash -Algorithm SHA256 -LiteralPath 'retrieved.csv').Hash -ieq $metadata.sha256
```

Conserva la clave de importación al reintentar una carga. Si envías el mismo nombre de archivo y los mismos bytes con esa clave, la API devuelve HTTP 200 y los metadatos originales. Si cambias el nombre o los bytes y mantienes la clave, devuelve HTTP 409. Una clave nueva crea una ingesta independiente.

`Bronze__MaxUploadBytes` modifica el límite predeterminado de 10 MiB. `Bronze__RootPath` selecciona una ruta absoluta a un directorio privado en un volumen local. Por defecto, Bronze usa `FiscalDataPlatform/bronze` dentro del directorio de datos locales del usuario. Limita la escritura a la cuenta de la aplicación, mantén el directorio fuera de las rutas que sirven archivos estáticos y usa un volumen que permita publicar directorios dentro del mismo volumen sin sobrescribirlos. Si trabajas dentro del repositorio, usa `.local/bronze`, que Git ignora. Con el servicio detenido, elimina solo las entradas abandonadas dentro de `staging`. Conserva `committed` para consultar y volver a procesar archivos.

Las pruebas de almacenamiento de Bronze y Silver cubren la publicación concurrente entre procesos, la recuperación y los enlaces a directorios en Windows y en un sistema de archivos privado de Docker sobre Linux. Comprueba por separado la publicación y los permisos en el volumen de despliegue.

## Procesar una ingesta de Bronze en Silver

Ejecuta la API en `Development` en la interfaz de bucle local. Carga `samples/bronze/invoices.csv` o `samples/bronze/invoices.json` a través de la API de Bronze con una clave de importación nueva por archivo. Conserva los `$metadata` que devuelve la carga y ejecuta la operación de Silver v1.

```powershell
$silverUrl = "$baseUrl/api/silver/ingestions/$($metadata.ingestionId)/processing/v1"
Invoke-RestMethod -Method Post -Uri $silverUrl
$result = Invoke-RestMethod -Method Get -Uri $silverUrl
$result.counts
$result.rejected
```

Cada archivo de ejemplo contiene cinco registros. Se aceptan dos, uno se marca como duplicado y se rechazan otros dos. Los resultados indican la posición lógica del registro, contando desde uno. Silver verifica el SHA-256 de Bronze antes de procesar y conserva los archivos de Bronze. La deduplicación se realiza dentro de cada ingesta con los identificadores normalizados de cliente y factura.

La petición POST sin cuerpo devuelve HTTP 201 y un encabezado `Location` con la ruta del resultado la primera vez que se completa. Un reintento idéntico que supera la verificación devuelve HTTP 200. Un documento irrecuperable devuelve HTTP 422 con `invalid_document` y un encabezado `Location` con la ruta del rechazo. Un fallo de integridad devuelve HTTP 422 con `bronze_integrity_mismatch`. GET devuelve el resultado guardado o HTTP 404 si no existe. Puedes reutilizar el mismo ID de ingesta y la misma versión de reglas si se pierde la respuesta o se produce un fallo temporal.

Los límites predeterminados son 10 MiB de tamaño y 10 000 registros lógicos. Para reducirlos, configura `Silver__MaxInputBytes` o `Silver__MaxRecords` con valores positivos antes de iniciar la API. Los archivos que superen los límites configurados devuelven HTTP 413.

Configura `Silver__RootPath` con una ruta local absoluta a un directorio privado e independiente. Por defecto, Silver usa `FiscalDataPlatform/silver` dentro del directorio de datos locales del usuario. Usa un volumen que permita mover archivos dentro del mismo directorio sin sobrescribirlos en Windows o crear enlaces duros de forma atómica en Unix. Silver solo puede publicar si la operación correspondiente está disponible. Cada resultado se guarda en `<ingestionId>/v1.json` dentro del directorio raíz de Silver. Con el servicio detenido, elimina solo los archivos `*.tmp` abandonados en los directorios de resultados de Silver.

## Generar y consultar una instantánea de Gold

Ejecuta la API en `Development` y conéctate directamente a la interfaz de bucle local. Cuando Silver publique los resultados, selecciona los ID de las ingestas que quieres incluir en el informe. Usa una única versión de reglas de Silver para toda la instantánea. Gold v1 admite Silver `v1`. El ejemplo utiliza los `$metadata` de una carga que ya se ha procesado en Silver.

```powershell
$manifest = @{ silverRulesVersion = 'v1'; ingestionIds = @($metadata.ingestionId) } | ConvertTo-Json
$gold = Invoke-RestMethod -Method Post -Uri "$baseUrl/api/gold/snapshots/v1" -ContentType 'application/json' -Body $manifest
$snapshotUrl = "$baseUrl/api/gold/snapshots/v1/$($gold.snapshotId)"
Invoke-RestMethod -Method Get -Uri $snapshotUrl
Invoke-RestMethod -Method Get -Uri "$snapshotUrl/aggregates"
Invoke-RestMethod -Method Get -Uri "$snapshotUrl/quality"
```

La primera publicación mediante POST devuelve HTTP 201 y la ruta de la instantánea en el encabezado `Location`. Un reintento con la misma selección y versión devuelve HTTP 200 y el mismo `Location`, aunque cambie el orden de los ID. Si falta un resultado seleccionado, devuelve HTTP 404. El rechazo publicado de un documento se refleja únicamente en las métricas de calidad. Las peticiones GET de una instantánea funcionan aunque los archivos de origen ya no estén disponibles.

La respuesta de agregados contiene totales por moneda y desgloses por cliente, mes de emisión, tipo efectivo de IVA y una combinación de los tres. Cada fila devuelve un entero en `invoiceCount` y cadenas con dos decimales en `netAmount`, `vatAmount` y `grossAmount`. Cuando el importe neto es positivo, el tipo efectivo de IVA se calcula como `100 × IVA ÷ neto`. El resultado se redondea una vez a una centésima de punto porcentual. Si cae justo en el punto medio, se redondea alejándose de cero. El tipo refleja la proporción observada en la factura. Los desgloses que incluyen el tipo de IVA agrupan por el valor redondeado y usan un grupo `null` para las facturas con importe neto cero. La agrupación conserva los importes originales.

La respuesta de calidad incluye los resultados por documento, los resultados y recuentos por motivo de las filas de Silver, y las decisiones de Gold. Las copias equivalentes aceptadas en distintas ingestas cuentan una sola vez. Gold excluye todas las facturas aceptadas que compartan una identidad en conflicto. La trazabilidad por fila y las huellas de los orígenes permanecen en la instantánea privada.

La generación de Gold admite hasta 16 KiB por petición HTTP, 100 ingestas, 64 MiB por resultado de Silver y 100 000 filas de Silver en toda la selección. Configura `Gold__RootPath` con una ruta local absoluta a un directorio privado e independiente. El valor predeterminado es `FiscalDataPlatform/gold` dentro del directorio de datos locales del usuario. Los archivos publicados se guardan en `v1/<snapshotId>.json`, en un volumen que admita el mismo mecanismo de publicación atómica que Silver. Conserva las instantáneas publicadas y elimina solo los archivos `*.tmp` abandonados mientras el servicio esté detenido.

## Ejecutar el pipeline local de Bronze a Gold

En `Development`, envía `POST /api/pipelines/bronze-silver-gold` directamente a la interfaz de bucle local. El objeto JSON debe contener únicamente la propiedad `ingestionIds`, que distingue mayúsculas de minúsculas. Indica entre 1 y 100 ID únicos de ingestas de Bronze en el orden en que Silver debe procesarlos. Gold se ejecuta cuando todas las actividades de Silver se completan correctamente.

El resumen de ejecución con HTTP 200 devuelve el campo `status` de cada actividad con el valor `completed`, `failed` o `blocked`. Las actividades completadas de Silver y Gold incluyen `publicationDisposition` con el valor `published` para un resultado recién publicado o `replayed` para uno reutilizado. Las actividades fallidas o bloqueadas omiten ese campo. Si Silver publica o reutiliza un resultado, también indica `silverBusinessStatus` con el valor `completed` o `document_rejected`.

### Probar una ejecución correcta, un reintento y un fallo

Inicia la API en `Development` en el puerto 5080 como se indica en [Ejecutar y probar el backend en local](#ejecutar-y-probar-el-backend-en-local). Ejecuta los siguientes bloques de PowerShell en orden desde la raíz del repositorio en una segunda terminal. El ejemplo usa archivos sintéticos y el proveedor de sistema de archivos predeterminado. También puedes usar el [proveedor local de Azurite](#ejecutar-el-proveedor-blob-con-azurite).

Importa los dos archivos de ejemplo, cada uno con una clave de importación nueva, y ejecuta Silver y Gold en una sola petición. Usa los ID que devuelve la API de Bronze para la selección.

```powershell
$baseUrl = 'http://127.0.0.1:5080'

function Add-SyntheticBronze($name, $content) {
    $importKey = [guid]::NewGuid().ToString()
    $response = curl.exe --fail-with-body --silent --show-error --request POST `
        --header 'Content-Type: application/octet-stream' `
        --header "X-Invoice-Filename: $name" `
        --header "Idempotency-Key: $importKey" `
        --data-binary $content "$baseUrl/api/bronze/ingestions"
    if ($LASTEXITCODE -ne 0) { throw "Bronze upload failed for $name" }
    ($response | ConvertFrom-Json).ingestionId
}

function Invoke-BronzeToGold($ids) {
    $selection = @{ ingestionIds = $ids } | ConvertTo-Json -Compress
    Invoke-RestMethod -Method Post -Uri "$baseUrl/api/pipelines/bronze-silver-gold" `
        -ContentType 'application/json' -Body $selection
}

$csvId = Add-SyntheticBronze 'invoices.csv' '@samples/bronze/invoices.csv'
$jsonId = Add-SyntheticBronze 'invoices.json' '@samples/bronze/invoices.json'
$run = Invoke-BronzeToGold @($csvId, $jsonId)
$run.status
$run.activities | Select-Object name, status, silverBusinessStatus, publicationDisposition
$run.goldReference.snapshotId
$run.correlationId
```

El resultado esperado es `completed` con tres actividades marcadas como `published`. Silver procesa primero el CSV, después el JSON y finalmente se ejecuta Gold. Busca el `correlationId` devuelto en la entrada `Pipeline execution finished` del registro de la terminal de la API.

Repite la misma selección para reutilizar los resultados. Deben aparecer tres actividades marcadas como `replayed` y la comparación de ID de instantánea debe devolver `True`. Si una ejecución anterior se detuvo a mitad del proceso, resuelve la causa y vuelve a enviar la selección completa. La API reutiliza los resultados ya publicados y puede publicar los pendientes.

```powershell
$replay = Invoke-BronzeToGold @($csvId, $jsonId)
$replay.activities | Select-Object name, status, publicationDisposition
$replay.goldReference.snapshotId -eq $run.goldReference.snapshotId
```

Importa un documento JSON sintético malformado para ver cómo se publica un rechazo. Su actividad de Silver devuelve `status: completed` y `silverBusinessStatus: document_rejected`. Gold se completa y contabiliza un documento rechazado en los resultados de calidad.

```powershell
$rejectedId = Add-SyntheticBronze 'malformed.json' '['
$rejectedRun = Invoke-BronzeToGold @($csvId, $rejectedId)
$rejectedRun.activities | Select-Object name, status, silverBusinessStatus, publicationDisposition
$qualityUrl = "$baseUrl/api/gold/snapshots/v1/$($rejectedRun.goldReference.snapshotId)/quality"
(Invoke-RestMethod -Uri $qualityUrl).quality.sources.documentRejected
```

Prueba con un ID de formato válido que no corresponda a ninguna ingesta de Bronze. El pipeline devuelve HTTP 200 con `status: failed` para la ejecución. La actividad de Silver cuyo origen falta indica `bronze_ingestion_not_found`, la siguiente actividad de Silver puede completarse y Gold devuelve `blocked`. Las peticiones malformadas y los fallos inesperados de procesamiento generan respuestas HTTP de error.

```powershell
$missingId = [guid]::NewGuid().ToString('N') + [guid]::NewGuid().ToString('N')
$failedRun = Invoke-BronzeToGold @($missingId, $csvId)
$failedRun.status
$failedRun.activities | Select-Object name, status, failureCode
```

### Equivalencia del flujo local en Azure Data Factory

El orquestador de .NET ejecuta el recorrido en local. El siguiente JSON es un ejemplo didáctico para entender el flujo de control de Azure Data Factory (ADF). Puedes seguir la guía con el backend local, sin iniciar el servicio de Azure.

| Concepto de ADF | Correspondencia con este proyecto |
| --- | --- |
| Pipeline y actividades | La petición local inicia una ejecución. Silver se ejecuta una vez por cada ingesta de Bronze seleccionada y Gold es la actividad final. Un pipeline de ADF agrupa estas unidades de trabajo. |
| Parámetros | La petición local incluye la lista ordenada `ingestionIds`. ADF puede recibir la misma selección como parámetro de tipo array. |
| ForEach y dependencias | Un ForEach secuencial de ADF representa el bucle de Silver. La dependencia `Succeeded` del bucle representa la condición que debe cumplirse para ejecutar Gold. |
| Políticas de reintento | ADF puede reintentar las actividades fallidas que cumplan la política configurada. En el recorrido local, el cliente vuelve a enviar la misma selección y los procesadores reutilizan los resultados publicados. |
| Gestión de fallos | ADF puede seguir distintas ramas según el estado de la actividad y usar una actividad Fail para señalar un fallo lógico. La API local indica los fallos reconocidos en el resumen de ejecución. Publicar el rechazo de un documento cuenta como una actividad de Silver completada. |
| Servicios vinculados y conjuntos de datos | Un servicio vinculado describe la conexión a un almacén de datos o servicio de cómputo. Un conjunto de datos identifica lo que usa una actividad, por ejemplo, un archivo o carpeta que usa una actividad Copy. En este proyecto, la configuración selecciona el proveedor y los ID de Bronze identifican las entradas ya publicadas. |
| Entorno de ejecución de integración | ADF usa este entorno para mover datos, despachar actividades o ejecutar tareas de cómputo compatibles. En local, el proceso de .NET ejecuta el procesamiento fiscal. Azurite ofrece emulación opcional de almacenamiento Blob. |
| Supervisión | El monitor de ADF muestra las ejecuciones de los pipelines y las actividades. El resumen local indica el orden de las actividades, su resultado y si publicaron o reutilizaron datos. El ID de correlación vincula el resumen al registro estructurado de la API. |

[Pipelines y actividades](https://learn.microsoft.com/en-us/azure/data-factory/concepts-pipelines-activities) · [ForEach](https://learn.microsoft.com/en-us/azure/data-factory/control-flow-for-each-activity) · [Gestión de fallos](https://learn.microsoft.com/en-us/azure/data-factory/tutorial-pipeline-failure-error-handling) · [Conjuntos de datos y servicios vinculados](https://learn.microsoft.com/en-us/azure/data-factory/concepts-datasets-linked-services) · [Entornos de ejecución de integración](https://learn.microsoft.com/en-us/azure/data-factory/concepts-integration-runtime) · [Supervisión](https://learn.microsoft.com/en-us/azure/data-factory/monitor-visually)

```json
{
  "name": "BronzeToGoldIllustration",
  "properties": {
    "description": "Ejemplo didáctico del flujo de control. Las actividades Wait representan las llamadas a los procesadores locales.",
    "parameters": {
      "ingestionIds": { "type": "Array" }
    },
    "activities": [
      {
        "name": "ForEachSilverInput",
        "type": "ForEach",
        "typeProperties": {
          "isSequential": true,
          "items": {
            "value": "@pipeline().parameters.ingestionIds",
            "type": "Expression"
          },
          "activities": [
            {
              "name": "SilverPlaceholder",
              "type": "Wait",
              "typeProperties": { "waitTimeInSeconds": 1 }
            }
          ]
        }
      },
      {
        "name": "GoldPlaceholder",
        "type": "Wait",
        "dependsOn": [
          {
            "activity": "ForEachSilverInput",
            "dependencyConditions": ["Succeeded"]
          }
        ],
        "typeProperties": { "waitTimeInSeconds": 1 }
      }
    ]
  }
}
```

`ForEachSilverInput` lee `ingestionIds` y ejecuta `SilverPlaceholder` una vez por elemento en orden. Una actividad de ADF podría leer el elemento actual mediante `@item()`. `GoldPlaceholder` solo se ejecuta si el bucle devuelve `Succeeded`. Las actividades `Wait` se limitan a esperar. Usa los ejemplos de la API local para observar el rechazo de un documento, un fallo de procesamiento y la reutilización de resultados. [Actividad Wait de ADF](https://learn.microsoft.com/en-us/azure/data-factory/control-flow-wait-activity) · [Ramas de error en ADF](https://learn.microsoft.com/en-us/azure/data-factory/tutorial-pipeline-failure-error-handling)

## Ejecutar el proveedor Blob con Azurite

El sistema de archivos es el proveedor de almacenamiento predeterminado. Para probar los mismos flujos de la API en `Development` con contenedores Blob privados, inicia Azurite en Docker y ejecuta la API en el equipo anfitrión. Compose abre el puerto Blob en `127.0.0.1:10000` y guarda los datos del emulador en el volumen con nombre `azurite-data`. El SDK usa internamente la cuenta pública de desarrollo de Azurite. Todo se ejecuta en local, sin suscripción a Azure, credenciales de nube ni recursos alojados.

```powershell
docker compose config --quiet
docker compose up -d
$env:Storage__Provider = 'AzureBlob'
dotnet run --project src/FiscalDataPlatform.Api -c Release --no-launch-profile -- --environment Development --urls http://127.0.0.1:5080
```

En otra terminal, ejecuta las peticiones de carga a Bronze, procesamiento en Silver y generación de instantáneas de Gold contra el puerto 5080 con datos sintéticos. El proveedor crea cada contenedor privado en el primer uso que lo requiera. Los nombres predeterminados son `bronze`, `silver` y `gold`. Para cambiarlos, configura `Storage__AzureBlob__BronzeContainer`, `Storage__AzureBlob__SilverContainer` o `Storage__AzureBlob__GoldContainer` antes de iniciar la API. Los tres nombres deben ser válidos y distintos. La configuración de este proveedor se limita al emulador local. El proveedor seleccionado se aplica a todas las capas. Para volver a los datos del sistema de archivos, asigna `FileSystem` a `Storage__Provider` o elimina esa variable antes de volver a iniciar la API.

Ejecuta estos comandos desde la raíz del repositorio para incluir los casos de integración de Azurite en el conjunto completo de pruebas. Los casos usan contenedores aislados. Si los activas expresamente y Azurite no está disponible, la ejecución falla.

```powershell
docker compose up -d
$env:FISCAL_TEST_AZURITE = '1'
dotnet test FiscalDataPlatform.slnx -c Release
Remove-Item Env:FISCAL_TEST_AZURITE
```

Para comprobar la persistencia, guarda la clave de importación de una carga sintética y las rutas de los recursos de Bronze, Silver y Gold. Detén la API, ejecuta `docker compose up -d --force-recreate azurite` y vuelve a iniciar la API con la misma configuración del proveedor. Consulta los tres recursos y reenvía la carga, la petición de Silver y el manifiesto de Gold. Los resultados existentes conservan sus identificadores y las peticiones idénticas reutilizan los resultados publicados. `docker compose down` conserva el volumen con nombre. `docker compose down --volumes` elimina los datos del emulador. Úsalo solo para restablecer datos locales prescindibles.

La prueba de integración con los archivos de ejemplo puede repetir automáticamente la comprobación de persistencia. Configura `FISCAL_TEST_AZURITE=1` y `FISCAL_TEST_AZURITE_RECREATE=1` para esa ejecución. La prueba detiene brevemente el servicio Azurite del repositorio y conserva su volumen. Elimina ambas variables de entorno después de la prueba.

Las escrituras Blob se preparan en directorios privados `FiscalDataPlatform-blob-*` dentro del directorio temporal que el sistema operativo asigna al proceso. El proceso limpia sus archivos temporales al completarse, al cancelarse o al producirse un error. Tras detener todos los procesos de la API, puedes eliminar los directorios abandonados con ese prefijo. Una transferencia interrumpida puede dejar bloques sin confirmar en Azurite. Las lecturas de la aplicación solo acceden a los bloques confirmados. Conserva los blobs publicados al recuperar o reintentar una operación.

| Servicio | Alcance de las comprobaciones |
| --- | --- |
| Azurite | Comprueba localmente las operaciones Blob utilizadas, la creación condicional y la persistencia en el volumen de Docker configurado. Usa datos sintéticos y una cuenta pública de desarrollo. |
| Azure Blob Storage | El servicio administrado ofrece identidades, redes y redundancia en la nube y mide el uso de almacenamiento y peticiones. Antes de desplegar, comprueba los permisos, las versiones de API compatibles, los tiempos de espera, los reintentos y los costes en la cuenta de destino. |
| ADLS Gen2 | El espacio de nombres jerárquico añade a Blob Storage operaciones sobre directorios y listas de control de acceso (ACL). Las API de Blob también pueden operar con cuentas compatibles que usen ese espacio de nombres. Los endpoints DFS, el comportamiento de los directorios y la aplicación de las ACL requieren una verificación independiente de Azurite. |

Consulta las [diferencias entre Azurite y Azure Storage](https://learn.microsoft.com/en-us/azure/storage/common/storage-use-azurite) y la [introducción a ADLS Gen2](https://learn.microsoft.com/en-us/azure/storage/blobs/data-lake-storage-introduction).

## Desarrollo guiado por especificaciones

1. Define cada cambio funcional significativo en `openspec/changes/<change>/` con una propuesta, especificaciones de los cambios, diseño y tareas. El comportamiento vigente está documentado en `openspec/specs/`.
2. Valida el cambio con `openspec validate <change> --strict`. Revisa con una persona los requisitos, las implicaciones de las decisiones de diseño y los escenarios de aceptación. Espera la aprobación explícita para implementar.
3. Implementa el alcance aprobado, vincula las tareas y las evidencias de las pruebas con los requisitos y escenarios, y verifica el comportamiento antes de actualizar las especificaciones vigentes y archivar el cambio.
4. Obtén aprobación humana explícita antes de hacer commit o push.

## Decisiones de arquitectura pendientes

| Área | Decisiones pendientes en OpenSpec |
| --- | --- |
| Almacenamiento y persistencia | Definir la retención y el particionado, y decidir qué datos se beneficiarían de la persistencia con EF Core. |
| Reglas fiscales | Definir el futuro flujo de corrección de facturas y su efecto en las instantáneas de los informes. |
| Ejecución y entornos | Definir la orquestación alojada, los controles de acceso a la nube, la verificación y los límites de coste. |
| Verificación y operaciones | Definir los objetivos de rendimiento, la exportación de telemetría y los controles de CI en Azure DevOps. |

Consulta las [especificaciones vigentes de OpenSpec](openspec/specs/) para conocer los contratos implementados y los escenarios de aceptación. Usa solo datos sintéticos. Mantén los secretos y la configuración local fuera del control de versiones. Las instrucciones para agentes están en [AGENTS.md](AGENTS.md).

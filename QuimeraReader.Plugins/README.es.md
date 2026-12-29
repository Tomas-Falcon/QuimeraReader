# Plugins de servidor de QuimeraReader

[English](README.md) · **Español**

Un plugin es una librería .NET que el servidor de QuimeraReader carga al arrancar. Puede registrar servicios en el
contenedor de inyección de dependencias del servidor y, con ellos, conectarse a los puntos de extensión que ofrece. El
diseño y el modelo de seguridad están en [adr/0002](../adr/0002-plugins-y-claves-de-api.md); el punto de extensión de
formatos de libro, en [adr/0003](../adr/0003-formatos-de-libro-como-plugins.md).

## Catálogo de plugins

| Plugin | Id | Qué añade | Estado | Descarga |
|---|---|---|---|---|
| [Cómics y manga](QuimeraReader.Plugins.Comics) | `quimera.comics` | CBZ, CBR y CB7 con visor de páginas (página a página, manga, doble página, cascada para webtoons), lectura sin conexión y metadatos de AniList, MangaDex y Comic Vine. | **Oficial**, incluido en el servidor | [Última versión](https://github.com/Tomas-Falcon/QuimeraReader/releases/latest/download/quimera.comics.zip) · [versión de desarrollo](https://github.com/Tomas-Falcon/QuimeraReader/releases/download/dev-latest/quimera.comics.zip) |

### Descargas

Cada versión publica los plugins oficiales como un `.zip` listo para instalar, con un nombre fijo (`quimera.comics.zip`):
los enlaces de arriba siempre llevan al más nuevo. *Última versión* es la de la última versión estable; la *versión de
desarrollo* se rehace con cada cambio en la rama `dev`. El número de versión está en el `plugin.json` del zip. Todos los
archivos de cada versión están en la [página de Releases](https://github.com/Tomas-Falcon/QuimeraReader/releases).

Un plugin incluido no hace falta descargarlo: ya viene con el servidor. El `.zip` sirve para actualizarlo antes de la
próxima versión del servidor (mismo id, versión mayor) o para recuperarlo si lo quitaste de una compilación propia.

Para instalar un `.zip` descargado: *Ajustes → Sistema → Plugins → Elegir .zip*, y reinicia. Mientras no exista la firma
de plugins (mira [Plugins oficiales](#plugins-oficiales)), un `.zip` cuenta como sin firmar: necesita
`QUIMERA_PLUGINS=true`, `QUIMERA_PLUGINS_DEV=true` y el interruptor *Permitir plugins sin firmar*, como cualquier plugin
externo, y solo se carga mientras sigan activos. Si los apagas, la actualización de un plugin incluido deja paso a la
versión incluida.

¿Quieres añadir el tuyo? Abre un issue o un pull request con un enlace a su repositorio: los plugins de la comunidad
también aparecerán aquí, indicados como tales. Un plugin de la comunidad nunca pasa a ser **Oficial**: esa etiqueta es
para los que publica el proyecto (y, cuando exista la firma, firma).

| Carpeta | Qué es |
|---|---|
| [`QuimeraReader.Plugins.Abstractions`](QuimeraReader.Plugins.Abstractions) | Los contratos: lo único que un plugin debe referenciar. |
| [`QuimeraReader.Plugins.Comics`](QuimeraReader.Plugins.Comics) | El plugin de cómics y manga. Incluido en el servidor, y el ejemplo de referencia. |

## Gestionar plugins

Todo se hace desde *Ajustes → Sistema → Plugins* (solo administradores). Un plugin cargado no se puede descargar de
memoria con el servidor en marcha, así que cada cambio se prepara y se aplica en el siguiente reinicio; la pantalla lo
dice y ofrece un botón para reiniciar (con `restart: unless-stopped` de Docker, el contenedor vuelve solo).

| Acción | Cómo | Notas |
|---|---|---|
| **Activar o desactivar** | El interruptor de cada plugin. | También los incluidos. No se borra nada (mira abajo). |
| **Instalar o actualizar** | *Elegir .zip*: `plugin.json` y sus `.dll`, en la raíz del zip o dentro de una carpeta. | Se valida antes de aceptarlo (manifiesto, contrato, la `.dll` principal, tamaño, nada fuera de su carpeta). Sustituye a la versión instalada al reiniciar. |
| **Actualizar un plugin oficial sin una versión nueva del servidor** | Instala un `.zip` con el **mismo id** que el incluido y una **versión mayor**. | Sustituye al incluido; si no se puede cargar, se usa el incluido. |
| **Desinstalar** | *Desinstalar*, en cada plugin externo. | Los incluidos solo se pueden desactivar. *Deshacer* cancela una instalación o desinstalación pendiente. |
| **Configurar** | El botón *Ajustes* del plugin (una clave de API…). | Los secretos nunca vuelven a las apps. Se conservan con el plugin apagado. |

**Qué pasa con los libros de un plugin apagado o desinstalado.** No se borra nada. El servidor recuerda qué plugin abría
cada extensión, así que esos libros siguen en la biblioteca y las apps muestran *Necesita el plugin «…»* en vez de
intentar abrirlos; no se pueden subir ni importar archivos nuevos de ese formato, y la auditoría de archivos perdidos no
los señala. Al reactivar el plugin todo vuelve a funcionar.

**Dos plugins para la misma extensión** (por ejemplo, una versión de la comunidad del de cómics): gana el primero
registrado (los incluidos van antes) y *Ajustes* muestra el conflicto en *Formatos de los plugins*. Para usar el otro,
desactiva el que no quieras.

**Descargar desde la lista.** Con `QUIMERA_PLUGINS=true`, *Ajustes → Sistema → Plugins* también muestra los plugins que
puedes descargar y señala los instalados que tienen una versión más nueva. El servidor descarga el paquete por https,
compara su SHA-256 con el de la lista y lo prepara como un `.zip` subido a mano. El hash demuestra que el archivo es el
de la lista, no que sea seguro: un plugin descargado sigue las mismas reglas que cualquier otro externo. La lista es un
`plugins.json` publicado con cada versión; `QUIMERA_PLUGINS_CATALOG` hace que el servidor use otra (https):

```json
{ "plugins": [ {
  "id": "yo.miformato", "name": "Mi formato", "author": "Yo", "version": "1.0.0", "contract": "1.0",
  "description": "Lee archivos .myf.", "homepage": "https://example.com",
  "downloadUrl": "https://example.com/MiPlugin-1.0.0.zip", "sha256": "<64 caracteres hexadecimales>"
} ] }
```

Para añadir el tuyo a la lista del proyecto, abre un pull request con una entrada como esta en
[`catalog.json`](catalog.json).

Para instalar plugins externos hace falta `QUIMERA_PLUGINS=true`. Mientras no exista la firma, todo plugin externo cuenta
como **sin firmar** y solo se carga con `QUIMERA_PLUGINS_DEV=true` y *Permitir plugins sin firmar* activado.

## Lectura sin conexión

**Decide el plugin.** Los plugins se ejecutan en el servidor y las apps nunca ejecutan su código, así que las apps
ofrecen formas genéricas de guardar un libro en el dispositivo y cada formato elige una en su manejador (contrato 1.3):

```csharp
public OfflineMode Offline => OfflineMode.Pages;   // por defecto: OfflineMode.None
```

| `OfflineMode` | Qué hacen las apps |
|---|---|
| `None` (por defecto) | Nada: la ficha del libro no ofrece *Disponible sin conexión*. Un formato nunca se copia a los dispositivos si su plugin no lo pide. |
| `Pages` | Cuando alguien activa *Disponible sin conexión*, las apps (web, Android, Windows y escritorio) guardan todas las páginas y su índice, y el visor las lee del dispositivo. Requiere `ReaderKind.Pages`. |

Las páginas que se guardan son las que entrega tu origen de páginas en `IPageSource.OpenOfflinePage(index)`, servidas en
`api/media/books/{id}/offline-pages/{n}` solo si tu formato lo permite. Por defecto es la misma imagen que `OpenPage`;
redefínelo para entregar otra cosa a los dispositivos (más pequeña, recomprimida, sin marca de agua…). El servidor dice a
las apps qué permite cada libro en su campo `offline` (`file` para EPUB y audio, `pages` o `none`), de modo que se puede
añadir un modo nuevo al contrato sin que las apps lo adivinen por el formato.

> **Atención:** un plugin se ejecuta dentro del servidor con sus mismos permisos: puede leer tu biblioteca, tu base de
> datos y tus usuarios. Instala solo plugins de confianza.

## Puntos de extensión (contrato 1.4)

| Contrato | Qué te da |
|---|---|
| `IQuimeraPlugin` | Punto de entrada. `ConfigureServices(IServiceCollection)` se ejecuta antes de que arranque el servidor. |
| `IBookFormatHandler` | Un formato de libro nuevo: el escáner y la subida reconocen sus extensiones, la importación lee sus metadatos y su portada, y el servidor sirve sus páginas. |
| `IPageSource` | Las páginas de un libro hecho de imágenes, en orden de lectura. |
| `IBookMetadataProvider` (1.1) | Búsqueda de metadatos y portadas para los formatos del plugin, con sus propios ajustes (una clave de API…). Mira [5. Un proveedor de metadatos](#5-un-proveedor-de-metadatos-contrato-11). |
| `IBookFormatHandler.Offline`, `IPageSource.OpenOfflinePage` (1.3) | Si los libros del formato se leen sin conexión, y cómo. Mira [Lectura sin conexión](#lectura-sin-conexión). |
| `BookFileMetadata.SeriesNumberUnit`, `MetadataQuery.SeriesNumberUnit` (1.4) | Si el número dentro de la saga es un tomo, un número suelto o un capítulo. El servidor lo guarda, las apps escriben «Vol. 3» o «Cap. 120» y ordenan los capítulos sueltos después de los tomos, y los proveedores de metadatos lo reciben de vuelta. |
| `MetadataResult.SourceUrl` (1.2) | La página del resultado en el servicio. La ficha del libro cita el servicio con un enlace a ella (algunos, como Comic Vine, lo exigen). |

Los plugins no pueden cambiar la interfaz compilada de las apps. Un formato declara cómo se lee (`ReaderKind`) y las apps
usan su propio visor: hoy `ReaderKind.Pages`, un visor de imágenes que lee página a página (con modo manga y doble página)
o en cascada vertical (webtoon), con zoom. El origen de páginas puede sugerir el modo con `IPageSource.Flow`. Todo lo que
se pueda convertir en una imagen por página (cómics, libros escaneados, un PDF convertido en imágenes…) tiene la
experiencia de lectura completa sin tocar las apps.

Los demás puntos de extensión de adr/0002 (eventos, endpoints bajo `/api/plugins/{id}/`) se añadirán al contrato como
versiones menores.

## Escribir un plugin

### 1. Proyecto

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <!-- Copia las dependencias de NuGet a la carpeta de salida: viajan con el plugin -->
    <CopyLocalLockFileAssemblies>true</CopyLocalLockFileAssemblies>
  </PropertyGroup>
  <ItemGroup>
    <!-- El servidor ya tiene los contratos: no incluyas tu propia copia -->
    <Reference Include="QuimeraReader.Plugins.Abstractions">
      <HintPath>ruta/a/QuimeraReader.Plugins.Abstractions.dll</HintPath>
      <Private>false</Private>
    </Reference>
  </ItemGroup>
</Project>
```

Mientras `QuimeraReader.Plugins.Abstractions` no esté publicado en NuGet, referencia la DLL de una compilación del
servidor (o el proyecto, si trabajas dentro de este repositorio).

### 2. Punto de entrada

Exactamente una clase pública que implemente `IQuimeraPlugin`, con un constructor sin parámetros y el mismo id que
`plugin.json`:

```csharp
using Microsoft.Extensions.DependencyInjection;
using QuimeraReader.Plugins;

public sealed class MyPlugin : IQuimeraPlugin
{
    public string Id => "yo.miformato";

    public void ConfigureServices(IServiceCollection services) =>
        services.AddSingleton<IBookFormatHandler, MyFormatHandler>();
}
```

### 3. Un formato de libro

```csharp
public sealed class MyFormatHandler : IBookFormatHandler
{
    public string FormatId => "miformato";                      // lo que reciben las apps en "format"
    public IReadOnlyCollection<string> Extensions { get; } = [".myf"];
    public ReaderKind ReaderKind => ReaderKind.Pages;

    public Task<BookFileMetadata> ReadMetadataAsync(string path, CancellationToken ct = default)
    {
        // Lanza una excepción si el archivo está dañado: el escáner lo anota y no lo reintenta en bucle.
        // Todo es opcional; lo que falte sale del nombre del archivo.
        return Task.FromResult(new BookFileMetadata
        {
            Title = "…",
            Authors = ["…"],
            SeriesName = "…", SeriesVolume = 1, SeriesNumberUnit = SeriesNumberUnit.Volume,
            PageCount = 24,
            Direction = ReadingDirection.LeftToRight,
            CoverImage = File.ReadAllBytes("…"),               // normalmente, la primera página
        });
    }

    // Se abre en cada petición de página y se cierra justo después: que abrirlo cueste poco.
    public IPageSource OpenPages(string path) => new MyPages(path);
}
```

`OpenPage(index)` tiene que devolver un stream que se pueda seguir leyendo después de cerrar el `IPageSource` (una copia en
memoria o un archivo) y su tipo MIME (`image/jpeg`, `image/png`, `image/webp`…).

El plugin de cómics es un ejemplo completo: [`ComicBookFormatHandler`](QuimeraReader.Plugins.Comics/ComicBookFormatHandler.cs)
y [`ComicArchive`](QuimeraReader.Plugins.Comics/ComicArchive.cs), con sus pruebas en
[`QuimeraReader.Tests/Plugins`](../QuimeraReader.Tests/Plugins).

### 4. Manifiesto

`plugin.json`, junto a las DLL:

```json
{
  "id": "yo.miformato",
  "name": "Mi formato",
  "author": "Yo",
  "version": "1.0.0",
  "description": "Lee archivos .myf.",
  "contract": "1.0",
  "assembly": "MyPlugin.dll",
  "permissions": [ "book-formats" ]
}
```

- `id`: letras, números, `.`, `-` y `_`, empezando por letra o número y sin acabar en punto (100 como máximo). Único: un
  plugin con el id de otro ya cargado se omite.
- `contract`: la versión mínima del contrato que necesitas. El servidor carga el plugin si la versión mayor coincide y su
  versión menor es igual o más nueva. Si no, avisa de la diferencia y no lo carga. Un plugin con proveedores de metadatos
  necesita `"1.1"`.
- `assembly`: la DLL con tu `IQuimeraPlugin`, en la carpeta del plugin.

### 5. Un proveedor de metadatos (contrato 1.1)

Un formato puede traer su propia búsqueda de metadatos. Registra uno o más `IBookMetadataProvider` en
`ConfigureServices`:

```csharp
services.AddSingleton<IBookMetadataProvider, MyProvider>();

public sealed class MyProvider : IBookMetadataProvider
{
    public string Id => "yo.miformato.mifuente";          // único; se usa para sus ajustes
    public string Name => "Mi fuente";                    // se muestra como origen de los datos
    public IReadOnlyCollection<string> FormatIds => ["miformato"]; // el IBookFormatHandler.FormatId que atiende
    public IReadOnlyList<PluginSetting> Settings =>
        [new PluginSetting("ApiKey", new PluginText("API key", "Clave de API"), Secret: true)];

    public Task<IReadOnlyList<MetadataResult>> SearchAsync(MetadataQuery query, CancellationToken ct) => ...;
}
```

- El servidor usa los proveedores de un plugin **solo** con los libros de sus formatos, y **en lugar de** los del núcleo
  (Google Books, Open Library…): los servicios de libros, sin ISBN, relacionaban los cómics con obras que no eran. Los
  EPUB siguen usando los del núcleo.
- Se usan al importar un libro o completar sus metadatos (`Interactive = false`: el primer resultado cuyos autores
  coincidan se aplica sin revisión) y en la búsqueda de portadas y metadatos (`Interactive = true`: elige el usuario).
  Devuelve solo coincidencias seguras cuando `Interactive` sea false.
- `MetadataQuery` lleva el título o el texto del usuario, la saga y el número del archivo, los autores conocidos, el nombre
  original del archivo, lo que el archivo dice que es el libro (`Categories`) y **solo los ajustes de este proveedor**.
- Los ajustes los rellena un administrador en *Ajustes → Sistema → Plugins* y se guardan en `SystemSettings` como
  `plugin:{providerId}:{key}`. Los secretos nunca vuelven a las apps. Un proveedor nunca recibe otros ajustes.
- Un proveedor que lanza una excepción o tarda más de 20 segundos se omite: no puede romper una importación.
- Pide solo metadatos y direcciones de portadas. Nunca descargues contenido (páginas, capítulos) de un servicio ajeno.
- Respeta las condiciones del servicio: límites de peticiones, caché y atribución. Rellena `SourceUrl` (solo https) para
  que la ficha del libro lo enlace. El `ComicVineLimiter` del plugin de cómics es un ejemplo (peticiones por hora, espera
  entre ellas, caché y pausa cuando el servicio avisa de que vas demasiado rápido).

`IBookFormatHandler` también tiene `ReadMetadataAsync(path, originalFileName)`, con una implementación por defecto: las
subidas se leen de un archivo temporal, y aquí es donde un formato recibe el nombre real (el plugin de cómics saca la saga
y el número de «Invencible #14-19.cbr»).

`BookFileMetadata` (1.1) también lleva `SeriesVolumeEnd` (el último número de un rango como «#14-19»), `Universe` y
`Publisher`; `MetadataResult` lleva `Universe` y `Publisher`. El servidor pone el universo en la saga del libro cuando no
tiene ninguno (o en el libro si no tiene saga): qué es el universo lo decide el plugin; el núcleo solo lo guarda.

## Empaquetar

1. `dotnet publish -c Release` y junta en una carpeta el resultado y `plugin.json`.
2. Comprime el contenido de la carpeta (`MyPlugin-1.0.0.zip`) sin `QuimeraReader.Plugins.Abstractions.dll` (el servidor
   trae la suya) e instálalo desde *Ajustes → Sistema → Plugins* (mira [Gestionar plugins](#gestionar-plugins)). También
   puedes copiar la carpeta a mano en `/config/plugins` (o `QUIMERA_PLUGINS_DIR`) y reiniciar.

*Ajustes → Sistema → Plugins* muestra cada plugin con su versión y, si no se cargó, el motivo. El log del servidor dice lo
mismo al arrancar (`Plugin … cargado` / `no cargado: …`).

### Plugins oficiales

Los plugins que publica el proyecto QuimeraReader llevan la marca **Oficial** y salen primero. Hoy son los incluidos (el
primero, el de cómics). La lista de descargas ya existe y comprueba el hash de cada paquete; falta la firma (adr/0002,
adr/0003), con la que el servidor comprobará también que el paquete es del proyecto.

## Cómo se cargan

- Los plugins incluidos (cómics) se compilan con el servidor: no son código de terceros, así que no dependen de
  `QUIMERA_PLUGINS`. Están activos salvo que un administrador los desactive.
- Cada plugin externo se carga en su propio `AssemblyLoadContext`, así que dos plugins pueden usar versiones distintas de
  la misma librería. Los contratos (`QuimeraReader.Plugins.Abstractions`) y `Microsoft.Extensions.*` se comparten con el
  servidor, de modo que tu `IBookFormatHandler` es el mismo tipo que pide el servidor.
- **Un plugin que falla no detiene el servidor.** Si tu clase o `ConfigureServices` lanzan una excepción, no se conserva
  nada de lo que registró. Si uno de tus formatos, proveedores de metadatos o `IHostedService` no se puede crear o
  arrancar, solo se queda fuera ese, y *Ajustes → Sistema → Plugins* muestra el error. Un formato tiene que declarar un
  `FormatId` y al menos una extensión, y no puede pedir `.epub`.
- Si dos plugins piden la misma extensión, gana el primero registrado (los incluidos van antes).

---
status: accepted
---
# Formatos de libro como plugins y visor de páginas genérico

QuimeraReader solo leía EPUB. Para leer cómics y manga (CBZ, CBR, CB7) se añade el primer punto de extensión real de
los plugins de adr/0002: **un formato de libro**. El plugin de cómics es el primero que lo usa.

## Decisión

- **Contratos en `QuimeraReader.Plugins.Abstractions`** (contrato 1.0): `IQuimeraPlugin` (punto de entrada,
  registra servicios), `IBookFormatHandler` (extensiones, metadatos y portada, páginas) e `IPageSource`. Es lo único
  que referencia un plugin.
- **El núcleo trata igual un EPUB y un formato de plugin.** `BookFormatRegistry` reúne los `IBookFormatHandler`
  registrados; el escáner, la subida y las copias de seguridad le preguntan por la extensión. La importación es la
  misma (duplicados por hash, caché de metadatos, organización *Autor/Saga/Título*) y el archivo conserva su
  extensión, de la que sale su formato. Sin columna nueva ni migración.
- **Las apps no cargan código de plugins** (adr/0002): un formato declara cómo se lee (`ReaderKind`) y las apps traen
  el visor. Hoy hay uno, `Pages` (una imagen por página), que sirve para cómics y para cualquier formato que se pueda
  convertir en imágenes. `GET api/books/{id}` dice `format` y `reader`; las páginas se sirven en
  `api/media/books/{id}/pages[/{n}]`.
- **El progreso viaja en el campo del CFI** como `page:N` (N desde 1) con su porcentaje: se sincroniza entre
  dispositivos con las mismas reglas que el EPUB (gana la lectura más reciente).
- **Plugins incluidos.** El de cómics se compila con el servidor y está siempre activo: no es código de terceros, así
  que no depende de `QUIMERA_PLUGINS`. Usa exactamente el mismo contrato que uno externo y sirve de ejemplo.
- **Plugins externos (fase 4 de adr/0002).** Cada subcarpeta de `/config/plugins` con `plugin.json` y sus `.dll` se
  carga en su propio `AssemblyLoadContext` al arrancar; los contratos y `Microsoft.Extensions.*` se comparten con el
  servidor. Como la firma (fase 5) aún no existe, todo plugin externo cuenta como *sin firmar*: solo se carga con
  `QUIMERA_PLUGINS`, `QUIMERA_PLUGINS_DEV` y «Permitir plugins sin firmar».

## Formatos de cómic

- CBZ, CBR y CB7 sí (SharpCompress; el tipo se detecta por el contenido). Un archivo sólido (RAR sólido, 7z) se
  descomprime una vez a una caché temporal que se poda sola.
- Carpetas de imágenes no: el escáner trabaja con archivos y una carpeta con imágenes es ambigua (cada libro de la
  biblioteca ya tiene su `cover.jpg`).
- PDF no en este plugin: necesita un renderizador nativo. Puede ser otro plugin `Pages` que convierta cada página en
  imagen.

## Metadatos en línea dentro del plugin (contrato 1.1)

Los cómics, el manga y el manhwa necesitan otras fuentes que los libros, y esa búsqueda va **dentro del plugin**: así
el núcleo no carga código de cómics que nadie más usa y otro plugin de formato puede traer la suya.

- Punto de extensión nuevo, `IBookMetadataProvider` (contrato 1.1, compatible con los plugins 1.0): un proveedor
  declara qué formatos atiende (`FormatIds`) y qué ajustes necesita (`Settings`, p. ej. una clave de API, secreta o
  no). El servidor lo adapta a sus `IMetadataProvider` (`PluginMetadataProvider`).
- `BookFormatRegistry.ProvidersFor` decide con qué se busca: para un formato de plugin, solo los proveedores de su
  plugin; para un EPUB, los del núcleo. Lo usan la importación, «completar metadatos» y el buscador de portadas.
- Los ajustes se guardan en `SystemSettings` como `plugin:{proveedor}:{clave}`, se editan en *Ajustes → Sistema →
  Plugins* con su propio endpoint y un proveedor solo recibe los suyos. Los secretos no vuelven a las apps.
- `IBookFormatHandler.ReadMetadataAsync(ruta, nombreOriginal)` (con implementación por defecto) da al formato el
  nombre real de un archivo subido, que llega como temporal: de "Invencible #14-19.cbr" salen la serie y el número.
- El plugin de cómics trae AniList y MangaDex (sin clave) y Comic Vine (con clave). Coinciden por serie y número
  (de ComicInfo, del título o del nombre del archivo), descartan títulos poco parecidos y resultados de otro autor y
  solo piden metadatos y portadas, nunca páginas.
- Una consulta dice si es **interactiva** (el usuario elige entre resultados) o no (se aplica sola). Sin interacción,
  AniList y MangaDex solo responden si el archivo dice que es manga/manhwa/manhua o se conoce el autor: probado con
  los Invincible reales, el título solo daba los datos de un manhwa coreano homónimo. Mejor sin datos que con los de
  otra obra; en el buscador siguen apareciendo.

## Universo → saga → números

El modelo ya existía (`Universe` → `Series` → `Book`, con `SeriesVolume` para ordenar), así que no hay tablas nuevas:

- `BookFileMetadata` gana `SeriesVolumeEnd` (fin de un rango como "#14-19"), `Universe` y `Publisher`, y
  `MetadataResult` gana `Universe` y `Publisher`. El plugin decide qué son; el núcleo solo los guarda con
  `SeriesAssigner` y `UniverseAssigner` (el universo va a la saga si no tiene uno, o al libro suelto; nunca pisa uno
  puesto a mano).
- El plugin de cómics saca la saga y el número de ComicInfo (`Series`/`AlternateSeries`, `Number`, `Volume`) o
  del nombre del archivo, y el universo de la editorial (`Publisher`, `Imprint`, `SeriesGroup`; "DC Comics" → "DC").
  Cada etapa o línea es su propia saga: con número, `Volume` las distingue ("Batman (2016)").
- Con los 38 Invincible reales (sin ComicInfo): tres sagas, «Invencible» (16, #1 a #50), «Invincible» (21, #51 a
  #142) y «Marvel Team-Up» (1). Sin editorial no hay universo; con ComicInfo o Comic Vine sí.

## Consecuencias

- Los cómics no consultan los proveedores de metadatos de libros (sin ISBN devolvían otra obra): usan `ComicInfo.xml`,
  el nombre del archivo y los proveedores de su plugin.
- Los cómics se leen con conexión: las apps piden las páginas al servidor y todavía no las guardan para leer sin
  conexión; la ficha lo dice en vez de ofrecer «Disponible sin conexión» y las apps no descargan el archivo.
- Un formato nuevo con otro tipo de visor (`ReaderKind` nuevo) sí exige una versión de las apps.

## Formas de leer: página a página y en cascada

El visor `Pages` tiene dos formas, y el lector cambia entre ellas con un botón:

- **Página a página** (horizontal): cómic y manga tradicionales, con sentido de lectura, doble página en pantallas
  anchas, zoom y ajuste al alto o al ancho.
- **En cascada** (vertical): todas las páginas una debajo de otra y se baja con el dedo o la rueda, como un webtoon.
  El navegador solo descarga las páginas que se acercan a la pantalla, y la página que se está leyendo se guarda
  como `page:N`, igual que en la otra forma.

Qué forma se usa al abrir un libro: lo que eligió el lector para ese libro; si no eligió, lo que indica el archivo
(`IPageSource.Flow`; el plugin de cómics devuelve cascada cuando `ComicInfo.xml` marca el libro como *Webtoon*); y si
no, página a página. Además, una página mucho más alta que ancha (una tira de webtoon) pasa el libro a cascada si el
lector no eligió otra cosa. La forma elegida en otro libro no cuenta: con ella un cómic normal se abría en cascada
(donde las flechas no pasan página) porque la última elección había sido en un webtoon.

`Flow` tiene implementación por defecto en la interfaz, así que añadirla no rompe a los plugins del contrato 1.0.

## Plugins oficiales y catálogo (pendiente)

*Ajustes → Plugins* marca como **Oficial** a los plugins que publica el proyecto y los pone primero. Hoy son los
incluidos (el de cómics es el primero). El siguiente paso, que va con la firma (fases 5 y 6 de adr/0002):

- Un **catálogo oficial** en el repositorio del proyecto (un `index.json` publicado con cada versión de plugin: id,
  versión, contrato, URL del paquete, SHA-256 y firma). Cada plugin que firmamos y subimos ahí aparece solo en
  *Ajustes → Plugins* como disponible, sin configurar nada.
- El servidor trae la clave pública del proyecto; al instalar desde el catálogo comprueba hash y firma (nivel
  *Verificado* de adr/0002), guarda el plugin en `/config/plugins` y pide reiniciar. Un paquete que no verifica no se
  instala.
- Los oficiales que hoy van incluidos podrán salir del servidor y actualizarse desde el catálogo sin esperar a una
  versión nueva.

## Gestión de plugins desde Ajustes

*Ajustes → Sistema → Plugins* permite, sin tocar el servidor:

- **Activar y desactivar** cualquier plugin, también el incluido de cómics (`Plugins_Disabled` en SystemSettings). Un
  plugin cargado no se descarga en caliente: el cambio se aplica al reiniciar, y la pantalla lo avisa con un botón para
  reiniciar.
- **Instalar o actualizar** un externo subiendo su `.zip`: se valida el manifiesto, que la `.dll` exista, el tamaño y
  que ninguna ruta salga de su carpeta; se descomprime en `/config/plugins/.staging/<id>` y sustituye a la versión
  anterior al arrancar. Un externo con el id de un incluido y una **versión mayor** lo sustituye: así se actualiza el
  oficial sin publicar el servidor (hoy, con las mismas condiciones que cualquier externo sin firmar). Si no carga, se
  usa el incluido.
- **Desinstalar** un externo (una marca en `.remove/<id>`, aplicada al arrancar). Los incluidos solo se desactivan.

**Qué pasa con los libros de un plugin apagado.** Nada se borra. El servidor recuerda qué plugin atendía cada extensión
(`Plugins_FormatOwners`), así que sus libros llegan a las apps con `Reader = "unavailable"` y `RequiredPlugin`: la ficha
dice «Necesita el plugin X» y el lector no intenta abrirlos como EPUB. No se pueden subir ni importar archivos de ese
formato, la auditoría de archivos no los da por perdidos y sus ajustes (la clave de Comic Vine) se conservan. Al
reactivarlo, todo vuelve a funcionar.

**Dos plugins para la misma extensión** (p. ej. una versión de la comunidad del de cómics): gana el primero que se
registró y Ajustes lo muestra como conflicto; para usar el otro, se desactiva el que sobra.

## Comic Vine: condiciones de uso

La API de Comic Vine es gratuita para uso **no comercial** y pide: no más de 200 peticiones por recurso y hora, nada de
ráfagas, guardar en caché las respuestas y **citarlos con un enlace** donde se muestren sus datos. El plugin lo cumple
con `ComicVineLimiter` (180/hora por recurso, una petición cada 1,5 s, caché de 24 h sin la clave en la llave, y 15
minutos sin preguntar si responden «límite superado») y devolviendo la ficha del resultado (`MetadataResult.SourceUrl`,
contrato 1.2). El libro guarda `MetadataSource` y `MetadataSourceUrl`, y su ficha muestra «Datos: Comic Vine» con el
enlace. Cada instalación usa su propia clave: QuimeraReader no reparte ni guarda datos de Comic Vine fuera de cada
servidor.

## Lectura sin conexión: la decide el plugin (contrato 1.3)

Las apps no ejecutan código de plugins, así que ofrecen maneras genéricas de guardar un libro en el dispositivo y cada
formato elige la suya en `IBookFormatHandler.Offline` (`None` por defecto, `Pages`). Con `Pages` las apps guardan las
páginas que entrega `IPageSource.OpenOfflinePage` (por defecto, la misma que `OpenPage`) desde
`api/media/books/{id}/offline-pages/{n}`, que responde 404 si el formato no lo permite. La API manda en cada libro
`offline` ("file", "pages" o "none") y las apps solo miran ese campo, nunca el formato: un modo nuevo se añade al
contrato y a las apps sin que estas deduzcan nada del tipo de archivo. Un formato que no lo declara no se copia a los
dispositivos.

## Tomo, número o capítulo (contrato 1.4)

`SeriesVolume` era un número sin unidad: el tomo 3 y el capítulo 3 de un manga compartían sitio en la saga y los
proveedores buscaban el uno con los datos del otro. El formato declara ahora la unidad en
`BookFileMetadata.SeriesNumberUnit` (`Volume`, `Issue`, `Chapter` o `Unspecified`). El núcleo solo la guarda
(`Book.SeriesNumberUnit`, nula en los EPUB y en lo importado antes), la devuelve en `MetadataQuery`, ordena los
capítulos sueltos detrás de los tomos y las apps la escriben. Cómo se deduce es cosa del plugin.

El tipo de obra (manga, manhwa, manhua, webtoon) no entra en el contrato: el plugin de cómics lo entrega como
categorías, que el núcleo ya entiende. Con pistas insuficientes no pone ninguna, en vez de adivinar.

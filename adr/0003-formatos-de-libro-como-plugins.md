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

## Consecuencias

- Los cómics no consultan los proveedores de metadatos al importarse (son de libros y, sin ISBN, devolvían otra
  obra); sus metadatos salen de `ComicInfo.xml`.
- Los cómics se leen con conexión: las apps piden las páginas al servidor y todavía no las guardan para leer sin
  conexión.
- Un formato nuevo con otro tipo de visor (`ReaderKind` nuevo) sí exige una versión de las apps.

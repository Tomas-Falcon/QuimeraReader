---
status: accepted
---
# División del lector y de IBookService

`ReaderPlayer.razor` tenía unas 2.900 líneas e `IBookService` reúne catálogo, notas, progreso y administración. La
división no era necesaria para el progreso sin conexión, el lector móvil ni los errores (adr/0004), pero cada arreglo
obligaba a leer el archivo entero y lo puro no se podía probar.

## Decisión

**Lector.** Un solo componente repartido en archivos por tema, sin cambiar su comportamiento:

| Archivo | Contenido |
| --- | --- |
| `ReaderPlayer.razor` | Solo el marcado |
| `ReaderPlayer.razor.cs` | Parámetros, estado, apertura y cierre |
| `ReaderPlayer.Audio.cs` | Reproductor, partes, temporizador, sincronización con la página |
| `ReaderPlayer.Annotations.cs` | Selección, subrayados, notas, marca de escucha |
| `ReaderPlayer.Navigation.cs` | Atrás, índice, barra de progreso, modo inmersivo |
| `ReaderPlayer.Progress.cs` | Guardado de la posición, otros dispositivos, ritmo de lectura |
| `ReaderPlayer.Settings.cs` | Tema, letra y maquetación |

- La lógica sin Blazor ni JS sale a clases con tests: `AudioTextMatcher` (qué frase del audio es este texto), junto a
  `AudioPlaybackRules`. Lo nuevo de ese tipo va ahí.
- Un panel se extrae a su componente solo si se entiende con pocos parámetros y avisos: `ReaderAppearancePanel`,
  `ReaderTocDrawer`, `AudioTranscript` y `ReaderMoreSheet`.

**IBookService.** Se dividirá en cuatro interfaces: catálogo, anotaciones, progreso y administración. Orden:

1. Declarar las cuatro y que `IBookService` herede de ellas; `BookService` las implementa todas y no cambia nadie.
2. Cada página pide la más pequeña que le sirve, cuando se toque por otro motivo.
3. Separar la clase, empezando por anotaciones (sin caché compartida) y dejando el catálogo para el final.

## Lo que se deja como está

- **`BookService` no se divide en 1.0.29.** Sus cachés estáticas las comparten el catálogo y el progreso (guardar una
  posición cambia lo que enseña la biblioteca), y se está cambiando a la vez la sincronización.
- **El estado del lector sigue en un objeto.** Audio, página y progreso dependen unos de otros en cada frase; repartirlo
  en servicios obligaría a coordinarlos por eventos.
- **El reproductor, la cápsula de selección y el diálogo de notas siguen en `ReaderPlayer.razor`:** usan demasiado de ese
  estado para que un componente aparte sea más claro.
- **`PageReader` y `ReaderPlayer` no comparten base.** Solo coinciden en la continuidad entre dispositivos, que ya está
  en `ReadingContinuity`.

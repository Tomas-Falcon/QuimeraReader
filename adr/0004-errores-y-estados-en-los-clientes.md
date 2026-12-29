---
status: accepted
---
# Errores y estados de carga en los clientes

Las apps tragaban más de cien excepciones con `catch { }`: cuando algo fallaba en un teléfono no quedaba rastro, y cada
página decía a su manera (o no decía) que no había podido cargar. Este es el patrón común de `QuimeraReader.Clients`.

## Decisión

- **Ninguna excepción desaparece.** Si la app puede seguir sin eso, el `catch` llama a
  `ClientLog.Swallowed(ex, "qué se intentaba")`. `ClientLog` elige el nivel: *Debug* para lo normal (cancelaciones,
  página cerrada, servidor sin conexión) y *Warning* para el resto. En el móvil los avisos llegan al servidor con los
  demás registros; por eso el contexto nunca lleva tokens, contraseñas, direcciones con credenciales ni textos del usuario.
- **Ignorar es la excepción y se justifica.** Un `catch` sin código solo vale con una línea que diga por qué.
  `EmptyCatchTests` falla si aparece uno vacío. `ReaderPlayer.razor` está en su lista de pendientes.
- **Tipos concretos cuando se conocen** (`JSDisconnectedException`, `IOException`…). No se estrecha un `catch` general si
  con ello algo que antes se aguantaba puede cerrar la app.
- **El usuario no ve texto técnico.** `ITranslationService.ReportError(ex)` registra el error y devuelve una frase
  traducida. `ex.Message` solo se enseña si lo escribimos para él (`PluginActionException`, o el
  `InvalidOperationException` de `CollectionsService` por un nombre repetido).
- **Toda página que pide datos distingue cinco estados**, con los componentes que ya existen:

  | Estado | Qué se enseña |
  | --- | --- |
  | Cargando | El indicador de la página, solo si no hay nada guardado que enseñar |
  | Con datos | Los datos, aunque falle el refresco (como mucho, un aviso) |
  | Vacío o no existe | `EmptyState` |
  | Error | `EmptyState` con «No se pudo cargar» y el botón «Reintentar» |
  | Sin conexión y sin copia | `OfflineNotice`; se recarga sola en `OnConnectionChangedAsync` |

  Las páginas de detalle llevan el estado en `LoadState`; a las listas les basta un `_loadFailed`.

## Alternativas descartadas

- **Un `ILogger` inyectado en cada clase.** Muchos `catch` están en clases estáticas o sin inyección (cachés en disco,
  preferencias). Quien ya tiene su `ILogger` lo sigue usando.
- **Un `ErrorBoundary` global como único mecanismo.** Sustituye la página entera por un fallo que casi siempre es parcial.

## Consecuencias

- `BookService` todavía devuelve listas vacías o `null` cuando el servidor falla en categorías, autores y detalle de un
  libro. Esas páginas no pueden distinguir siempre «no hay» de «falló» hasta que el servicio lo diga.

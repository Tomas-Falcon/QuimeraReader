---
status: accepted
---
# Usuarios con roles y política de contenido en lugar de API key única

QuimeraReader deja de usar una única clave compartida (`QUIMERA_API_KEY`). Esa clave podía viajar en la query string, y si no estaba definida la API quedaba abierta. En su lugar habrá:
- usuarios con nombre y contraseña;
- roles Admin y Lector;
- una política de contenido por usuario, aplicada siempre en el servidor.

El motivo es poder dar acceso temporal a terceros a través de un túnel público sin VPN. Esas personas no deben poder administrar la biblioteca ni ver contenido que no les esté permitido.

**Autenticación.** De ASP.NET Core Identity usamos solo el núcleo: hash de contraseñas, bloqueo y roles. Las sesiones son opacas y propias, guardadas en la tabla `UserSessions` como token aleatorio con hash SHA-256. Se entregan como cookie `HttpOnly` en la web y como `Bearer` en MAUI y Desktop.

Descartamos JWT y los bearer tokens de Identity porque no se pueden revocar sesión por sesión ni listar. Con SQLite y pocos usuarios es más simple validar contra la base, con una caché de 60 s, y así cada sesión es revocable.

Los medios nunca llevan la credencial en la URL. En la web va la cookie; en los clientes nativos, un proxy que añade la cabecera.

**Datos por usuario.** El estado de lectura, el progreso, las descargas offline y las anotaciones pasan de `Book` a `UserBookState` y a `BookAnnotation.UserId`. Libros, metadatos, sagas, universos y ajustes siguen siendo globales, y solo el Admin los edita. Los datos que ya existen se asignan una sola vez al primer administrador.

**Visibilidad.** Se aplica en tres capas, sin confiar nunca en el cliente:
- un filtro global de EF con nombre, que ante la duda no muestra nada;
- una guardia por id en toda ruta `{id}`, que responde 404 y nunca 403;
- conteos reescritos sobre los libros ya filtrados.

Los libros sin clasificación por edad se ocultan a los usuarios que tengan un límite de edad.

## Consequences
- Todos los clientes deben iniciar sesión tras actualizar; desaparece el "modo abierto".
- La caché de totales, la búsqueda FTS y las miniaturas cacheadas deben tener en cuenta al usuario.
- Las bases locales offline se separan por usuario. Las descargas de un usuario expirado no se pueden borrar a distancia de forma garantizada.
- El rol Admin no es accesible a través del túnel público.

Diseño completo y plan por fases: `DISENO_USUARIOS.md` en la raíz del repo.

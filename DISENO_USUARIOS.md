# Usuarios, roles, restricciones y acceso por túnel: diseño (2026-12-03)

ADR: `adr/0001-usuarios-y-roles.md` (propuesto).

## Estado actual
- **Una sola clave para todo.** Está en `API/Security/ApiKeyAuth.cs:10-87` y sale de `QUIMERA_API_KEY`.
  - Se acepta como cabecera `X-Api-Key`, como `?access_token=` o como la cookie `quimera_auth` (HMAC, dura 1 año).
  - Sin clave, la API queda **abierta**. Así está hoy en vm202, que solo es accesible por Tailscale.
  - No hay `AddAuthentication` ni roles: quien entra puede hacer todo, incluido restore, reinicio y update del contenedor.
- **Rate limit de login global** (10/min, no por IP; `Program.cs:110-119`). Cualquiera puede agotarlo y dejarte sin poder entrar.
- **Cookie `Secure` solo si `Request.IsHttps`.** Detrás de un túnel sin forwarded headers saldría insegura.
- **Clientes:**
  - Web: cookie HttpOnly.
  - MAUI: `Preferences` en claro, cabecera en `MauiProgram.cs:47-54` y `MediaProxyInterceptor.cs:143-149`.
  - Photino: preferencias en claro, sin proxy de medios, así que pone la clave permanente en `?access_token=` (`BookService.cs:84-104`).
- **No hay ningún túnel en el repo.** En vm202 existe `https-proxy` (nginx con `tailscale cert`), solo accesible por Tailscale. El puerto 5000 se publica en HTTP plano. Watchtower usa el token por defecto `quimera`.

## Autenticación propuesta
- **ASP.NET Core Identity, solo el núcleo:**
  - `AddIdentityCore<AppUser>().AddRoles().AddEntityFrameworkStores()`
  - Da hash PBKDF2, bloqueo y roles.
- **Sesiones opacas propias** en la tabla `UserSession`: guarda el hash SHA-256 del token, el tipo (web o nativo), el dispositivo, la expiración y la revocación.
  - Un único handler lee la cookie `__Host-qr_session` (`Secure`, `HttpOnly`, `SameSite=Strict`) o `Authorization: Bearer`.
  - La validación se cachea 60 s.
  - Expiración deslizante de 30 días, sin pasar nunca el `ExpiresAt` del usuario.
- **Nativos:** el token va en `SecureStorage` (MAUI) o protegido con DPAPI (Desktop). Un `AuthHeaderHandler` lo pone en cada petición y, ante un 401, manda al login. Photino hace de proxy de medios igual que Android.
- **Se elimina `access_token` de las URLs.** Plan B: tickets de medios firmados de 1 h.
- **CSRF:** comprobación de `Origin` / `Sec-Fetch-Site` en los métodos que modifican datos.
- **Contraseñas y fuerza bruta:**
  - Rate limit por IP (5/min) y por usuario (10/15 min).
  - Bloqueo de 15 min tras 5 fallos.
  - Mensaje genérico y tiempo de respuesta constante.
  - Contraseñas de mínimo 10 caracteres (12 el admin), sin reglas de composición y rechazando las más comunes.
- **Primer admin:** se crea con un código de un solo uso que aparece en `docker logs` (o desde variables de entorno). Para recuperar la cuenta, CLI `admin reset-password`.
- **Campos de `AppUser`:** `ExpiresAt`, `IsDisabled`, `MustChangePassword`, `LastLoginAt`. Un job revoca las sesiones de los usuarios que expiraron.
- **Pantallas:**
  - Admin → Usuarios: crear con contraseña temporal, rol, expiración y política (con vista previa de "qué ve"), restablecer, deshabilitar, ver sesiones y auditoría.
  - Mi cuenta: cambiar contraseña y cerrar sesiones.

## Datos por usuario
- **`UserBookState(UserId, BookId)`**: ReadingStatus, LastReadAt, CurrentEpubCfi, CurrentAudioPosition y TrackNumber, PercentageCompleted, IsAvailableOffline, IsReadInHardcover, Rating?, InLibrary. Solo existe la fila si el usuario tocó el libro.
- **Anotaciones:** `BookAnnotation.UserId`.
- **Siguen globales:** libros, metadatos, sagas, universos, categorías, ajustes y `EpubLocationsCache`.
- **Migración:**
  1. Snapshot de la base.
  2. Migración EF.
  3. `ClaimLegacyData` (idempotente) asigna todo al primer admin.
  4. Las columnas viejas de `Book` se mantienen una versión y después se borran.
- **El DTO no cambia:** sale de un LEFT JOIN a `UserBookState`. Hay que tocar `GetBooksQueryHandler`, `GetBook`, las recomendaciones, `SeriesController` y la clave de la caché de COUNT (que tiene que incluir usuario y versión de la política).
- **Clientes offline:** base local separada por usuario y limpieza de las cachés de `BookService` al cerrar sesión.

## Restricciones de contenido
- **`UserContentPolicy`:** MaxAgeRating, ShowUnrated (por defecto false) y Version.
- **`UserContentRule`:** dimensión Categoría, Autor, Saga o Universo, con efecto Allow o Deny.
  - Dentro de una dimensión, si hay algún Allow el libro tiene que coincidir con al menos uno.
  - Deny siempre gana.
  - Las dimensiones se combinan con AND.
  - El Admin no tiene política.
- **Edad (escala PEGI 0/7/12/16/18):**
  - `Category.AgeRating`, `Book.AgeRatingOverride` y `Book.EffectiveAgeRating` (indexada).
  - Señales: BISAC `JUV*`/`YAF*`, `typicalAgeRange`, Google `maturityRating`, subjects.
  - Valores por defecto: Infantil 0, Juvenil 12, Terror 16, Erótica 18; el resto sin clasificar.
- **Dónde se aplica (siempre en el servidor):**
  - Filtro global de EF con nombre, que ante la duda no muestra nada.
  - Conteos de categorías, autores, sagas y universos reescritos sobre los libros filtrados.
  - `[BookAccess]` en toda ruta `{id}`: responde 404 y usa un bitset de ids visibles (19 KB para 150k).
  - El camino rápido de miniaturas también pasa por el bitset.
  - La búsqueda FTS se une con el predicado en SQL.

## Autorización
- **Por defecto** hace falta estar autenticado, y un test por reflexión exige un atributo explícito en cada acción.
- **Anónimo:** health, auth/status, login, setup y estáticos.
- **Lector** (siempre filtrado por su política):
  - lectura de libros, sagas, universos, medios, búsqueda y recomendaciones;
  - posiciones, anotaciones, offline y estado: solo los propios.
- **Solo Admin:** upload, borrado, scan, metadatos, portadas, gestión de audio, edición de sagas y universos, settings (también el GET), maintenance, logs, users y clasificaciones.
- **`AdminNotViaTunnel`:** el rol Admin queda bloqueado si la petición entra por el túnel.

## Antes de exponer por el túnel
- [ ] Solo HTTPS (lo termina el túnel), con HSTS.
- [ ] Puerto 5000 ligado a 127.0.0.1 o a la red interna.
- [ ] `UseForwardedHeaders`, aceptándolas solo del proxy.
- [ ] Cookie `__Host-`, `Secure` y `SameSite=Strict`, más la comprobación de CSRF.
- [ ] Rate limits de login, de peticiones y de descargas.
- [ ] Nada secreto en URLs y `Referrer-Policy: no-referrer`.
- [ ] Cabeceras `nosniff` y `frame-ancestors 'self'`, y una CSP compatible con Blazor.
- [ ] Auditoría de accesos (`AuthAuditEvent`, 90 días).
- [ ] El proxy bloquea `/api/maintenance`, `/api/settings`, `/api/logs`, upload, scan y `/api/admin`.
- [ ] Data Protection persistida en `/config/keys`.
- [ ] Token nuevo para Watchtower.
- [ ] El contenedor deja de correr como root.

**Túnel recomendado: Tailscale Funnel.** El servidor ya tiene Tailscale y certificado, y no hace falta dominio:

```
tailscale funnel --bg --https=8443 http://127.0.0.1:<puerto>
```

Va hacia un server block de `https-proxy` que filtra las rutas de admin. La alternativa es Cloudflare Tunnel, que necesita dominio y limita las subidas a 100 MB.

## Fases
| Fase | Contenido | Esfuerzo |
|---|---|---|
| 0 | Tests de integración con WebApplicationFactory, forwarded headers, Data Protection | 1–1,5 d |
| 1 | Identity, sesiones, login/logout/me, bloqueo, rate limits, bootstrap, retirar la API key; login en clientes, `AuthHeaderHandler`, SecureStorage, proxy Photino | 4–5 d |
| 2 | `UserBookState`, `Annotation.UserId`, `ClaimLegacyData`, reescritura de consultas, base local por usuario | 4–5 d |
| 3 | Matriz de autorización, `AdminNotViaTunnel`, test por reflexión | 1–1,5 d |
| 4 | Políticas, clasificación por edad, filtro global, agregados, `[BookAccess]`, FTS | 5–6 d |
| 5 | UI de admin y "Mi cuenta" | 3–4 d |
| 6 | Cabeceras, CSP, proxy, túnel, runbook | 1–1,5 d |

**Mínimo para que entre el amigo:** fases 0–3 más la 6. Las restricciones finas llegan con la 4.

## Runbook
1. Snapshot de la base.
2. Ajustes del compose: `QUIMERA_PUBLIC_ORIGIN`, `QUIMERA_TRUSTED_PROXIES`, token de Watchtower y puerto en 127.0.0.1.
3. Desplegar con el flujo dev → GHCR → vm202.
4. Por Tailscale, crear el admin; se ejecuta `ClaimLegacyData`. Verificar los datos.
5. Actualizar el APK y Desktop.
6. Revisar la clasificación por edad.
7. Crear al amigo: Lector, `ExpiresAt`, política y contraseña temporal con cambio obligatorio.
8. Abrir el túnel hacia el server block filtrado.
9. Probar desde datos móviles: admin bloqueado e ids ocultos dan 404.
10. Cuando la cuenta expire se bloquea sola; cerrar el túnel.

## Decisiones (valor recomendado)
1. Identity con sesiones opacas (no JWT).
2. Túnel: **Tailscale Funnel**.
3. Admin por el túnel: **bloqueado**.
4. API key: **eliminarla**.
5. Primer admin: código en los logs más CLI de recuperación.
6. Descargas offline: por usuario.
7. Libros sin clasificar con límite de edad: **ocultos**.
8. Escala de edad 0/7/12/16/18.
9. Amigo con contraseña temporal y cambio obligatorio.
10. Al expirar: se deshabilita y se conservan sus datos.
11. Sagas, universos y categorías: globales.
12. Hardcover: solo para el dueño.
13. `InLibrary` (propuesta 150K): por usuario.
14. Sesión de 30 días deslizantes.
15. El amigo puede descargar EPUB y audio, limitado por rate limit.

---
status: accepted
---
# Plugins de servidor firmados y claves de API con permisos y alcance

QuimeraReader se abre a extensiones de terceros por dos vías: **claves de API** para apps y scripts externos, y **plugins** que se cargan dentro del servidor. El objetivo es que cualquiera pueda darle más vida a la app sin tener que hacer un fork.

## Claves de API

- Cada usuario crea las claves que quiera, una por servicio ("App de consulta", "Script de backup"). Cada clave tiene nombre, caducidad opcional y registro de último uso. Se muestra una sola vez, se guarda con hash SHA-256 (como las sesiones) y se revoca desde *Mi cuenta*. Viaja en `Authorization: Bearer qr_…`, nunca en la URL.
- **Permisos sueltos, elegidos con casillas.** Por ejemplo:
  - `books:read`
  - `books:upload`
  - `books:edit`
  - `books:delete`
  - `progress:read` / `progress:write`
  - `annotations:write`
  - `library:scan`
  - `users:manage`
  - `settings:manage`

  Una clave nunca puede superar los permisos de su dueño: un Lector no crea claves de administración.
- **Alcance sobre el contenido.** Una clave puede limitarse a un subconjunto de la biblioteca:
  - por categorías, autores, sagas o universos;
  - por libros elegidos uno a uno;
  - por reglas (formato, idioma, estado, clasificación por edad).

  Las restricciones se suman a las del usuario y solo pueden reducir lo que él ve. Reutilizan el filtro global de visibilidad de la fase 4 de `adr/0001` (filtro de EF, guardia por id con 404, conteos filtrados): se implementa una vez para usuarios y claves.
- La API se documenta con OpenAPI en `/api/docs`, con un botón para probar los endpoints con una clave.

## Plugins

- **Qué pueden hacer.** No limitamos el tipo de plugin. Un plugin puede:
  - registrar servicios;
  - reaccionar a eventos (libro importado, escaneo terminado, alineación lista, usuario creado…);
  - exponer endpoints bajo `/api/plugins/{id}/`;
  - ejecutar tareas en segundo plano o programadas;
  - aportar proveedores de metadatos, portadas o transcripción (`IMetadataProvider` y los que vengan).

  No puede modificar la interfaz compilada de las apps. Para tener interfaz, declara sus ajustes en el manifiesto, que la app pinta de forma genérica, o sirve una página web propia que la app muestra embebida.
- **Formato.** Un `.zip` con `plugin.json` (id, nombre, autor, versión, versión mínima del contrato, permisos que pide) y sus `.dll`. Los contratos se publican como paquete NuGet `QuimeraReader.Plugins.Abstractions`, con versionado semántico. Si un plugin pide un contrato incompatible, no se carga y se avisa.
- **Carga.** Cada plugin va en su propio `AssemblyLoadContext`, desde `/config/plugins`. Instalar, activar o desactivar exige reiniciar el servidor; no hay carga en caliente.
- **Instalación desde la web.** Sección *Ajustes → Plugins*, solo para administradores. Antes de activar un plugin se muestran su manifiesto, su nivel de confianza y lo que pide, y se vuelve a pedir la contraseña.
- **Tres niveles de confianza.**
  1. *Verificado*: firmado con la clave del proyecto QuimeraReader después de revisarlo.
  2. *Firmado por su autor*: garantiza que nadie lo modificó y que todas sus versiones vienen del mismo autor, pero no que sea seguro. La app recuerda la clave del autor por cada id de plugin y rechaza una actualización firmada con otra clave.
  3. *Sin firmar*: solo para desarrollo (ver abajo).
- **Variables de entorno.**
  - `QUIMERA_PLUGINS` (por defecto `false`): sin ella no se cargan plugins ni existe la sección de instalación. Si te roban una sesión de admin, no pueden meter código en el servidor.
  - `QUIMERA_PLUGINS_DEV` (por defecto `false`, requiere la anterior): muestra en *Ajustes → Plugins* el interruptor «Permitir plugins sin firmar». Está pensado para quien desarrolla y prueba sus propios plugins.

  El compose de ejemplo las trae en `false`, y el README explica qué habilitan.

## Consecuencias
- Un plugin corre con los permisos del servidor: los niveles de confianza informan, no aíslan. La documentación debe decirlo sin rodeos.
- La API pública pasa a ser un contrato. Hay que versionar los endpoints (`/api/v1`) antes de anunciar las claves.
- Hay que mantener una clave de firma del proyecto, con su procedimiento de revisión.
- Las fases son:
  1. Interruptores de plugins.
  2. Claves de API con permisos y OpenAPI.
  3. Filtro de visibilidad (compartido con la fase 4 de usuarios) y alcance de las claves.
  4. Contratos y carga de plugins.
  5. Firma y verificación.
  6. Sección de instalación.

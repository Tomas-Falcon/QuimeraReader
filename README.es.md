<p align="center">
  <img src="docs/icon-512.png" alt="Logo de QuimeraReader" width="140">
</p>

<h1 align="center">QuimeraReader</h1>

<p align="center">
  <strong>Servidor propio de ebooks y audiolibros con lectura sincronizada.</strong><br>
  Web · Android · Windows · Linux · Docker
</p>

<p align="center">
  <a href="https://github.com/Tomas-Falcon/QuimeraReader/releases/latest"><img src="https://img.shields.io/github/v/release/Tomas-Falcon/QuimeraReader?color=d6a447&label=versión" alt="Última versión"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/licencia-MIT-green" alt="Licencia MIT"></a>
  <a href="https://github.com/Tomas-Falcon/QuimeraReader/pkgs/container/quimerareader"><img src="https://img.shields.io/badge/docker-ghcr.io-2496ED?logo=docker&logoColor=white" alt="Imagen Docker"></a>
  <a href="https://dotnet.microsoft.com/"><img src="https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white" alt=".NET 10"></a>
</p>

<p align="center">
  <a href="README.md">English</a> ·
  <a href="https://tomas-falcon.github.io/QuimeraReader/es/"><strong>Web</strong></a> ·
  <a href="https://tomas-falcon.github.io/QuimeraReader/es/lectura-sincronizada/">Cómo funciona la lectura sincronizada</a> ·
  <a href="#instalación-con-docker-recomendada">Instalar</a> ·
  <a href="https://github.com/Tomas-Falcon/QuimeraReader/releases/latest">Descargar las apps</a>
</p>

**QuimeraReader** (Quimera Reader) es un servidor gratuito, de código abierto y autoalojado para tu biblioteca de ebooks (EPUB), cómics y audiolibros. Lo instalas en tu servidor de casa con Docker, lees en el navegador o en las apps de Android, Windows y Linux, y escuchas el audiolibro mientras el texto se resalta solo. Por defecto, la alineación se hace en tu propio servidor con Whisper. Si el administrador elige un servicio de transcripción externo, el audio se envía a ese servicio.

Si hoy usas una app para audiolibros (como Audiobookshelf) y otra para ebooks (como Calibre-Web o Kavita), QuimeraReader los junta en una sola biblioteca y enlaza cada EPUB con su audiolibro. Es como el Whispersync for Voice / Immersion Reading de Kindle, pero con tus propios archivos.

> La documentación técnica (arquitectura, desarrollo) está en inglés: [README.md](README.md). La guía de plugins está en [español](QuimeraReader.Plugins/README.es.md) y en [inglés](QuimeraReader.Plugins/README.md). Las decisiones de diseño están en [adr/](adr), en español.

## Funciones

- **Lectura sincronizada:** Whisper genera en tu servidor un mapa que une el audio con el texto, y la app resalta la frase que se está narrando. Pasa de leer a escuchar sin perder el sitio.
- **Whisper externo (opcional, desactivado por defecto):** en Ajustes se puede transcribir con una API compatible con OpenAI: un servidor de tu red (Speaches, LocalAI…) o la de OpenAI. En ese caso, el audio del audiolibro se envía por partes a ese servidor.
- **Ebooks y audiolibros juntos:** EPUB y audiolibros MP3, M4B, M4A o WAV (también de varios archivos), enlazados al mismo libro.
- **Cómics y manga:** CBZ, CBR y CB7 con su `ComicInfo.xml`, agrupados por universo, saga y número. Se leen página a página, de derecha a izquierda para manga, a doble página en pantallas anchas o en cascada para webtoons, con zoom, lectura sin conexión y progreso sincronizado. Es un plugin de servidor: mira [el plugin de cómics](QuimeraReader.Plugins/QuimeraReader.Plugins.Comics/README.md).
- **Metadatos automáticos:** del propio EPUB y de Hardcover, Google Books y Open Library; para cómics, de AniList, MangaDex y Comic Vine.
- **Escáner en segundo plano:** suelta archivos en una carpeta y se importan solos. Dos modos: *Mover* a `/library` o *Dejar en su sitio* (para carpetas de torrents).
- **Búsqueda sin acentos** por título, autor y saga, pensada para bibliotecas de más de 100.000 libros.
- **Sagas y universos:** las sagas salen del EPUB; los universos agrupan sagas y libros sueltos y los creas tú. Una saga equivocada se corrige a mano: puedes renombrarla o fusionarla, agrupar capítulos sueltos en un tomo y enlazar ediciones del mismo libro.
- **Compartir con QuimeraReader (Android):** envía libros, cómics o audiolibros a la app desde el menú de compartir de cualquier otra; sin conexión se guardan y se suben al volver.
- **Sin conexión:** descarga libros, cómics, portadas y audio en la web y en las apps; el progreso se sincroniza al volver (gana la lectura más reciente).
- **La web se instala como app:** desde Chrome, Edge o Safari (*Añadir a pantalla de inicio*) abre sin conexión, con tu biblioteca y los libros descargados, y se actualiza sola con el servidor. Los navegadores solo lo permiten con `https` (o en `localhost`); por `http` funciona como una página normal.
- **Varias cuentas:** roles Administrador y Lector, progreso, estado y notas por usuario, e invitados temporales.
- **Mantenimiento:** auditoría de archivos perdidos, detección y fusión de duplicados, reparación de portadas, copias de seguridad y restauración.
- **Sincronización con Hardcover** de los libros leídos.
- **Audio en segundo plano** con controles en la pantalla de bloqueo.
- **Interfaz en inglés y español**, a elegir al iniciar sesión y en Ajustes.

## Instalación con Docker (recomendada)

La imagen `ghcr.io/tomas-falcon/quimerareader:latest` trae el servidor y la app web en un solo contenedor.

### 1. Carpetas

- `/media`: carpeta de entrada, donde dejas los EPUB, cómics y audios nuevos. En Ajustes es la **carpeta de origen**.
- `/library`: donde QuimeraReader ordena lo que importa. En Ajustes es la **carpeta de destino**.
- `/config`: datos de la app, incluida la base de datos SQLite (`quimerareader.db`).

### 2. docker-compose.yml

```yaml
services:
  quimerareader:
    image: ghcr.io/tomas-falcon/quimerareader:latest
    container_name: quimerareader
    ports:
      - "5000:5000"
    environment:
      - PUID=1000
      - PGID=1000
      - TZ=Europe/Madrid
      - QUIMERA_DB_PATH=/config/quimerareader.db
      # Plugins de terceros (ver «Plugins» abajo). Déjalos en false si no los necesitas.
      - QUIMERA_PLUGINS=false
      - QUIMERA_PLUGINS_DEV=false
      # Igual que el token de la API de Watchtower (lo usa el botón «Actualizar» de Ajustes)
      - WATCHTOWER_TOKEN=tu_token_seguro
    volumes:
      - /ruta/a/tus/descargas:/media
      - /ruta/a/tu/biblioteca:/library
      - ./config:/config
    restart: unless-stopped

  # Actualizaciones automáticas y bajo demanda. Solo este servicio necesita el socket de Docker.
  watchtower:
    image: nickfedor/watchtower
    container_name: watchtower
    environment:
      - DOCKER_API_VERSION=1.44
      - WATCHTOWER_HTTP_API_TOKEN=tu_token_seguro
    volumes:
      - /var/run/docker.sock:/var/run/docker.sock
    command: --interval 300 --http-api-update --http-api-periodic-polls quimerareader
    restart: unless-stopped
```

```bash
docker compose up -d
```

Abre `http://<ip-de-tu-servidor>:5000`.

### 3. Primer arranque

1. Lee el registro del contenedor: `docker logs quimerareader`. Mientras no haya usuarios, el servidor muestra un **código de configuración** de un solo uso.
2. En la web aparece *Crear el administrador*: escribe el código, un nombre de usuario y una contraseña (mínimo 8 caracteres).
3. En **Ajustes**, apunta la carpeta de origen a `/media` y la de destino a `/library`. A partir de ahí los libros nuevos se importan solos.
4. Crea las cuentas del resto de la casa en **Usuarios**. Cada cuenta nueva recibe una contraseña temporal que se cambia al entrar por primera vez.

**Recuperación:** si olvidas la contraseña del administrador, `docker exec quimerareader dotnet QuimeraReader.API.dll admin reset-password <usuario>` te da una temporal. Si pierdes un dispositivo, *Mi cuenta → Cerrar sesión en todos los dispositivos*.

Las variables de entorno (`QUIMERA_ADMIN_USER`, `QUIMERA_TRUSTED_PROXIES`, `QUIMERA_LOGIN_RATE_LIMIT`, `QUIMERA_KEYS_DIR`…) se explican en el [README en inglés](README.md#2-run-via-docker-compose).

### 4. Actualizaciones

Watchtower revisa la imagen cada 5 minutos y recrea el contenedor cuando hay una nueva. En **Ajustes → Sistema** puedes además actualizar o reiniciar al momento.

## Plugins

Los plugins de servidor añaden formatos de libro y fuentes de metadatos. **[QuimeraReader.Plugins](QuimeraReader.Plugins/README.es.md) es el catálogo de plugins** y la guía para escribir los tuyos. El primero es el de cómics y manga: viene incluido y marcado como **Oficial**.

Desde **Ajustes → Sistema → Plugins** un administrador puede **activar o desactivar cualquier plugin, instalarlo o actualizarlo desde su `.zip`, desinstalarlo y configurarlo** (una clave de API…). Los cambios se aplican al reiniciar, y la pantalla ofrece el botón para hacerlo.

- **Desactivar un plugin no borra nada:** sus libros siguen en la biblioteca, marcados con *Necesita el plugin «…»* (mientras tanto no se abren ni se importan), y sus ajustes se conservan.
- **Lo que hace cada plugin lo decide el plugin:** por ejemplo, si sus libros se pueden descargar para leer sin conexión. Las apps no ejecutan código de plugins; solo hacen lo que el plugin declara.
- **Si dos plugins quieren la misma extensión**, Ajustes muestra el conflicto y cuál gana.
- **Los plugins incluidos** (cómics) se pueden desactivar pero no desinstalar. Un `.zip` con el mismo id y una versión mayor los actualiza sin esperar a una versión nueva del servidor.
- **Los plugins de terceros** vienen cerrados: `QUIMERA_PLUGINS=true` los habilita, y mientras no exista la firma de plugins también hacen falta `QUIMERA_PLUGINS_DEV=true` y el interruptor *Permitir plugins sin firmar*.

### Descargar plugins

Cada versión publica los plugins oficiales como `.zip` listos para instalar desde *Ajustes → Sistema → Plugins → Elegir .zip*:

| Plugin | Versión estable | Versión de desarrollo |
|---|---|---|
| Cómics y manga (`quimera.comics`) | [quimera.comics.zip](https://github.com/Tomas-Falcon/QuimeraReader/releases/latest/download/quimera.comics.zip) | [quimera.comics.zip (dev)](https://github.com/Tomas-Falcon/QuimeraReader/releases/download/dev-latest/quimera.comics.zip) |

El de cómics ya viene con el servidor: el `.zip` sirve para actualizarlo antes de la próxima versión. Mientras no exista la firma de plugins, un `.zip` cuenta como sin firmar y solo se carga con `QUIMERA_PLUGINS=true`, `QUIMERA_PLUGINS_DEV=true` y el interruptor *Permitir plugins sin firmar*. Más detalles en el [catálogo](QuimeraReader.Plugins/README.es.md#descargas).

> **Atención:** un plugin corre con los mismos permisos que el servidor: puede leer tu biblioteca, tu base de datos y tus usuarios. Instala solo plugins de confianza.

## Licencia

QuimeraReader se publica con la [licencia MIT](LICENSE). Incluye o usa componentes de terceros con sus propias licencias; mira [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

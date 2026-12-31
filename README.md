<p align="center">
  <img src="docs/icon-512.png" alt="QuimeraReader logo" width="140">
</p>

<h1 align="center">QuimeraReader</h1>

<p align="center">
  <strong>Self-hosted ebook &amp; audiobook server with synced read-along.</strong><br>
  Web · Android · Windows · Linux · Docker
</p>

<p align="center">
  <a href="https://github.com/Tomas-Falcon/QuimeraReader/releases/latest"><img src="https://img.shields.io/github/v/release/Tomas-Falcon/QuimeraReader?color=d6a447&label=release" alt="Latest release"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-MIT-green" alt="MIT License"></a>
  <a href="https://github.com/Tomas-Falcon/QuimeraReader/pkgs/container/quimerareader"><img src="https://img.shields.io/badge/docker-ghcr.io-2496ED?logo=docker&logoColor=white" alt="Docker image"></a>
  <a href="https://dotnet.microsoft.com/"><img src="https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white" alt=".NET 10"></a>
</p>

<p align="center">
  <a href="https://tomas-falcon.github.io/QuimeraReader/"><strong>Website</strong></a> ·
  <a href="https://tomas-falcon.github.io/QuimeraReader/read-along/">How read-along works</a> ·
  <a href="README.es.md">Leer en español</a> ·
  <a href="#docker-deployment-recommended">Install</a> ·
  <a href="https://github.com/Tomas-Falcon/QuimeraReader/releases/latest">Download the apps</a>
</p>

**QuimeraReader** (Quimera Reader) is a free, open-source, self-hosted server for your ebook (EPUB) and audiobook library. Run it on your home server with Docker, read in the browser or in the Android, Windows and Linux apps, and listen to the audiobook while the text highlights itself. Alignment runs on your own server with Whisper by default. If the administrator chooses an external transcription service instead, the audio is sent to that service.

If you currently use one app for audiobooks (such as Audiobookshelf) and another for ebooks (such as Calibre-Web or Kavita), QuimeraReader keeps both in one library and links each EPUB to its audiobook. Think of it as a self-hosted take on Kindle's Whispersync for Voice / Immersion Reading that works with your own files.

## Architecture Overview

The project is built entirely on a 100% C# **.NET 10** ecosystem following strict **Clean Architecture** and **CQRS** principles, eliminating the need for Node.js or JavaScript frameworks.

```text
QuimeraReader.slnx
├── QuimeraReader.Domain         # Core entities, invariants, value objects (Zero external dependencies)
├── QuimeraReader.Application    # Use cases, CQRS Commands & Queries (MediatR), interfaces, DTOs
├── QuimeraReader.Infrastructure # EF Core SQLite (WAL + FTS5), Whisper.net alignment, Polly-resilient HTTP providers
├── QuimeraReader.API            # ASP.NET Core REST API, background jobs, HealthChecks, static WebAssembly host
├── QuimeraReader.Clients
│   ├── QuimeraReader.Shared     # Razor Class Library with all shared UI components & client services
│   ├── QuimeraReader.Web        # Blazor WebAssembly frontend (runs in-browser)
│   ├── QuimeraReader.Mobile     # .NET MAUI Blazor Hybrid (Android; Windows builds too)
│   └── QuimeraReader.Desktop    # Photino.Blazor desktop client (Linux)
└── QuimeraReader.Tests          # xUnit + FluentAssertions suite, many tests against real SQLite
```

1. **QuimeraReader.Domain:** Contains the fundamental domain entities (`Book`, `Author`, `Category`, `Universe`, `Series`) and algorithmic utilities (Levenshtein text matching).
2. **QuimeraReader.Application:** Decoupled business logic structured using **CQRS with MediatR**. Handles book uploads, orphan cleanup, cascading deletions, and metadata updates independently of any framework.
3. **QuimeraReader.Infrastructure:** Implementation details, including database persistence via EF Core SQLite, background file scanning, audio matching, and external integrations.
4. **QuimeraReader.API:** Thin gateway exposing REST endpoints and routing requests directly to MediatR handlers. It also exposes `/api/health` diagnostics and serves the static Blazor WASM client.
5. **QuimeraReader.Clients:** Unified frontend architecture sharing 100% of the UI code between WebAssembly and native mobile/desktop platforms.

## Key Features

- **Audio-to-Text Synchronization (Read-Along):** Utilizes Whisper.net to generate local synchronization maps (SyncMaps), actively highlighting text as the audiobook plays.
- **External Whisper (optional, off by default):** *Settings* can send transcription to an OpenAI-compatible API instead: a server on your network (Speaches, LocalAI…) or OpenAI. The audiobook's audio is then sent to that server, in pieces.
- **CQRS-Driven Backend:** High-performance, modular use cases using MediatR to ensure maintainability, testability, and clean separation of concerns.
- **Background Library Scanner:** Automatically detects and processes newly dropped EPUBs/Audiobooks in background jobs, extracting metadata without freezing the UI.
- **Comics & Manga:** CBZ, CBR and CB7 with metadata from `ComicInfo.xml`, read page by page (manga right-to-left mode, double page on wide screens) or as a vertical scroll for webtoons, with zoom, offline reading and progress synced across devices. Built as a server plugin: see [the comics plugin](QuimeraReader.Plugins/QuimeraReader.Plugins.Comics/README.md).
- **Resilient Metadata Scraping (Polly):** Intelligent extraction of metadata embedded in EPUBs, combined with external API providers equipped with exponential backoff and retry policies:
  - **Hardcover API** (Sync and Metadata)
  - **Google Books**
  - **OpenLibrary**
- **Accent-insensitive Search:** SQLite FTS5 index over titles, authors and series (`jk rowling`, words in any order), built for libraries of 100,000+ books.
- **Series & Universes:** Series are read from the EPUB (`calibre:series` / EPUB3 collections); universes group several series and standalone books and are created by the user. Wrong series can be corrected by hand: rename or merge them, group loose chapters into a volume and link editions of the same book.
- **Two Ingestion Modes:** *Move* copies books into `/library`; *Leave in place* (for torrent folders) keeps the EPUB in `/media` and links it from `/library`.
- **Share with QuimeraReader (Android):** send books, comics or audiobooks to the app from any other app's share menu; without a connection they are kept and uploaded when it returns.
- **Offline Reading:** books, comics, covers and audio can be downloaded to the web, Android and desktop apps and progress syncs back (the most recent reading wins).
- **Installable web app:** install the web client from the browser (Chrome, Edge, or Safari's *Add to Home Screen*) and it opens without a connection, with your library and the books you downloaded, and updates itself with the server. Browsers only allow this over `https` (or on `localhost`); over plain `http` it works as a normal web page.
- **System Health Checks:** Built-in health monitoring endpoint (`/api/health`) reporting the real-time status of the database and disk storage.
- **Hardcover Sync:** Automatically sync your read books with your Hardcover.app library.
- **Maintenance Engine** (Settings → Tasks/System): missing-file audit, content-hash duplicate detection and merging, cover repair, JSON/ZIP backups and restore, database snapshots, and a full library reset that keeps user data.
- **Global Observability:** Comprehensive request logging and global exception handling built into the API middleware.
- **Multi-user:** Admin and Reader roles, per-user progress, status and notes, temporary guest accounts.
- **Background audio:** lock-screen and notification controls on Android, Media Session on the web.
- **English and Spanish UI**, switchable on the sign-in screen and in Settings.
- **Unified C# Codebase:** UI logic is written once in Razor components and shared across Web, Android, Windows and Linux.

## Project Status

The server and the web client are in daily use. The Android and Windows apps work online and offline (books, covers, progress and multi-track audiobooks); the Linux desktop client shares the same code but is less tested.

Roadmap and open decisions: the [`wayfinder:map` issue](https://github.com/Tomas-Falcon/QuimeraReader/issues/11) and its sub-issues.

## Testing & Quality Assurance

The codebase enforces strict code quality and formatting standards via `.editorconfig` and solution-wide Roslyn analyzers via `Directory.Build.props`.

To execute the automated unit test suite:

```bash
dotnet test
```

The test project (`QuimeraReader.Tests`) uses:
- **xUnit** as the test runner.
- **FluentAssertions** for expressive, readable assertions.
- **Moq** for mocking infrastructure services (`IEpubScannerService`, `IAudioMatchingService`).
- **Real SQLite** (temporary files) for anything that depends on SQLite behaviour: FTS5 search, backups, library reset. `Tests/Common/TestEpub.cs` generates real EPUB files.

## Docker Deployment (Recommended)

QuimeraReader uses a multi-stage Docker configuration. The setup compiles both the API and the WebAssembly frontend into a single, unified container. 

Thanks to our CI/CD pipeline (GitHub Actions), images are built automatically on every release and pushed to the GitHub Container Registry (`ghcr.io/tomas-falcon/quimerareader:latest`).

### 1. Configure Volumes

QuimeraReader requires a strict volume separation for optimal operation:
- `/media`: The ingest directory where raw EPUBs and MP3/M4B files are dropped. Configure this in Settings as the **Source Directory**.
- `/library`: The destination directory where QuimeraReader organizes processed media and extracted metadata. Configure this in Settings as the **Output Directory**.
- `/config`: The directory for application data, including the SQLite database (`quimerareader.db`).

### 2. Run via Docker Compose

Create or modify the `docker-compose.yml` file to mount your local server directories:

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
      # Server plugins (see "Plugins" below). Leave both off unless you need them.
      - QUIMERA_PLUGINS=false
      - QUIMERA_PLUGINS_DEV=false
      # Must match Watchtower's API token (used by the "Update" button in Settings)
      - WATCHTOWER_TOKEN=your_secure_token
    volumes:
      - /path/to/your/downloads:/media
      - /path/to/your/library:/library
      - ./config:/config
    restart: unless-stopped

  # Automatic and on-demand updates (Watchtower). Only this service needs the Docker socket.
  watchtower:
    image: nickfedor/watchtower
    container_name: watchtower
    environment:
      - DOCKER_API_VERSION=1.44
      - WATCHTOWER_HTTP_API_TOKEN=your_secure_token
    volumes:
      - /var/run/docker.sock:/var/run/docker.sock
    command: --interval 300 --http-api-update --http-api-periodic-polls quimerareader
    restart: unless-stopped
```

**Users and authentication:** every `/api` request (except `/api/health`) requires a signed-in user. There are two roles: **Admin** (library management, settings, users) and **Reader** (reads and keeps their own reading progress, status and notes). Reading state is per user. The web UI uses an HttpOnly session cookie; the Android/desktop apps sign in with the same user name and password and keep a session token in the platform's secure storage (Android Keystore / Windows DPAPI). Credentials never travel in URLs. `QUIMERA_API_KEY` is no longer used and can be removed. Additional CORS origins can be allowed with `QUIMERA_CORS_ORIGINS` (comma separated).

| Variable | Purpose |
| --- | --- |
| `QUIMERA_ADMIN_USER` / `QUIMERA_ADMIN_PASSWORD` | Optional. Create the first admin at startup when the server has no users yet (password at least 8 characters). Remove them afterwards. |
| `QUIMERA_TRUSTED_PROXIES` | Comma-separated IPs/CIDRs whose `X-Forwarded-For`/`X-Forwarded-Proto` are trusted. Default: `127.0.0.0/8,::1/128,172.16.0.0/12,10.0.0.0/8`. |
| `QUIMERA_LOGIN_RATE_LIMIT` | Sign-in attempts per IP per minute (default 5). Accounts are also locked for 15 minutes after 5 wrong passwords. |
| `QUIMERA_PLUGINS` | `false` by default. `true` enables server plugins and the *Settings → System → Plugins* section. See [Plugins](#plugins). |
| `QUIMERA_PLUGINS_DEV` | `false` by default. Only counts when `QUIMERA_PLUGINS=true`. Shows the *Allow unsigned plugins* switch, meant for people developing their own plugins. |
| `QUIMERA_KEYS_DIR` | Where the Data Protection keys are stored (default `<config>/keys`, next to the database). Keep it in the `/config` volume. |

#### First start (creating the admin)

1. Start the container and read its log: `docker logs quimerareader`. While there are no users, the server prints a one-time **setup code**.
2. Open the web UI: it shows the *Create the administrator* screen. Enter the code, a user name and a password (at least 8 characters; a strength meter helps you pick a good one).
3. Everything that existed before (reading progress, reading status, notes) is assigned to that first admin.
4. Create the other accounts in **Users** (menu, admins only). Each new account gets a temporary password, shown once, that must be changed on first sign-in. Accounts can have an expiry date (temporary guests), be disabled, have their sessions closed or their password reset.

#### Recovery

- Forgotten admin password: `docker exec quimerareader dotnet QuimeraReader.API.dll admin reset-password <user>` prints a temporary password, unlocks the account and closes its sessions.
- Lost device: *My account > Sign out on every device*, or an admin uses *Sign out sessions* on that user.

#### Plugins

QuimeraReader is opening up to server plugins: extensions that run inside the server and can add services, react to events (book imported, scan finished, alignment ready…), expose endpoints under `/api/plugins/{id}/`, run background jobs or provide metadata, cover and transcription sources. The design is in [adr/0002](adr/0002-plugins-y-claves-de-api.md). Today a plugin can add **book formats** (the built-in comics plugin is one); **[QuimeraReader.Plugins](QuimeraReader.Plugins/README.md) is the plugin catalog** and explains how to manage, write and package your own. Signing and an official catalog to install from arrive in the next releases.

From *Settings → System → Plugins* an administrator can **turn any plugin on or off, install or update one from its `.zip`, uninstall it and configure it** (an API key…). Changes apply on restart and the screen offers the restart button. What a plugin's books can do is decided by the plugin (for example, whether they can be downloaded for offline reading): the apps never run plugin code, they only do what the plugin declares. Turning a plugin off deletes nothing: its books stay in the library marked *Needs the plugin "…"* (they can't be opened or imported meanwhile) and its settings are kept. If two plugins claim the same file extension, *Settings* shows the conflict and which one wins.

- **Built-in plugins** (comics & manga, marked *Official*) are part of the server and on by default. They can be turned off, not uninstalled. A `.zip` with the same id and a higher version updates one without waiting for a server release. Every release publishes the official plugins as ready-to-install `.zip` files: see [Downloads](QuimeraReader.Plugins/README.md#downloads).
- **External plugins** live in their own folder inside `/config/plugins` (`plugin.json` plus their `.dll` files) and are loaded at startup. Until signing exists they count as unsigned, so they need both variables below and the *Allow unsigned plugins* switch.

- **`QUIMERA_PLUGINS=true`** turns plugins on. While it is `false` (the default) no plugin is loaded and the install section does not exist, so a stolen admin session cannot put code on your server.
- **`QUIMERA_PLUGINS_DEV=true`** (requires the previous one) shows the *Allow unsigned plugins* switch in *Settings → System → Plugins*. Use it only while you develop and test your own plugins. Turning the variable off closes the door again, even if the switch was left on.

Plugins come in three trust levels:

1. **Verified:** signed with the QuimeraReader project key after a review.
2. **Signed by its author:** proves that nobody tampered with it and that every version comes from the same author, but not that it is safe. The server remembers the author's key for each plugin id and rejects an update signed with a different key.
3. **Unsigned:** only installable with both variables set to `true` and the switch on.

> **Warning:** a plugin runs with the same permissions as the server: it can read your library, your database and your users. Trust levels tell you who made a plugin; they do not sandbox it. Install only plugins you trust.

#### Public tunnel

Requests that arrive with the `Tailscale-Funnel-Request` header (Tailscale Funnel) or `X-Quimera-Public: 1` (set it in the public nginx server block) are treated as public: readers can use the app, but administration endpoints are refused even for admins. Administer only from the LAN/tailnet.

Execute the deployment:
```bash
docker compose up -d
```
Access the unified Web interface at `http://<your-server-ip>:5000`. 
**Note:** On the first run, navigate to the Settings page and ensure the Source Directory (`/media`) and Output Directory (`/library`) are correctly configured to activate the automatic background scanner.

### 3. Continuous & On-Demand Updates

QuimeraReader includes automated update mechanisms out of the box:
- **Automatic Background Updates:** The included `watchtower` service monitors the image on GHCR every 5 minutes (`--interval 300`). Whenever a new release or build is pushed, Watchtower automatically pulls the new image and recreates the container seamlessly.
- **On-Demand Updates & Restarts:** In the Web UI under **Settings > System**, you can trigger an immediate update and restart or simply restart the server. The backend directly communicates with Watchtower via its internal HTTP API to pull and recreate the container on demand without manual terminal commands.

## Local Development Setup

To build and run the project locally without Docker:

1. **Clone the repository:**
   ```bash
   git clone https://github.com/Tomas-Falcon/QuimeraReader.git
   cd QuimeraReader
   ```

2. **Open the Solution:**
   Open `QuimeraReader.slnx` in Visual Studio 2022 (17.13+), JetBrains Rider, or VS Code. You need the .NET 10 SDK and, for the MAUI client, the `maui-android` workload.

3. **Run Tests:**
   ```bash
   dotnet test
   ```

4. **Run the API (Backend & Web):**
   Set `QuimeraReader.API` as the startup project. The API will automatically host the Blazor WebAssembly frontend and create the local SQLite database.
   The database path comes from `QUIMERA_DB_PATH` (default `quimerareader.db` in the working directory). To serve the web client from a local API, publish `QuimeraReader.Web` and copy its `wwwroot` into `QuimeraReader.API/wwwroot` (git-ignored). **Publish it from Linux or Docker:** a Release publish made on Windows currently produces a WebAssembly bundle that fails at startup (`Could not load type … SemaphoreSlim`).

## License

QuimeraReader is released under the [MIT License](LICENSE). It bundles or depends on third-party components under their own licenses; see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

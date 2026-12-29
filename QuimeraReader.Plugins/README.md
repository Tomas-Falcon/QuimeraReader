# QuimeraReader server plugins

A plugin is a .NET library that the QuimeraReader server loads at startup. It can register services in the server's
dependency injection container and, through them, plug into the extension points the server exposes. The design and
the security model are in [adr/0002](../adr/0002-plugins-y-claves-de-api.md); the book-format extension point is in
[adr/0003](../adr/0003-formatos-de-libro-como-plugins.md).

## Plugin catalog

| Plugin | Id | What it adds | Status | Download |
|---|---|---|---|---|
| [Comics & manga](QuimeraReader.Plugins.Comics) | `quimera.comics` | CBZ, CBR and CB7 with a page viewer (page by page, manga, double page, webtoon scroll), offline reading, and metadata from AniList, MangaDex and Comic Vine. | **Official**, built into the server | [Latest release](https://github.com/Tomas-Falcon/QuimeraReader/releases/latest/download/quimera.comics.zip) · [dev build](https://github.com/Tomas-Falcon/QuimeraReader/releases/download/dev-latest/quimera.comics.zip) |

### Downloads

Every release publishes each official plugin as a `.zip` ready to install, with a fixed name (`quimera.comics.zip`), so
the links above always point to the newest one. *Latest release* is the version of the last stable release; *dev build*
is rebuilt on every change to the `dev` branch. The version is in the `plugin.json` inside the zip. All the files of a
release are on the [Releases page](https://github.com/Tomas-Falcon/QuimeraReader/releases).

You don't need to download a built-in plugin: it already comes with the server. The `.zip` is for updating it before
the next server release (same id, higher version) or for putting it back after removing it from a custom build.

To install a downloaded `.zip`: *Settings → System → Plugins → Choose .zip*, then restart. Until plugin signing exists
(see [Official plugins](#official-plugins)) a `.zip` counts as unsigned, so it needs `QUIMERA_PLUGINS=true`,
`QUIMERA_PLUGINS_DEV=true` and the *Allow unsigned plugins* switch, like any external plugin, and it is only loaded
while they stay on. If you turn them off, an update of a built-in plugin falls back to the built-in version.

Want to add yours? Open an issue or a pull request with a link to its repository: community plugins will be listed
here too, marked as such. A plugin of the community never becomes **Official**: that label is for the ones the project
publishes (and, once signing exists, signs).

| Folder | What it is |
|---|---|
| [`QuimeraReader.Plugins.Abstractions`](QuimeraReader.Plugins.Abstractions) | The contracts: the only thing a plugin should reference. |
| [`QuimeraReader.Plugins.Comics`](QuimeraReader.Plugins.Comics) | The comics & manga plugin. Built into the server and the reference example. |

## Managing plugins

Everything is done from *Settings → System → Plugins* (administrators only). A loaded plugin can't be unloaded while
the server runs, so every change is staged and applied on the next restart; the screen says so and offers a restart
button (with Docker's `restart: unless-stopped` the container comes back on its own).

| Action | How | Notes |
|---|---|---|
| **Turn on / off** | The switch next to each plugin. | Works for built-in plugins too. Nothing is deleted (see below). |
| **Install or update** | *Choose .zip*: `plugin.json` plus its `.dll` files, at the root of the zip or in one folder. | Validated before it's accepted (manifest, contract, the main `.dll`, size, no paths outside its folder). Replaces the installed version on restart. |
| **Update an official plugin without a new server release** | Install a `.zip` with the **same id** as the built-in plugin and a **higher version**. | It replaces the built-in one; if it fails to load, the built-in one is used. |
| **Uninstall** | *Uninstall* next to an external plugin. | Built-in plugins can only be turned off. *Undo* cancels a pending install or uninstall. |
| **Configure** | The fields under *Plugin settings* (an API key…). | Secrets are never sent back to the apps. They are kept when the plugin is off. |

**What happens to a plugin's books when it's off or uninstalled.** Nothing is deleted. The server remembers which
plugin opened each file extension, so those books stay in the library and the apps show *Needs the plugin "…"*
instead of trying to open them; new files of that format can't be uploaded or imported, and the missing-files audit
doesn't report them. Turn the plugin back on and everything works again.

**Two plugins for the same extension** (say, a community version of the comics plugin): the first one registered
wins (built-in plugins go first) and *Settings* shows the conflict under *Plugin formats*. To use the other one, turn
off the one you don't want.

**Download from the list.** With `QUIMERA_PLUGINS=true`, *Settings → Plugins* also lists the plugins you can download and
marks the installed ones that have a newer version. The server downloads the package over https, checks its SHA-256
against the list and stages it like an uploaded `.zip`. The hash proves the file is the one in the list, not that it's
safe: a downloaded plugin follows the same rules as any other external one. The list is a `plugins.json` published with
every release; `QUIMERA_PLUGINS_CATALOG` points the server to another one (https):

```json
{ "plugins": [ {
  "id": "me.myformat", "name": "My format", "author": "Me", "version": "1.0.0", "contract": "1.0",
  "description": "Reads .myf files.", "homepage": "https://example.com",
  "downloadUrl": "https://example.com/MyPlugin-1.0.0.zip", "sha256": "<64 hex characters>"
} ] }
```

To add yours to the project's list, open a pull request that adds an entry like this one to [`catalog.json`](catalog.json).

Installing external plugins needs `QUIMERA_PLUGINS=true`. Until signing exists every external plugin counts as
**unsigned**, so it is only loaded with `QUIMERA_PLUGINS_DEV=true` and *Allow unsigned plugins* on.

## Offline reading

**The plugin decides.** Plugins run on the server and the apps never run plugin code, so the apps offer generic ways
to keep a book on the device and each format picks one in its handler (contract 1.3):

```csharp
public OfflineMode Offline => OfflineMode.Pages;   // default: OfflineMode.None
```

| `OfflineMode` | What the apps do |
|---|---|
| `None` (default) | Nothing: the book page doesn't offer *Available offline*. A format is never copied to devices unless its plugin asks for it. |
| `Pages` | When a user turns on *Available offline*, the apps (web, Android, Windows, desktop) save every page and the page index, and the page viewer reads them from the device. Requires `ReaderKind.Pages`. |

The pages saved are the ones your page source hands over in `IPageSource.OpenOfflinePage(index)`, served at
`api/media/books/{id}/offline-pages/{n}` only when your format allows it. By default it's the same image as
`OpenPage`; override it to ship something else for devices (smaller, recompressed, watermark-free…). The server tells
the apps what each book allows in its `offline` field (`file` for EPUB and audio, `pages`, or `none`), so a new
mode can be added to the contract without the apps guessing from the format.

> **Warning:** a plugin runs inside the server with the server's permissions: it can read your library, your
> database and your users. Install only plugins you trust.

## Extension points (contract 1.4)

| Contract | What it gives you |
|---|---|
| `IQuimeraPlugin` | Entry point. `ConfigureServices(IServiceCollection)` runs before the server starts. |
| `IBookFormatHandler` | A new book format: the scanner and the upload pick up its extensions, the import reads its metadata and cover, and the server serves its pages. |
| `IPageSource` | The pages of a book made of images, in reading order. |
| `IBookMetadataProvider` (1.1) | Metadata and cover search for the plugin's formats, with its own settings (an API key…). See [5. A metadata provider](#5-a-metadata-provider-contract-11). |
| `IBookFormatHandler.Offline`, `IPageSource.OpenOfflinePage` (1.3) | Whether and how the format's books are read offline. See [Offline reading](#offline-reading). |
| `BookFileMetadata.SeriesNumberUnit`, `MetadataQuery.SeriesNumberUnit` (1.4) | Whether the number in the series is a volume, an issue or a chapter. The server stores it, the apps write "Vol. 3" or "Ch. 120" and sort loose chapters after the volumes, and metadata providers get it back. |
| `MetadataResult.SourceUrl` (1.2) | The result's page on the service. The book's page credits the service with a link to it (some services, like Comic Vine, require it). |

Plugins can't change the apps' compiled interface. A format declares how it is read (`ReaderKind`) and the apps use
their own viewer for it: today `ReaderKind.Pages`, an image viewer that reads page by page (with manga mode and
double page) or as a vertical scroll (webtoon), with zoom. A page source can suggest the mode with `IPageSource.Flow`. Anything that can be turned into one image per page (comics, scanned books, a PDF rendered to images…) gets the
full reading experience without touching the apps.

Other extension points from adr/0002 (events, endpoints under `/api/plugins/{id}/`) will be
added to the contract as minor versions.

## Writing a plugin

### 1. Project

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <!-- Copy NuGet dependencies to the output folder: they travel with the plugin -->
    <CopyLocalLockFileAssemblies>true</CopyLocalLockFileAssemblies>
  </PropertyGroup>
  <ItemGroup>
    <!-- The server already has the contracts: don't ship your own copy -->
    <Reference Include="QuimeraReader.Plugins.Abstractions">
      <HintPath>path/to/QuimeraReader.Plugins.Abstractions.dll</HintPath>
      <Private>false</Private>
    </Reference>
  </ItemGroup>
</Project>
```

Until `QuimeraReader.Plugins.Abstractions` is published on NuGet, reference the DLL from a server build (or the
project, if you work inside this repository).

### 2. Entry point

Exactly one public class implementing `IQuimeraPlugin`, with a parameterless constructor and the same id as
`plugin.json`:

```csharp
using Microsoft.Extensions.DependencyInjection;
using QuimeraReader.Plugins;

public sealed class MyPlugin : IQuimeraPlugin
{
    public string Id => "me.myformat";

    public void ConfigureServices(IServiceCollection services) =>
        services.AddSingleton<IBookFormatHandler, MyFormatHandler>();
}
```

### 3. A book format

```csharp
public sealed class MyFormatHandler : IBookFormatHandler
{
    public string FormatId => "myformat";                       // what the apps receive in "format"
    public IReadOnlyCollection<string> Extensions { get; } = [".myf"];
    public ReaderKind ReaderKind => ReaderKind.Pages;

    public Task<BookFileMetadata> ReadMetadataAsync(string path, CancellationToken ct = default)
    {
        // Throw if the file is damaged: the scanner records it and won't retry it in a loop.
        // Everything is optional; what's missing falls back to the file name.
        return Task.FromResult(new BookFileMetadata
        {
            Title = "…",
            Authors = ["…"],
            SeriesName = "…", SeriesVolume = 1, SeriesNumberUnit = SeriesNumberUnit.Volume,
            PageCount = 24,
            Direction = ReadingDirection.LeftToRight,
            CoverImage = File.ReadAllBytes("…"),               // usually the first page
        });
    }

    // Opened for each page request and disposed right after: keep it cheap to open.
    public IPageSource OpenPages(string path) => new MyPages(path);
}
```

`OpenPage(index)` must return a stream that is still readable after the `IPageSource` is disposed (a copy in memory
or a file), plus its MIME type (`image/jpeg`, `image/png`, `image/webp`…).

The comics plugin is a complete example: [`ComicBookFormatHandler`](QuimeraReader.Plugins.Comics/ComicBookFormatHandler.cs)
and [`ComicArchive`](QuimeraReader.Plugins.Comics/ComicArchive.cs), with its tests in
[`QuimeraReader.Tests/Plugins`](../QuimeraReader.Tests/Plugins).

### 4. Manifest

`plugin.json`, next to the DLLs:

```json
{
  "id": "me.myformat",
  "name": "My format",
  "author": "Me",
  "version": "1.0.0",
  "description": "Reads .myf files.",
  "contract": "1.0",
  "assembly": "MyPlugin.dll",
  "permissions": [ "book-formats" ]
}
```

- `id`: letters, digits, `.`, `-` and `_`, starting with a letter or digit (100 at most). Unique: a plugin with the id of one already loaded is skipped.
- `contract`: the minimum contract version you need. The server loads the plugin if the major version matches and
  its minor version is the same or newer. Otherwise it reports the mismatch and doesn't load it.
  A plugin with metadata providers needs `"1.1"`.
- `assembly`: the DLL with your `IQuimeraPlugin`, in the plugin's folder.

### 5. A metadata provider (contract 1.1)

A format can bring its own metadata search. Register one or more `IBookMetadataProvider` in `ConfigureServices`:

```csharp
services.AddSingleton<IBookMetadataProvider, MyProvider>();

public sealed class MyProvider : IBookMetadataProvider
{
    public string Id => "me.myformat.mysource";          // unique, used for its settings
    public string Name => "My source";                    // shown as the source of the data
    public IReadOnlyCollection<string> FormatIds => ["myformat"]; // the IBookFormatHandler.FormatId it serves
    public IReadOnlyList<PluginSetting> Settings =>
        [new PluginSetting("ApiKey", new PluginText("API key", "Clave de API"), Secret: true)];

    public Task<IReadOnlyList<MetadataResult>> SearchAsync(MetadataQuery query, CancellationToken ct) => ...;
}
```

- The server uses a plugin's providers **only** for books of its formats, and **instead of** the core ones (Google
  Books, Open Library…): book services, without an ISBN, matched comics to unrelated books. EPUBs keep using the core
  providers.
- They are used when a book is imported or its metadata is completed (`Interactive = false`: the first result whose
  authors match is applied without review) and in the cover and metadata search (`Interactive = true`: the user
  chooses). Return only safe matches when `Interactive` is false.
- `MetadataQuery` carries the title or the user's text, the series and number from the file, the known authors, the
  original file name, what the file says the book is (`Categories`) and **only this provider's settings**.
- Settings are filled in by an admin in *Settings → System → Plugins* and stored in `SystemSettings` as
  `plugin:{providerId}:{key}`. Secrets are never sent back to the apps. A provider never sees other settings.
- A provider that throws or takes more than 20 seconds is skipped: it can't break an import.
- Ask only for metadata and cover URLs. Never download content (pages, chapters) from a third-party service.
- Respect the service's terms: rate limits, caching and attribution. Fill `SourceUrl` (https only) so the book's
  page links back to it. The comics plugin's `ComicVineLimiter` is an example (requests per hour, spacing, cache,
  back-off when the service says you went too fast).

`IBookFormatHandler` also gained `ReadMetadataAsync(path, originalFileName)`, with a default implementation: uploads
are read from a temporary file, so this is where a format gets the real file name (the comics plugin reads the
series and number from "Invencible #14-19.cbr").

`BookFileMetadata` (1.1) also carries `SeriesVolumeEnd` (the last number of a range such as "#14-19"), `Universe`
and `Publisher`; `MetadataResult` carries `Universe` and `Publisher`. The server puts the universe on the book's
series when it has none (or on the book when it has no series): a format plugin decides what the universe is, the core
only stores it.

## Packaging

1. `dotnet publish -c Release` and put the output plus `plugin.json` in one folder.
2. Zip the folder's contents (`MyPlugin-1.0.0.zip`), leaving out `QuimeraReader.Plugins.Abstractions.dll` (the server
   brings its own), and install it from *Settings → System → Plugins* (see [Managing plugins](#managing-plugins)).
   You can also copy the folder by hand into `/config/plugins` (or `QUIMERA_PLUGINS_DIR`) and restart.

*Settings → System → Plugins* lists every plugin with its version and, if it wasn't loaded, why. The server log says
the same at startup (`Plugin … cargado` / `no cargado: …`).

### Official plugins

Plugins published by the QuimeraReader project are marked **Official** and listed first. Today they are the built-in
ones (comics is the first). The plan, together with signing (adr/0002, adr/0003): an official catalog in the project's
repository, where every plugin we sign and publish shows up in *Settings → Plugins* on its own, ready to install after
the server checks its hash and the project's signature.

## How loading works

- Built-in plugins (comics) are compiled with the server: they aren't third-party code, so they don't depend on
  `QUIMERA_PLUGINS`. They are on unless an admin turns them off.
- Each external plugin is loaded in its own `AssemblyLoadContext`, so two plugins can use different versions of the
  same library. The contracts (`QuimeraReader.Plugins.Abstractions`) and `Microsoft.Extensions.*` are shared with the
  server, so your `IBookFormatHandler` is the same type the server asks for.
- **A failing plugin doesn't stop the server.** If your class or `ConfigureServices` throws, nothing it registered is kept.
  If one of your formats, metadata providers or `IHostedService`s can't be created or started, only that one is left out,
  and *Settings → Plugins* shows the error. A format must declare a `FormatId` and at least one extension, and can't
  claim `.epub`.
- If two plugins claim the same extension, the first one registered wins (built-in plugins go first).

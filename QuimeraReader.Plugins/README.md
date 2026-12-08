# QuimeraReader server plugins

A plugin is a .NET library that the QuimeraReader server loads at startup. It can register services in the server's
dependency injection container and, through them, plug into the extension points the server exposes. The design and
the security model are in [adr/0002](../adr/0002-plugins-y-claves-de-api.md); the book-format extension point is in
[adr/0003](../adr/0003-formatos-de-libro-como-plugins.md).

| Folder | What it is |
|---|---|
| [`QuimeraReader.Plugins.Abstractions`](QuimeraReader.Plugins.Abstractions) | The contracts: the only thing a plugin should reference. |
| [`QuimeraReader.Plugins.Comics`](QuimeraReader.Plugins.Comics) | The comics & manga plugin (CBZ, CBR, CB7). Built into the server and the reference example. |

> **Warning:** a plugin runs inside the server with the server's permissions: it can read your library, your
> database and your users. Install only plugins you trust.

## Extension points (contract 1.0)

| Contract | What it gives you |
|---|---|
| `IQuimeraPlugin` | Entry point. `ConfigureServices(IServiceCollection)` runs before the server starts. |
| `IBookFormatHandler` | A new book format: the scanner and the upload pick up its extensions, the import reads its metadata and cover, and the server serves its pages. |
| `IPageSource` | The pages of a book made of images, in reading order. |

Plugins can't change the apps' compiled interface. A format declares how it is read (`ReaderKind`) and the apps use
their own viewer for it: today `ReaderKind.Pages`, an image viewer that reads page by page (with manga mode and
double page) or as a vertical scroll (webtoon), with zoom. A page source can suggest the mode with `IPageSource.Flow`. Anything that can be turned into one image per page (comics, scanned books, a PDF rendered to images…) gets the
full reading experience without touching the apps.

Other extension points from adr/0002 (events, endpoints under `/api/plugins/{id}/`, metadata providers) will be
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
            SeriesName = "…", SeriesVolume = 1,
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

- `id`: letters, digits, `.`, `-` and `_`. Unique: a plugin with the id of one already loaded is skipped.
- `contract`: the minimum contract version you need. The server loads the plugin if the major version matches and
  its minor version is the same or newer. Otherwise it reports the mismatch and doesn't load it.
- `assembly`: the DLL with your `IQuimeraPlugin`, in the plugin's folder.

## Installing

1. Publish the plugin (`dotnet publish -c Release`) and put the output plus `plugin.json` in its own folder inside
   `/config/plugins` (or the folder in `QUIMERA_PLUGINS_DIR`): `/config/plugins/myformat/plugin.json`,
   `/config/plugins/myformat/MyPlugin.dll`, and its dependencies.
2. Turn plugins on: `QUIMERA_PLUGINS=true`. Signing isn't implemented yet, so every external plugin counts as
   **unsigned**: also set `QUIMERA_PLUGINS_DEV=true` and turn on *Settings → System → Plugins → Allow unsigned plugins*.
3. Restart the server. Plugins are only loaded at startup.

*Settings → System → Plugins* lists every plugin with its version and, if it wasn't loaded, why. The server log says
the same at startup (`Plugin … cargado` / `no cargado: …`).

### Official plugins

Plugins published by the QuimeraReader project are marked **Official** and listed first. Today they are the built-in
ones (comics is the first). The plan, together with signing (adr/0002, adr/0003): an official catalog in the project's
repository, where every plugin we sign and publish shows up in *Settings → Plugins* on its own, ready to install after
the server checks its hash and the project's signature.

## How loading works

- Built-in plugins (comics) are compiled with the server and always on: they aren't third-party code, so they don't
  depend on `QUIMERA_PLUGINS`.
- Each external plugin is loaded in its own `AssemblyLoadContext`, so two plugins can use different versions of the
  same library. The contracts (`QuimeraReader.Plugins.Abstractions`) and `Microsoft.Extensions.*` are shared with the
  server, so your `IBookFormatHandler` is the same type the server asks for.
- If two plugins claim the same extension, the first one registered wins (built-in plugins go first).

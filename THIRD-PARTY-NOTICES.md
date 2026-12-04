# Third-party notices

QuimeraReader's own code is released under the [MIT License](LICENSE). It builds on the
open-source components listed below, each under its own license. The license texts are
available at the linked project pages (and inside each NuGet package).

## Bundled in the web/desktop/mobile clients

| Component | License | Notes |
| --- | --- | --- |
| [epub.js](https://github.com/futurepress/epub.js) | BSD-2-Clause | `QuimeraReader.Shared/wwwroot/epub.min.js` |
| [JSZip](https://github.com/Stuk/jszip) | MIT (dual MIT / GPL-3.0, used under MIT) | `QuimeraReader.Shared/wwwroot/jszip.min.js` |
| [Bootstrap](https://github.com/twbs/bootstrap) | MIT | `wwwroot/lib/bootstrap` |
| [Bootstrap Icons](https://github.com/twbs/icons) | MIT | `QuimeraReader.Shared/wwwroot/lib/bootstrap-icons` (license file included) |
| [Radzen Blazor Components](https://github.com/radzenhq/radzen-blazor) | MIT | |

## Server and native dependencies (NuGet)

| Component | License |
| --- | --- |
| .NET, ASP.NET Core, EF Core, .NET MAUI, `Microsoft.Extensions.*` | MIT |
| [MediatR](https://github.com/LuckyPennySoftware/MediatR) 14.x | RPL-1.5 or commercial license (see note below) |
| [Whisper.net](https://github.com/sandrohanea/whisper.net) / whisper.cpp | MIT |
| OpenAI Whisper models (ggml format, downloaded at runtime) | MIT |
| [VersOne.Epub](https://github.com/vers-one/EpubReader) | Unlicense |
| [HtmlAgilityPack](https://github.com/zzzprojects/html-agility-pack) | MIT |
| [Polly](https://github.com/App-vNext/Polly) (via `Microsoft.Extensions.Http.Polly`) | BSD-3-Clause |
| [SkiaSharp](https://github.com/mono/SkiaSharp) | MIT |
| [Photino.Blazor](https://github.com/tryphotino/photino.Blazor) | Apache-2.0 |
| [SQLite](https://sqlite.org) (via `Microsoft.Data.Sqlite`) | Public domain |
| [MinVer](https://github.com/adamralph/minver) (build only) | Apache-2.0 |

## Test-only dependencies (not shipped)

| Component | License |
| --- | --- |
| xUnit | Apache-2.0 |
| FluentAssertions 6.x | Apache-2.0 |
| Moq | BSD-3-Clause |
| coverlet | MIT |

## Note on MediatR

Since version 13, MediatR is dual-licensed under the Reciprocal Public License 1.5 (RPL-1.5)
and a commercial license from Lucky Penny Software, which offers a free Community edition
for individuals and small organisations. MediatR 12.x and earlier are Apache-2.0.

## External services

Metadata lookups query Open Library, Google Books, Hardcover, Goodreads and The StoryGraph.
Only titles and authors are sent. Each service's own terms of use apply.

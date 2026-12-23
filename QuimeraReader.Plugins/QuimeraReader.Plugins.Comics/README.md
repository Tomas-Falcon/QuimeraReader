# Comics & manga plugin (`quimera.comics`)

Reads comic and manga archives in QuimeraReader: the scanner imports them, the server serves their pages and every
app (web, Android, Windows, desktop) opens them in a page viewer, either page by page (with manga mode and double
page) or as a vertical scroll for webtoons, with zoom and progress synced across devices. The plugin declares
`OfflineMode.Pages`, so turning on *Available offline* on a comic makes the apps save its pages to read it without a
connection.

It ships **built into the server** and is on by default (an admin can turn it off in *Settings → System → Plugins*:
your comics stay in the library and open again when you turn it back on), but it is written exactly like a third-party plugin: it only
uses the public contracts in [`QuimeraReader.Plugins.Abstractions`](../QuimeraReader.Plugins.Abstractions) and
nothing from the server. Read it as the reference example for [writing your own plugin](../README.md).

## Formats

| Format | Supported | How |
|---|---|---|
| **CBZ** (zip of images) | ✅ | Random access to each page, no extraction. |
| **CBR** (rar of images) | ✅ | Read with [SharpCompress](https://github.com/adamhathcock/sharpcompress) (RAR 4 and RAR 5). A *solid* RAR is extracted once to a cache folder, because reading one page of a solid archive means decompressing everything before it. |
| **CB7** (7z of images) | ✅ | Same as CBR (7z archives are usually solid). |
| **CBT** (tar) | ➖ | SharpCompress reads tar, but the extension is not registered: it is very rare. A `.cbt` renamed to `.cbz` won't work (it isn't a zip); add the extension in `ComicBookFormatHandler.Extensions` if you need it. |
| **Folder of images** | ❌ | The scanner works with files, and a folder of images is ambiguous: every book folder in the library already has a `cover.jpg`. Zip the folder and rename it to `.cbz` (`zip -0 -r "Title.cbz" folder/`). |
| **PDF** | ❌ | Rendering PDF pages needs a native renderer (PDFium) on the server or pdf.js in the apps. It doesn't belong in this plugin; it could be a separate plugin that implements `IBookFormatHandler` with `ReaderKind.Pages` and renders each page to an image, and the apps would open it with the same viewer. |

The archive type is detected **by its content, not its extension**: plenty of `.cbr` files are really zips.

Pages are the images in the archive (`.jpg .jpeg .png .gif .webp .avif .bmp`) in **natural order** of their full path
(`p2.jpg` before `p10.jpg`, `cap1/…` before `cap2/…`). Hidden files, `__MACOSX/` and anything that isn't an image are
skipped.

## Metadata

The scanner uses [`ComicInfo.xml`](https://anansi-project.github.io/docs/comicinfo/intro) when the archive has one
(the ComicRack schema used by Komga, Kavita, Mylar and most taggers):

| ComicInfo | QuimeraReader |
|---|---|
| `Title` (or `Series` + `Number`, e.g. "Akira #3", "Akira Vol. 3", "Akira Ch. 3") | Title. Without ComicInfo, the file name. |
| `Writer`, `Penciller`, `Inker`, `Colorist`, `Letterer`, `CoverArtist`, `Editor` | Authors, writer first, without duplicates. |
| `Series` (or `AlternateSeries`), `Number` (or `Volume`) | Series and number. A range ("14-19") orders by its first number. With a number, `Volume` tells runs apart: "Batman (2016)", "Batman Vol. 3" are separate series. In manga, manhwa, manhua and webtoons `Volume` is the volume that contains the chapter, so it never splits the series. |
| `Publisher` (or `Imprint`, or `SeriesGroup`) | Universe of the series: "DC Comics" → "DC", "Image Comics, Inc." → "Image". |
| `Summary` | Description. |
| `Genre` | Categories. |
| `Manga` = `Yes` / `YesAndRightToLeft` | "Manga" category and right-to-left reading. If a genre or tag says manhwa, manhua or webtoon, that wins and `Yes` reads left to right. |
| `GTIN` (10 or 13 digits) | ISBN. |
| `Pages/Page[@Type='FrontCover']` | Cover page (otherwise the first page). |

`ComicInfo.xml` is parsed with DTDs disabled (no external entities).

Without ComicInfo, the **file name** gives the series and number: "Invencible #14-19.cbr" → series "Invencible",
issues 14 to 19, ordered as 14; also "Batman 012 (2016)", "Akira v03", "Saga Vol. 3", "Berserk Tomo 5", "Naruto Cap 12",
"One Piece - Chapter 1050", "[Group] Solo Leveling c012", and "Marvel Team-Up 14 - Spider-Man conoce a Invencible"
(series "Marvel Team-Up", 14: the issue title after the dash is not part of the series). Tags in brackets or
parentheses are ignored.

### What kind of comic it is

`ComicClassifier` decides it from the file alone, without internet. Origin and shape are separate answers: a vertical
strip is a *Webtoon*, but it can be Korean, Chinese or Western.

| Clue | Result |
|---|---|
| `Genre`, `Tags` or `Format` in ComicInfo, or a tag in the file name: "(Manga)", "[Manhwa]" | That kind. Manhwa and manhua win over `Manga=Yes`. |
| A publisher of a single origin (Shueisha, Kodansha, Naver, Marvel, DC, Image…) | Manga, manhwa or Western comic. |
| Two of: a manga imprint (VIZ, Ivrea…), a demographic genre (Seinen, Shounen…), Japanese language | Manga, unless the pages are vertical strips. |
| Most sampled pages at least 2.2 times taller than wide (up to six, skipping the cover and the last page) | Webtoon. |

The kind becomes a category (*Manga*, *Manhwa*, *Manhua*, *Webtoon*). Western comics get none, and neither does a file
whose clues aren't enough: it stays unconfirmed instead of being guessed. Webtoons cut into normal-sized pages can't
be told apart by shape.

### Volume, issue or chapter

The number says what it counts, so volume 3 and chapter 3 are different things:

- From the file name: "v03", "Tomo 5" → volume; "c120", "Cap 12", "Ep. 15" → chapter; "#51" → issue. "Naruto v03 c021"
  is chapter 21 (of volume 3).
- From ComicInfo: only `Volume` → volume; `Number` and a different `Volume` in an Asian comic → chapter; a *TPB*,
  *Omnibus*… format → volume; a Western publisher → issue.
- Otherwise, for manga, the length of the file: 120 pages or more is a volume, 8 to 80 a chapter. In between, or in
  other comics, it stays as a plain "#3".

The series page shows volumes first and loose chapters after them.

### Universe → series → issues

The app already groups books as **universe → series → books**. The plugin only says what the file is; the server
applies it with its generic assigners (no comic parsing in the core):

- Every file with a series lands in that series, ordered by number (2 before 10, "#14-19" after "#5-6").
- Each edition or line is its own series ("Flash", "Flash: Earth-X", "Batman (2016)").
- The universe comes from the publisher in ComicInfo, or from Comic Vine when it finds the issue. It is set on the
  series if it has none (never overwriting one set by hand), or on the book if it has no series.
- Without ComicInfo and without a Comic Vine key there is no publisher, so the series stays without a universe; an
  admin can add it from the series page.

### Online metadata

The plugin brings its own providers (contract 1.1, `IBookMetadataProvider`). Comics never use the core book
services (Google Books, Open Library…): without an ISBN, "Akira 3" ended up with another work's synopsis and cover.

| Provider | Key | Covers | What it gives |
|---|---|---|---|
| **AniList** (GraphQL) | No | Manga, manhwa, manhua | Title, story and art authors, synopsis, genres plus the kind (Manga/Manhwa/Manhua from the country of origin), score and votes, cover. |
| **MangaDex** | No | Manga, manhwa, manhua | Same, plus the cover **of that volume** when the number is known. Only the manga, cover and statistics endpoints. |
| **Comic Vine** | Yes (free) | Western comics, and manga published in the West | Series ("volume") and the data of **that issue**: writers then artists, synopsis, cover. |

How a match is chosen:

- The series and number come from ComicInfo, then from the title, then from the file name.
- A title must be at least 80 % similar (accents, case and articles ignored), so "Invincible" doesn't match
  "Invincible Iron Man".
- A result by **another author** is rejected when the author is known.
- AniList and MangaDex only hold Asian comics. When importing, they apply their data only if the file says it's
  manga/manhwa/manhua/webtoon (ComicInfo) or the author is known: by title alone, Image Comics' "Invincible" matched
  a Korean manhwa with the same name. In the cover and metadata search the admin chooses, so they always answer.
- Comic Vine picks **the issue** of a file in three steps:
  1. It searches the series and adds the **original of every translation**: Comic Vine links Aleta's "Invencible"
     (Spanish) to Image's "Invincible", which a search for "Invencible" never returns.
  2. A file with a range ("Invencible #9-13") is a collected volume: it takes the volume that says it collects
     exactly those issues ("Collects Invincible #9-13" is Aleta's volume 5). Collected editions are numbered by
     volume, so their number 9 is not "#9".
  3. Otherwise, that issue number in a series that isn't a collected edition (the original). When several series have
     that number ("Marvel Team-Up" 1972, 1997, 2005…), the rest of the file's title decides: "Marvel Team-Up 14 -
     Spider-Man Conoce a Invencible" is 2005's "Spider-Man Meets Invincible".

  The universe is the story's (Image, Marvel), not the translator's (Aleta, Panini). On import, a numbered book only
  takes the data of its issue: if the issue isn't found, nothing is applied (never the whole series' synopsis).
  Issue lists are fetched once per series and cached, so importing 40 volumes of a series costs a handful of requests
  plus one per volume.
- Comic Vine needs an API key: *Settings → System → Plugins → Comic Vine API key* (free at
  comicvine.gamespot.com/api). Without it, it isn't queried. The key is stored on the server and never sent back.
- Volumes, issues and chapters aren't mixed: "Akira v03" only matches a collected edition or an issue called "Volume 3"
  in Comic Vine (never issue 3 of the periodical), a chapter isn't looked up there when importing, and MangaDex gives
  the cover of the volume that contains the chapter, if the file name says which.
- **Only metadata and cover images** are requested. The plugin never downloads pages or chapters from any service.

#### Comic Vine's terms

Comic Vine's API is free for **non-commercial** use and asks for no more than 200 requests per resource per hour, no
bursts, cached responses and a **link back** wherever its data is shown. The plugin follows them: every request goes
through `ComicVineLimiter` (at most 180 per resource and hour, one every 1.5 s, responses cached for 24 h, and 15
minutes of silence if Comic Vine says the limit was hit), and a book whose data came from Comic Vine shows *Data:
Comic Vine* with a link to its page there. Each server uses its own key; nothing from Comic Vine leaves your server.


## How it plugs in

```
ComicsPlugin : IQuimeraPlugin          ← entry point: registers the format
  └─ ComicBookFormatHandler : IBookFormatHandler
       ├─ Extensions = .cbz .cbr .cb7, ReaderKind = Pages
       ├─ ReadMetadataAsync()  → ComicInfo.xml + cover (one pass, even for solid archives)
       └─ OpenPages()          → ComicArchive : IPageSource (page count, direction, page images)
```

What the server does with it (none of this is in the plugin):

1. **Scanner and upload.** `BookFormatRegistry` adds the plugin's extensions to the incoming-folder scan and to the
   upload endpoint. The file goes through the same import as an EPUB (duplicate detection by hash, metadata cache,
   library layout *Author/Series/Title*), keeping its own extension, which is how the server knows its format later.
2. **Pages.** `GET api/media/books/{id}/pages` returns `{ format, pageCount, direction }` and
   `GET api/media/books/{id}/pages/{n}` returns page *n* (from 0). Pages carry an ETag and are cached by the browser for a day.
3. **Apps.** `GET api/books/{id}` includes `format: "comic"` and `reader: "pages"`. Apps can't load plugin code, so
   they open every `reader: "pages"` book with their built-in page viewer (`PageReader.razor`).
4. **Progress.** Stored like an EPUB position, in the same field, as `page:N` (N from 1) plus the percentage. The
   latest read wins across devices, as with EPUBs, with no database change.

## The viewer

Two reading modes, switched from the header:

- **Pages** (horizontal): one page (or spread) at a time, as in a printed comic or manga.
- **Scroll** (vertical cascade): every page stacked in one column that you scroll with a finger or the wheel, as in a
  webtoon. Only the pages near the screen are downloaded; the page at the top is the saved position (`page:N`, same
  as in page mode). Fit switches between a centered column and full width; zoom widens or narrows the column.

Which mode a book opens in: the reader's choice for that book; otherwise what the file says (`IPageSource.Flow`: this
plugin returns *continuous* when `ComicInfo.xml` has `<Format>Webtoon</Format>` or a *Webtoon* genre); otherwise
pages. The mode picked in another book doesn't carry over. A page much taller than wide (a webtoon strip) also switches the book to
scroll when the reader hasn't chosen.

In page mode:

- Tap the left/right edges or swipe to turn pages; tap the middle to show or hide the bars. Arrow keys, Page Up/Down,
  Space, Home and End on a keyboard.
- **Manga mode** (right to left): turned on by `ComicInfo.xml` and switchable per book from the header. It mirrors taps,
  swipes, arrows, the double-page order and the slider.
- **Double page** automatically on wide landscape screens (≥ 900 px), or forced single/double. The cover is shown alone,
  as in print, and landscape pages (scanned spreads) are always shown alone.
- **Fit** to height (whole page) or to width (scroll down the page, comfortable on a phone in portrait).
- **Zoom**: pinch or double-tap on touch screens, Ctrl + wheel or the zoom buttons on desktop; drag to move around.
- The next pages are preloaded so turning a page doesn't wait for the network.

## Limitations

- Comics are read **online**: the apps fetch the pages from the server and don't keep them for offline reading yet.
  The book page says so instead of offering "Available offline", and the apps don't download the archive.
- No reading statistics (words per minute make no sense for comics).

## Building and testing

```bash
dotnet build QuimeraReader.Plugins/QuimeraReader.Plugins.Comics
dotnet test QuimeraReader.Tests --filter "FullyQualifiedName~Plugins|FullyQualifiedName~PageReaderModel|FullyQualifiedName~ComicPages"
```

To make a test comic: `zip -0 "Test.cbz" *.jpg` (optionally with a `ComicInfo.xml` next to the images) and drop it
in the incoming folder or upload it from the library.

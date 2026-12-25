# Contributing to QuimeraReader

Thanks for helping. Bug reports, ideas and pull requests are welcome, in English or Spanish.

## Reporting a problem or suggesting a feature

Open an [issue](https://github.com/Tomas-Falcon/QuimeraReader/issues/new/choose). For bugs, include the server version
(shown in the app menu), where it happens (web, Android, Windows, Linux) and the server log (`docker logs quimerareader`).
Remove tokens, addresses and other private data before pasting logs. Never attach books you don't have the right to share.

## Pull requests

1. Open an issue first for anything larger than a small fix.
2. Branch from `dev` and target `dev`.
3. You need the .NET 10 SDK (and the `maui-android` workload for the mobile app). Run `dotnet test`.
4. Write commit messages in English.

See [README.md](README.md#local-development-setup) for local setup and [adr/](adr) for design decisions.

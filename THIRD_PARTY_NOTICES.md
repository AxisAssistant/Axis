# Third-Party Notices

Axis uses the third-party software listed below. Each component is the property of its respective owners and is distributed under its own license. The license and copyright information below comes from each package's metadata.

## Libraries included in Axis builds

These NuGet packages are restored at build time and copied into the Axis build output.

| Package | License | Copyright |
| --- | --- | --- |
| [Microsoft.Data.Sqlite](https://github.com/dotnet/efcore) | MIT | © Microsoft Corporation |
| [Microsoft.Data.Sqlite.Core](https://github.com/dotnet/efcore) | MIT | © Microsoft Corporation |
| [SQLitePCLRaw.bundle_e_sqlite3](https://github.com/ericsink/SQLitePCL.raw) | Apache-2.0 | Copyright 2014-2024 SourceGear, LLC |
| [SQLitePCLRaw.core](https://github.com/ericsink/SQLitePCL.raw) | Apache-2.0 | Copyright 2014-2024 SourceGear, LLC |
| [SQLitePCLRaw.lib.e_sqlite3](https://github.com/ericsink/SQLitePCL.raw) | Apache-2.0 | Copyright 2014-2024 SourceGear, LLC |
| [SQLitePCLRaw.provider.e_sqlite3](https://github.com/ericsink/SQLitePCL.raw) | Apache-2.0 | Copyright 2014-2024 SourceGear, LLC |
| [SQLite](https://www.sqlite.org/) (native library bundled in `SQLitePCLRaw.lib.e_sqlite3`) | [Public domain](https://www.sqlite.org/copyright.html) | — |

`Microsoft.Data.Sqlite` is the only direct dependency. The others are its transitive dependencies.

## Software used but not included

Axis does not include the following software. The install scripts download it only after asking the user, or the user installs it separately. Each one is governed by its own license.

| Software | Purpose | License |
| --- | --- | --- |
| [.NET](https://github.com/dotnet/runtime) | Runtime and SDK used to build and run Axis | MIT |
| [Ollama](https://github.com/ollama/ollama) | Local model runtime | MIT |
| Local language model (default: [`qwen3.5:4b`](https://ollama.com/library/qwen3.5)) | Model run by Ollama | See the model's own license |
| [SearXNG](https://github.com/searxng/searxng) (Docker image, optional) | Local web search | AGPL-3.0 |
| [Valkey](https://github.com/valkey-io/valkey) (Docker image, optional) | Cache for SearXNG | BSD-3-Clause |

## Keeping this file up to date

Update this file whenever you add or remove a dependency, or when an upgrade changes a dependency's license. Versions are not listed here; they are pinned in the project files. To list the current packages, including transitive ones, run:

```sh
dotnet list Axis.sln package --include-transitive
```

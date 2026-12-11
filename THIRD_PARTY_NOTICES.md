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
| [ModelContextProtocol](https://github.com/modelcontextprotocol/csharp-sdk) | Apache-2.0 | © Model Context Protocol a Series of LF Projects, LLC. |
| [ModelContextProtocol.Core](https://github.com/modelcontextprotocol/csharp-sdk) | Apache-2.0 | © Model Context Protocol a Series of LF Projects, LLC. |
| [Microsoft.Extensions.AI.Abstractions](https://github.com/dotnet/extensions) | MIT | © Microsoft Corporation |
| [Microsoft.Extensions.Caching.Abstractions](https://github.com/dotnet/runtime) | MIT | © Microsoft Corporation |
| [Microsoft.Extensions.Configuration.Abstractions](https://github.com/dotnet/runtime) | MIT | © Microsoft Corporation |
| [Microsoft.Extensions.DependencyInjection.Abstractions](https://github.com/dotnet/runtime) | MIT | © Microsoft Corporation |
| [Microsoft.Extensions.Diagnostics.Abstractions](https://github.com/dotnet/runtime) | MIT | © Microsoft Corporation |
| [Microsoft.Extensions.FileProviders.Abstractions](https://github.com/dotnet/runtime) | MIT | © Microsoft Corporation |
| [Microsoft.Extensions.Hosting.Abstractions](https://github.com/dotnet/runtime) | MIT | © Microsoft Corporation |
| [Microsoft.Extensions.Logging.Abstractions](https://github.com/dotnet/runtime) | MIT | © Microsoft Corporation |
| [Microsoft.Extensions.Options](https://github.com/dotnet/runtime) | MIT | © Microsoft Corporation |
| [Microsoft.Extensions.Primitives](https://github.com/dotnet/runtime) | MIT | © Microsoft Corporation |
| [JsonSchema.Net](https://github.com/json-everything/json-everything) | MIT (source); NuGet package has an additional agreement, see below | Greg Dennis (author; no copyright notice in package metadata) |
| [JsonPointer.Net](https://github.com/json-everything/json-everything) | MIT (source); NuGet package has an additional agreement, see below | Greg Dennis (author; no copyright notice in package metadata) |
| [Json.More.Net](https://github.com/json-everything/json-everything) | MIT (source); NuGet package has an additional agreement, see below | Greg Dennis (author; no copyright notice in package metadata) |
| [Humanizer.Core](https://github.com/Humanizr/Humanizer) | MIT | Copyright (c) .NET Foundation and Contributors |

The direct dependencies are `Microsoft.Data.Sqlite` and `ModelContextProtocol` (in `Axis.Core`) and `JsonSchema.Net` (in `Axis.Security`). The others are their transitive dependencies.

### Note on JsonSchema.Net, JsonPointer.Net and Json.More.Net

The source code of these packages is licensed under the MIT license. The NuGet packages instead name `OSMFEULA.txt` as their license file. It is the "Open Source Maintenance Fee" agreement of the json-everything project. Under it, users who use the published binaries in revenue-generating activities and have an annual gross revenue of US$10,000 or more are expected to pay a maintenance fee. Smaller users, users who already pay separate support or maintenance fees to the maintainers, and anyone who compiles the libraries from source are exempt. The agreement states that it is not a license fee and that the MIT license governs if the two conflict. Check the agreement shipped in each package if this applies to you.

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

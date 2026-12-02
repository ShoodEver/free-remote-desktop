# Third-party components

AvantRD's own code is under the MIT License (see `LICENSE`).
It uses the components below. Each one is under its own licence - read it before you build and distribute AvantRD.

| Component | Used by | Licence |
|---|---|---|
| SIPSorcery (NuGet package) | Agent (WebRTC) | Its own licence - see https://github.com/sipsorcery-org/sipsorcery/blob/master/LICENSE.md |
| Microsoft.AspNetCore.SignalR.Client (NuGet package) | Agent | MIT - https://github.com/dotnet/aspnetcore/blob/main/LICENSE.txt |
| SignalR JavaScript client (`src/Web/wwwroot/lib/signalr/signalr.min.js`) | Web pages | MIT - https://github.com/dotnet/aspnetcore/blob/main/LICENSE.txt |
| .NET runtime and ASP.NET Core | Web and agent | MIT - https://github.com/dotnet/runtime/blob/main/LICENSE.TXT |

NuGet packages are not stored in this repository - they are downloaded when you build. Their own dependencies come with their own licences.

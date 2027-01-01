# Contributing

Thanks for taking the time. Bug reports, fixes, connectors and documentation are all welcome.

## Getting started

```bash
dotnet build
dotnet test
dotnet run --project src/Switchboard.Server   # console at http://localhost:8080 with the sample channels
```

You need the .NET 10 SDK. The console is plain HTML, CSS and JavaScript modules in `src/Switchboard.Server/wwwroot`; there is no front-end build step.

## Guidelines

- **No real patient data**, anywhere: tests, samples, screenshots, issues. Make people up.
- Keep `Switchboard.Core` free of ASP.NET Core dependencies.
- Add a test for every behaviour change. Pipeline behaviour is tested end to end with real sockets in `PipelineTests`; server behaviour through `WebApplicationFactory` in `ServerTests`.
- Warnings are errors. Follow `.editorconfig`.
- Changes to the channel JSON format must stay backward compatible, or be called out in `CHANGELOG.md`.
- A design change that others will wonder about later deserves a short record in `docs/adr`.

## Commits and pull requests

Write commit messages that say what changed and why, in the imperative ("Retry MLLP sends on connection reset"). Keep pull requests focused on one change.

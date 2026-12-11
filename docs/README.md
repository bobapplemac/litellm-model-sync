# Documentation

- [CLI reference](CLI.md)
- [Settings reference](CONFIGURATION.md)
- [Provider definition reference](PROVIDER-DEFINITIONS.md)
- [Compatibility and acceptance report](COMPATIBILITY.md)
- [Release workflow specification](RELEASE-SPEC.md)

Generate the references, schema and examples using `make docs` or `dotnet run --project src/LiteLlmModelSync -- docs generate --output .`. Use `make docs-check` or replace `generate` with `check` to report stale artifacts. The compatibility report is maintained separately.

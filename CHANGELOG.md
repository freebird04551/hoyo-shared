# Changelog

## 0.2.0-beta.1

- Reimplemented the manager in C# / WPF with a self-contained Windows x64 executable.
- Added read-only discovery from official HYP installation records, registry, saved workspaces and bounded common locations; resolves directory junctions to real paths.
- Added automatic workspace recommendation, collision avoidance and existing-profile adoption.
- Preserved CN-first chunk sourcing, local chunk reuse, content-addressed hardlink pool, staged two-client updates and crash recovery.
- Added local verification, unique disk usage, cache cleanup, stable desktop shortcuts and JSON CLI commands.
- The earlier Python prototype was not published; its installed profile format remains readable.

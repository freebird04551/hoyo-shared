# Changelog

## 0.2.0-beta.2

- Show the current operation stage in the footer, including the wait for Windows to submit a game launch after resource verification finishes.
- Show distinct completion messages for update-only, launch, checks, disk usage and cache cleanup; ignore late progress after completion or cancellation.
- Add WPF UI regression tests for pending launches, completion, cancellation and stale progress, plus launch-request reporting tests.

## 0.2.0-beta.1

- Reimplemented the manager in C# / WPF with a self-contained Windows x64 executable.
- Added read-only discovery from official HYP installation records, registry, saved workspaces and bounded common locations; resolves directory junctions to real paths.
- Added automatic workspace recommendation, collision avoidance and existing-profile adoption.
- Preserved CN-first chunk sourcing, local chunk reuse, content-addressed hardlink pool, staged two-client updates and crash recovery.
- Added local verification, unique disk usage, cache cleanup, stable desktop shortcuts and JSON CLI commands.
- The earlier Python prototype was not published; its installed profile format remains readable.

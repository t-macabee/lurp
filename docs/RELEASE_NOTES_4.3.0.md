# Lurp 4.3.0 (draft)

## Versions

| Component | 4.2.0 | 4.3.0 |
| --- | --- | --- |
| Tool | 4.2.0 | 4.3.0 |
| Database schema | v55 | v57 |
| Extractor | 1.14.0 | 1.15.0 |
| CLI/MCP contract | v9 | v9 |
| Output schema | v8 | v8 |

## User annotations

User annotations belong to the workspace. They survive snapshot reuse, rebuild, and pruning. A snapshot shows a note when it contains the symbol. Retracting a user note removes it from all snapshots. Migration changes annotation IDs and invalidates old annotation cursors. Read the annotations again before retraction.

# Depot for Windows

The Windows version of Depot. Same design, features and Google Drive folders as the Mac app.

- `src/Depot.Core`: finding changes, submits, Google Drive, check outs, and the parts that talk to Windows
- `src/Depot`: the screens
- `tests`: engine tests, a pretend Google Drive, and a run through every screen
- `scripts`: `test.sh`, `shots.sh` (screens), `with-mac.sh` (Mac and Windows sharing one Drive), `publish.sh` (makes `release/Depot`)

Needs the .NET 10 SDK to build. The finished app needs nothing installed.

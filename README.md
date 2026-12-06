# StorageManager (DockWarden)

Windows tray app that monitors and controls Docker Desktop (WSL2) storage.

- **Monitor:** a tray icon coloured by `docker_data.vhdx` size and host free space, plus a dashboard showing the disk size against what Docker actually uses, a breakdown, the largest images, stopped containers and problems found in Docker's logs.
- **Cleanup:** manual cleanup with a dry run, an allow-list, and protection for compose projects and running containers. Volumes are only ever removed from their own window, ticked one by one.
- **Shrink disk:** `wsl --shutdown`, then `Optimize-VHD` or diskpart compaction. Only this step asks for admin rights. It refuses while containers are running.
- **Repair Docker:** stops Docker processes, runs `wsl --shutdown`, renames the stale `run` and secrets folders, restarts Docker Desktop and waits for the engine.
- **Scheduled policy:** off by default, conservative rules, never touches volumes.
- **Also:** a `.wslconfig` editor that backs up first, toast notifications and start at login.

Logs are written to `%LOCALAPPDATA%\DockWarden\logs`.

## Build

```powershell
dotnet test tests\DockWarden.Tests
dotnet publish src\DockWarden.App -c Release -o publish
```

Needs the .NET 10 SDK. The output is a single self-contained `publish\DockWarden.exe`.

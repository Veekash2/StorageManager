# StorageManager (DockWarden)

Windows tray app that monitors and controls Docker Desktop (WSL2) storage.

- **Monitor:** a tray icon coloured by `docker_data.vhdx` size and host free space, plus a dashboard showing the disk size against what Docker actually uses, a breakdown, the largest images, stopped containers and problems found in Docker's logs.
- **Cleanup:** manual cleanup with a dry run, an allow-list, and protection for compose projects and running containers. Volumes are only ever removed from their own window, ticked one by one.
- **Shrink disk:** `wsl --shutdown`, then `Optimize-VHD` or diskpart compaction. Only this step asks for admin rights. It refuses while containers are running.
- **Repair Docker:** stops Docker processes, runs `wsl --shutdown`, renames the stale `run` and secrets folders, restarts Docker Desktop and waits for the engine.
- **Scheduled policy:** off by default, conservative rules, never touches volumes.
- **Storage explorer:** a WizTree-style view of everything using space on a drive or folder.
  - **Scan:** read-only and parallel, about 15-35 s for a full C: with 2 million files, no admin needed.
  - **Fast scan (admin):** reads the NTFS file table directly, like WizTree: a full C: (4.4 million records) in about 6 s. It runs in a separate admin process that only reads, covers folders the normal scan can't open, counts hard-linked files once, and counts Windows-compressed (CompactOS/WOF) files by their real compressed size.
  - **Views:** a size tree, a treemap you can zoom into, the 1,000 largest files, totals by file type, search, and "space hogs" with advice (virtual disks, package caches, temp files, `node_modules`, `hiberfil.sys` and similar).
  - **What isn't counted:** links aren't followed, and online-only OneDrive files count as 0.
  - **Removing things:** the only action is "Move to Recycle Bin", one item at a time, after you confirm. Windows, Program Files, profile folders, Docker's files and virtual disks are always refused. The memory is released when the window closes.
- **Scheduled temp cleanup:** off by default, with its own daily time or interval (tray menu "Scheduled temp cleanup…", or "Temp cleanup…" in the storage explorer).
  - Only cleans `%LOCALAPPDATA%\Temp`, plus `C:\Windows\Temp` when the app runs as admin.
  - Removes files neither created nor changed in the last N days (7 by default), then old empty folders.
  - Files in use are skipped and links are never followed.
  - Deletion is permanent (not the Recycle Bin), so there is a dry run that lists exactly what would go.
  - Every deleted file is logged.
- **Memory:** a window showing what is using RAM, grouped by app (all Chrome processes as one row), with totals and the Docker/WSL VM. Open it from the tray menu "Memory (what's using RAM)…" or the storage explorer. Every action asks first and is logged:
  - **Trim:** pushes an app's memory out of RAM. Nothing closes, and the memory comes back when the app needs it.
  - **Close app:** asks the app to close, like clicking X.
  - **End app:** force-ends it. You have to type END to confirm.
  - **Clear cache:** empties Windows' standby (cached) memory. Needs one admin prompt.
  - **Free WSL RAM:** drops the WSL VM's file cache. Docker and containers keep running.
  - **WSL limits:** a link to the `.wslconfig` editor, so you can cap the VM's memory.
  - **Never offered for close or end:** Windows processes, services, the WSL VM and DockWarden itself.
- **Also:** a `.wslconfig` editor that backs up first, and toast notifications.
- **Start at login:** turned on the first time the app runs (a per-user Run entry, no admin needed). Turn it off in Settings and it stays off.

Logs are written to `%LOCALAPPDATA%\DockWarden\logs`.

## Build

```powershell
dotnet test tests\DockWarden.Tests
dotnet publish src\DockWarden.App -c Release -o publish
```

Needs the .NET 10 SDK. The output is a single self-contained `publish\DockWarden.exe`.
Publishing also writes `publish\DockWardenSetup.exe`, the installer.

## Install

Run `DockWardenSetup.exe`. It installs for the current user only, with no admin needed:

- the app goes to `%LOCALAPPDATA%\Programs\DockWarden\DockWarden.exe`;
- a **DockWarden** shortcut is added to the Start menu;
- start at login is turned on (you can untick it in setup or switch it off later in Settings);
- an entry is added under Settings › Apps, so you can uninstall it there.

To update, run a newer `DockWardenSetup.exe`. It closes the running copy and replaces it, and keeps your settings and logs (`%LOCALAPPDATA%\DockWarden`). `DockWardenSetup.exe --install --quiet` installs with no windows. Uninstalling removes the app, the shortcut and the startup entry, but keeps your settings and logs.

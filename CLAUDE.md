# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Project Overview

A Windows system tray application built with .NET 10 / WPF using the [H.NotifyIcon.Wpf](https://github.com/HardcodetNet/H.NotifyIcon) library. It runs a **ComfyUI server** headless in the background. The tray icon is **red when nothing is running, and green with a letter when an engine is**: C for ComfyUI, O for Ollama, B for Basalt. `TrayStatus.cs` picks the letter (C beats Ollama; between C and B it is B unless Basalt has no model loaded; the tooltip names all), Ollama and Basalt are polled every two seconds, and `scripts/make-icons` draws the icons. The context menu has a submenu per engine: ComfyUI, Ollama (`OllamaManager.cs`, launching `OllamaPath`, default `%LOCALAPPDATA%\Programs\Ollama\ollama app.exe`) and Basalt (see below). It can also open the **Configuration** dialog, open a live **Logs** window, show About, and Exit. There is no visible main window, and the ComfyUI server is launched with no console window. It includes a WiX v3 MSI installer (per-user: installs to `%LocalAppData%\Programs\ComfyTray`, no elevation, registers auto-start via `HKCU\...\Run`) and a GitHub Actions release pipeline. It also serves a small **REST API** so ComfyUI can be started, stopped and queried without the tray menu.

## Build & Test Commands

```bash
# Build
dotnet build ComfyTray.csproj -c Release

# Run tests (xUnit)
dotnet test ComfyTray.Tests/ComfyTray.Tests.csproj

# Publish
dotnet publish ComfyTray.csproj -c Release -o bin/Release/net10.0-windows/publish

# Create a release (increments patch version, tags, and pushes)
./scripts/make-release
```

## Architecture

- **ComfyTray** (`ComfyTray.csproj`) - .NET 10 WPF WinExe. `App.xaml` sets `ShutdownMode="OnExplicitShutdown"` so the app stays alive in the tray. `MainWindow.xaml` is a zero-size invisible window that hosts a `TaskbarIcon` from H.NotifyIcon.
- **ComfyTrayGuard** (`ComfyTrayGuard/`) - a per-machine Windows service running as LocalSystem. On request from the tray, over the `ComfyTrayGuard` named pipe, it adds and removes Windows Firewall *block* rules for the ComfyUI process tree. Its protocol is deliberately incapable of granting network access.
- **Shared** (`Shared/`) - sources compiled into the tray, the guard and the tests alike. Kept free of Windows APIs (no registry, COM, P/Invoke or `System.IO.Path`); `GuardPortabilityTests` enforces that.
- **ComfyTray.Tests** (`ComfyTray.Tests/`) - xUnit tests, targeting cross-platform `net10.0` so the guard and API logic can be tested off Windows. It references no projects: it `<Compile Include>`s the sources directly, so a new root-level source file needs adding to that list.
- **ComfyTray.Installer** (`ComfyTray.Installer/`) - WiX v3 MSI installer. Per-user (no elevation): installs to `%LocalAppData%\Programs\ComfyTray`, creates Start Menu/Desktop shortcuts, and registers auto-start via `HKCU\...\Run`.
- **ComfyTrayGuard.Installer** (`ComfyTrayGuard.Installer/`) - WiX v3 MSI for the guard service. Per-machine, elevated.
- **ComfyTray.Bundle** (`ComfyTray.Bundle/`) - WiX Burn bundle chaining both MSIs into `ComfyTrayBundle.exe`. The guard is optional (`ComfyTraySetup.exe InstallGuard=0`).

## Basalt

[Basalt](https://github.com/jesdga95/basalt) is a console-only LLM server. `BasaltManager.cs` owns the process; `BasaltLaunch.cs` holds the portable, tested parts (finding the exe, arguments, reading `/health`). It runs the newest `app\basalt-v*-windows-x64\bin\basalt.exe` under `BasaltDirectory` (default `%USERPROFILE%\basalt`) with that folder's `basalt_config.json`, always passing `--host`/`--port` from `BasaltHost`/`BasaltPort` (default `0.0.0.0:8080`), because Basalt otherwise listens on loopback only. There is no API key, by choice.

"Check for updates" and "Upgrade Basalt" live in `BasaltUpdater.cs`; `BasaltRelease.cs` verifies the minisign signature on the release's `release.json` against a pinned key (via BouncyCastle, whose DLL the MSI must ship). A release unpacks beside the old one with its `bin` named `bin.pending`, so `FindExecutable` ignores it until `uv sync`, `basalt config check` and `basalt doctor` have passed. Old versions are kept. Those checks run as `basalt.exe` and so look like a running Basalt: `Activate` must be called under `_swap`.

- **Sharing the GPU**: ComfyUI and Basalt both stay running, but only one can have models loaded. Starting Basalt has ComfyUI unload (`ComfyMemory.cs`: `/free`, then wait for `vram_free`, since torch's figures miss dynamic VRAM) and stops it only if it won't. Starting ComfyUI asks Basalt to unload (`BasaltManager.Unload`), which a busy Basalt refuses. After that the tray doesn't arbitrate; comfy-chatbot does it per job. Ollama and Basalt still stop each other. Every start goes through the `_swap`-guarded methods in `MainWindow.xaml.cs`, which must never run on the UI thread.
- Unlike Ollama, a Basalt the tray started stops when the tray exits (kill-on-close job object).
- **Idle unload**: `BasaltIdleUnloadMinutes` (default 5, 0 = never) becomes `--idle-unload`. Basalt then frees the GPU but keeps listening, and reloads on the next request. It still counts as running.
- HTTP 200 from `/health` does not mean ready; `loaded` does. Neither `loaded` nor `loading` means idle.

## Watch for user logon

`WatchForUserLogon` (default off) frees the GPU when another user takes the physical console: every running engine is stopped, and the same ones start again when this session returns. `SessionYield.cs` remembers which. A start or stop asked for in the meantime wins, so user-requested stops go through `StopByRequest`, not straight to a manager.

## REST API

`ApiRoutes.cs` holds the routing table; `ApiServer.cs` is the transport. On by default, bound to `0.0.0.0:8765`; `ApiEnabled`, `ApiHost` and `ApiPort` in `%APPDATA%\ComfyTray\config.json` change that. There is **no authentication** — it is meant for a trusted home network.

| Route | Methods | Returns |
|---|---|---|
| `/api/status` | GET | `{"running":true,"state":"running","pid":123,"port":8000,"uptimeSeconds":42.5,"changed":false}` |
| `/api/start` | POST, GET | the same payload; `changed` says whether this call started it |
| `/api/stop` | POST, GET | the same payload |
| `/api/ollama/status`, `/api/ollama/start`, `/api/ollama/stop` | as above | the same payload for Ollama (`port` is always null) |
| `/api/basalt/status`, `/api/basalt/start`, `/api/basalt/stop` | as above | the same payload for Basalt; `state` can also be `starting`, `loading` or `idle` (model unloaded, reloads on request), all with `running: true`. Start returns before the model has loaded |
| `/` | GET | plain-text endpoint listing |

Start and stop are idempotent (`200` with `changed: false`, not an error). A launch failure is a `500` carrying the reason. The transport is hand-rolled over `TcpListener` rather than `HttpListener` because http.sys refuses a non-loopback prefix without an admin URL ACL, which a per-user install cannot create. Reaching the API from another machine needs an inbound firewall rule, which the per-user MSI also cannot add; the About box gives the `netsh` command.

## Release Process

Releases are triggered by pushing a `v*.*.*` tag (or manual workflow_dispatch). After completion of a feature or bug fix, please commit and push changes before running `scripts/make-release`

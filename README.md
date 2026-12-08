# Basalt Tray

A Windows system tray icon for [Basalt](https://github.com/jesdga95/basalt), the local LLM inference server. Start
and stop it, see at a glance whether the model is loaded, open its web pages, and switch between the Basalt releases
you have installed side by side.

This is an unofficial companion tool. It is not part of the Basalt project.

## Features

- **Status at a glance.** The icon shows whether Basalt is stopped, starting, loading (with a percentage), ready or
  failed. Notifications appear when the model is ready or when a start fails.
- **Start, stop and restart** from the menu. A stop is clean: Basalt gets Ctrl+C, the same as pressing it in a
  terminal, so the server shuts its engine down properly. The tray forces processes to end only when that does not
  work.
- **Open the web pages.** Double-click for the stats page; the menu also opens the request monitor.
- **Logs.** Follow `basalt.log` live, or open the error log.
- **Switch releases.** Choose another installed release from the menu, for trying a new version or rolling back.
- **Start with Windows.** Optional, from the menu.
- **Command line.** `--cli status|start|stop|restart` runs the same actions from scripts.
- **Finds a running Basalt.** A Basalt started some other way, from a terminal for example, is found and can be
  stopped.

Basalt keeps running when you exit the tray.

## Requirements

- Windows 10 or 11, x64.
- The [.NET 11 Desktop Runtime](https://dotnet.microsoft.com/download) to run it, or the .NET 11 SDK to build it.
- A Basalt Windows release set up as its documentation describes: unzipped, with a `.venv` holding its Python
  requirements and a `basalt_config.json`. Basalt itself needs an NVIDIA Blackwell GPU and the CUDA 13 runtime.

## Layout

The tray expects the Basalt releases to sit side by side, as each release unzips into its own folder:

```
basalt\
├── basalt-v0.7.1-windows-x64\   a release: bin\basalt.exe, .venv\, basalt_config.json, ...
├── basalt-v0.8.0-windows-x64\   another release
└── tray-cs\                     this repository
    ├── BasaltTray.json          your settings (copied from BasaltTray.example.json)
    └── publish\BasaltTray.exe   after building
```

It looks upward from its own folder for the first folder that holds `basalt-v*` releases. Placed inside a release
folder instead, it controls that release.

## Install

Download `BasaltTray-vX.Y.Z-win-x64.zip` from [Releases](https://github.com/jjtroberts/basalt-tray/releases) and
unzip it into the folder that holds your Basalt releases. This gives `basalt\BasaltTray\BasaltTray.exe` next to
`basalt\basalt-v0.7.1-windows-x64\`.

## Build

To build it yourself instead:

```powershell
git clone https://github.com/jjtroberts/basalt-tray.git tray-cs
cd tray-cs
dotnet publish -c Release -o publish
```

This makes `publish\BasaltTray.exe`, a single file of about 150 KB.

## Set up

1. Copy `BasaltTray.example.json` to `BasaltTray.json`.
2. If the CUDA 13 runtime DLLs (`cudart64_13.dll`, `cublas64_13.dll`) are not on your `PATH`, set `cudaBin` to the
   folder that holds them.
3. Run `publish\BasaltTray.exe`. To start it at sign-in, tick **Start tray with Windows** in its menu.

Without a `BasaltTray.json`, the tray uses the newest release and leaves `PATH` as it is.

## Using it

| Icon | Meaning |
|---|---|
| grey, no dot | stopped |
| amber dot | starting, loading (the tooltip shows the percentage) or stopping |
| green dot | ready |
| blue dot | running with no model loaded, or another Basalt (another release, say) answering on the configured port |
| red dot | exited while starting; the notification shows the last line of its log |

Right-click for the menu:

- the release and its state
- **Start**, **Stop**, **Restart**
- **Open stats page** (`/`, also on double-click) and **Open request monitor** (`/api-monitor`)
- **Follow log** (a PowerShell window tailing `basalt.log`), **Open error log**, **Open basalt folder**
- **Basalt folder**: the installed releases. Choose one to switch to it. Switching is allowed while Basalt is stopped.
- **Start tray with Windows**
- **Exit tray**: Basalt keeps running

Only one tray runs per install.

## How starting and stopping work

**Start** runs `bin\basalt.exe serve --config basalt_config.json` in the release folder:
- with no window;
- with output going to `basalt.log` and errors to `basalt.err.log`;
- with `cudaBin` put first on `PATH`.

The tray reads the port and host from the config's `server` section, then watches `GET /health` and the process list.

**Stop** sends Ctrl+C to Basalt's hidden console. The server logs `[server] stopping`, tells its engine to quit and
exits. The tray waits up to `stopTimeoutSeconds` for every process to end, then forces the rest.

Whether a program responds to Ctrl+C is inherited from whatever started it, and some shells and tools turn it off.
The tray turns it back on before starting Basalt, so a Basalt started from the tray always stops cleanly. A Basalt
started some other way may ignore Ctrl+C. If it shows no sign of stopping within 5 seconds, the tray forces it and
says so in the notification. Signs of stopping are the `[server] stopping` line, `/health` going quiet, or its
processes exiting.

The engine runs in a Windows job object that ends with the server, so a forced stop leaves nothing behind either.

## Switching releases from scripts

The **Basalt folder** menu rewrites only the `"root"` line of `BasaltTray.json`. A script can do the same. A
running tray notices the change within `pollSeconds` and moves to that release. For a clean switch, stop Basalt
first, rewrite `root`, then start it:

```powershell
publish\BasaltTray.exe --cli stop | Write-Output
# rewrite "root" in BasaltTray.json
publish\BasaltTray.exe --cli start | Write-Output
```

## Command line

```powershell
publish\BasaltTray.exe --cli status  | Write-Output   # state, address and the processes found; exit 0 when ready
publish\BasaltTray.exe --cli start   | Write-Output   # start and wait until the model is loaded
publish\BasaltTray.exe --cli stop    | Write-Output
publish\BasaltTray.exe --cli restart | Write-Output
publish\BasaltTray.exe --root ..\basalt-v0.8.0-windows-x64 --cli status | Write-Output
```

Pipe the output, to `Write-Output` or `Out-String` for example. `BasaltTray.exe` is a windowed app, so without a pipe
PowerShell neither waits for it nor shows what it prints. `--root` points one command at another release folder.

## Settings

`BasaltTray.json`, in the exe's folder or any folder above it. It allows `//` comments, and every key is optional.

| Key | Default | Meaning |
|---|---|---|
| `root` | the newest release | The release folder, relative to this file. Rewritten by the Basalt folder menu. |
| `releasesDir` | the nearest folder above with releases | Where the release folders are, relative to this file. |
| `config` | `basalt_config.json` | The config passed to `basalt serve`, relative to the release folder. |
| `cudaBin` | empty | A folder with the CUDA 13 runtime DLLs, put first on Basalt's `PATH`; relative to this file. |
| `stopTimeoutSeconds` | 60 | How long Stop waits for a clean shutdown before forcing. |
| `startTimeoutSeconds` | 300 | How long `--cli start` waits for the model to load. |
| `pollSeconds` | 2 | How often the tray checks the state. |

## Troubleshooting

`BasaltTray.log`, beside `BasaltTray.json`, records starts, stops, state changes, release switches and errors. For a
stop, it includes what Ctrl+C did.

| Problem | What to do |
|---|---|
| "red dot: exited while starting" | Read `basalt.err.log` and `basalt.log` in the release folder. Common causes are a missing model file, CUDA DLLs not found (set `cudaBin`) and too little VRAM. |
| "`.venv\Scripts\python.exe` is missing" | Set up the release's Python environment: `py -3 -m venv .venv` then `.venv\Scripts\pip install -r requirements.txt`. |
| "Basalt ignored Ctrl+C, so it was forced to stop" | It was started by something that turns Ctrl+C off. Start it from the tray to get clean stops. |
| A blue dot and "another basalt is running" | Something answers on the configured port but was not started from this release folder: another release, or a server started elsewhere. |
| The Basalt folder entries are grey | Switching needs Basalt stopped. Stop it first. |

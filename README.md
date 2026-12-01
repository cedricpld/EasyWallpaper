# EasyWallpaper

A multi-monitor desktop wallpaper manager for Windows 11. Assigns local images, looping videos, webcams, web pages, or live video streams independently to each display, with accurate aspect-ratio previews, interactive cropping, and shareable multi-monitor profiles.

---

## Features

- **Real-world monitor layout**: Automatically detects all connected displays (resolution, portrait/landscape orientation, relative virtual-desktop position) and renders them proportionally in the interface.
- **Per-monitor media support**:
  - Local images (`JPG`, `PNG`, `BMP`, `WebP`, `GIF`) via click or drag-and-drop.
  - Looping local videos (`MP4`, `WebM`, `MKV`, `MOV`, `AVI`, `WMV`), muted by default.
  - Real-time live streams: HLS streams (`.m3u8`), direct video URLs, YouTube / YouTube Live, and web video players (automatic fullscreen `<video>` isolation, consent handling, ad fast-forwarding/skipping, and animated loading overlay).
  - Snapshot webcams (`JPG`, `MJPEG`) and webpage-extracted images (automatic Skaping 2160p / `og:image` detection, or custom HTML/CSS/Regex selector) with change detection and configurable refresh interval.
- **Independent fit, crop, and softness filter**:
  - Per-display fit modes: `Fill`, `Fit`, `Stretch`, and `Center`.
  - Real-time preview matching the exact aspect ratio of each monitor.
  - Click-and-drag directly inside the preview (for both images and live video streams) to pan and choose the visible region.
  - GPU-accelerated softness (anti-sharpen) slider (`0.0 px` to `3.0 px`) to smooth compressed or oversharpened webcam feeds with negligible CPU overhead.
- **Multi-monitor profiles (`.ewp`)**:
  - Save and switch between named profiles capturing the combined setup (media sources, fit modes, crop offsets, and filters) of all screens at once, from the top bar or the system tray menu.
  - Export, import, and share profiles via the native Windows Share Sheet using the `.ewp` (UTF-8 JSON) extension, with automatic Windows file association and cross-PC `MonitorIndex` fallback.
- **System integration**:
  - Single-file standalone executable (`EasyWallpaper.exe`) with embedded icon.
  - Single-instance enforcement (`Mutex` + `NamedPipe` IPC) that brings the active window to the foreground or imports double-clicked `.ewp` files without spawning duplicate processes.
  - Persistent system tray icon with `Open`, `Profiles`, `Check for updates`, `Launch on startup`, `Restart`, and `Quit`.
  - Built-in GitHub Releases auto-updater with automatic download and in-place restart.

---

## Usage and Build

### Prerequisites

- Windows 10 / 11 (x64)
- [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) (and [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) to build from source)
- Microsoft Edge WebView2 Runtime (preinstalled on Windows 11)

### Build a standalone `.exe`

Run `Build-EasyWallpaper.bat` or execute:

```bat
dotnet publish EasyWallpaper.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o dist
```

The resulting executable is output to `dist\EasyWallpaper.exe` and can be moved and launched anywhere on its own.

To launch minimized to the system tray (used by Windows auto-startup):

```bat
EasyWallpaper.exe --minimized
```

---

## Technical Architecture

### 1. Monitor Enumeration and DPI

Displays are enumerated through the native `IDesktopWallpaper` COM interface (`GetMonitorDevicePathCount`, `GetMonitorDevicePathAt`, `GetMonitorRect`) to obtain hardware device paths and virtual-screen bounds. `app.manifest` enables `PerMonitorV2` DPI awareness for pixel-accurate placement across mixed-DPI monitor setups.

### 2. Desktop Layer Rendering (Windows 11 24H2 / 26H2)

Instead of calling `IDesktopWallpaper::SetWallpaper` or `SystemParametersInfo` (which may be disabled on unactivated or policy-locked Windows sessions), EasyWallpaper hosts borderless WinForms windows (`WallpaperHostForm`) directly inside the Windows desktop window hierarchy:

1. Sends `0x052C` to `Progman` (`SendMessageTimeout`) to ensure the desktop worker layers are initialized.
2. Detects the active compositor layout:
   - Windows 10 / pre-24H2 Windows 11: parents to the top-level `WorkerW` following `SHELLDLL_DefView`.
   - Windows 11 24H2 / 26H2 (*Raised Desktop*): parents directly to `Progman` using Win32 styles `0x56010000` (`WS_CHILD | WS_VISIBLE | WS_CLIPCHILDREN | WS_CLIPSIBLINGS | WS_TABSTOP`) and `0x08090080` (`WS_EX_NOACTIVATE | WS_EX_LAYERED | WS_EX_CONTROLPARENT | WS_EX_TOOLWINDOW`) along with `SetLayeredWindowAttributes(..., 255, LWA_ALPHA)`.
3. Positions each host window right behind `SHELLDLL_DefView` (the desktop icons layer) and pushes child `WorkerW` windows to `HWND_BOTTOM` so multiple monitors never occlude one another.
4. Listens to `SystemEvents.DisplaySettingsChanged` to re-attach host windows after resolution changes or sleep/wake cycles.

### 3. Media Playback, Web Isolation, and Filters

- **Images and webpage snapshots**: Loaded into memory (`Bitmap`) and drawn in `OnPaint` using `InterpolationMode.HighQualityBicubic` (with an optional one-time `LockBits` soften pass on load).
- **Videos, `.m3u8` streams, and web players**: Rendered via `Microsoft.Web.WebView2`. HLS streams (`.m3u8`) use `hls.js` in low-latency mode with automatic recovery on network or media errors. Web players (such as YouTube or Viewsurf) use a document-start script to isolate the `<video>` element fullscreen behind a smooth animated loading overlay and send trusted CDP `Input.dispatchMouseEvent` clicks for skip buttons.
- **Interactive cropping (`OffsetX`, `OffsetY`) and GPU softness**: Normalized `[0.0, 1.0]` offsets (`0.5` centered by default) drive pixel offsets for GDI+ images and CSS `object-position` / `filter: blur(...) contrast(...)` (formatted with `CultureInfo.InvariantCulture`) for HTML5/HLS video elements.

### 4. Persistence, Profiles, and Single-Instance IPC

All profiles and per-monitor settings are serialized as JSON to `%LOCALAPPDATA%\EasyWallpaper\config.json`. Enabling startup writes `"<path>\EasyWallpaper.exe" --minimized` to `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`, and `.ewp` files are registered under `HKCU\Software\Classes\.ewp`. Single-instance coordination uses a named `Mutex` and `NamedPipeServerStream` (`EasyWallpaper_IPC_Pipe`) to focus the running instance or import opened `.ewp` files.

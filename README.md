<div align="center">

# Novatune

[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4?&logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![WinUI 3](https://img.shields.io/badge/WinUI-3%20%2F%20WindowsAppSDK-0078D7&logo=windows&logoColor=white)](https://learn.microsoft.com/en-us/windows/apps/winui/winui3/)
[![License: MIT](https://img.shields.io/badge/License-MIT-green.svg)](LICENSE)
[![Author](https://img.shields.io/badge/Author-tribeti-orange.svg?slogo=github)](https://github.com/tribeti)

<br/>

[![Novatune Screenshot](https://i.postimg.cc/jdMs32c7/Screenshot-2026-08-20-102355.png)](https://postimg.cc/sBHnS6mv)

</div>

---

**Novatune** is a lightweight, feature-rich audio and multimedia player designed specifically for Windows 10 and 11. Powered by **WinUI 3** and **.NET 10**, it offers a native, responsive Fluent Design experience with Mica material backdrops, seamless local playback, online YouTube streaming, global online radio, and live IPTV broadcasting.

---

## ✨ Features

- **Local Media Playback**: Play your audio files (`.mp3`, `.flac`) with automatic metadata and album art extraction, and manage a playback queue.
- **YouTube Streaming & Playlists**: Search songs and videos with instant suggestions, listen in the background, and import YouTube playlists that are saved locally and kept in sync.
- **Online Radio Stations**: Tune into thousands of live radio stations from all around the world.
- **IPTV & Live TV**: Watch live television channels with smooth adaptive streaming.
- **Library — Favorites & History**: Save favorite tracks and look back at your listening history, across local files, YouTube, radio and TV.
- **Real-time Visualizer**: A spectrum and waveform display that reacts to your music, with beat detection.
- **Discord Presence**: Let Discord show what you're listening to (can be turned off in Settings).
- **Two Languages**: English and Vietnamese, switchable in Settings.
- **Modern Windows 11 UI**: Fluent design with Mica backdrop, dark/light theme, customizable accent colors, and responsive layouts.
- **System Tray**: Optionally minimize to tray when you close the window, with a quick tray menu (`Open` / `Quit`).
---

## Tech stack

- **Framework**: [.NET 10](https://dotnet.microsoft.com/) & [Windows App SDK](https://github.com/microsoft/WindowsAppSDK) (WinUI 3)
- **Architecture**: MVVM with [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) & [Microsoft.Extensions.DependencyInjection](https://github.com/dotnet/runtime)
- **UI & Windowing**: [WinUIEx](https://github.com/dotMorten/WinUIEx), [CommunityToolkit.WinUI](https://github.com/CommunityToolkit/WindowsCommunityToolkit)
- **Media & Streaming**:
  - [YoutubeExplode](https://github.com/Tyrrrz/YoutubeExplode) – YouTube metadata extraction, playlist retrieval & audio stream extraction
  - [Radio Browser API](https://www.radio-browser.info/) – Worldwide live radio directory with mirror pooling
  - IPTV Stream Resolver – Live TV channel streaming & playback
- **Audio & Visualization**:
  - [NAudio](https://github.com/naudio/NAudio) – Audio capture & DSP (FFT spectrum analysis)
  - [Win2D](https://github.com/microsoft/Win2D) – GPU-accelerated visualizer rendering
- **Data & Integration**:
  - [Microsoft.Data.Sqlite](https://github.com/dotnet/Sqlite) – Local library (favorites & history) storage
  - [DiscordRPC](https://github.com/Lachee/discord-rpc-csharp) – Discord Rich Presence integration
---

## Getting Started

### Prerequisites

- **OS**: Windows 10 version 2004 (Build 19041) or higher / Windows 11 (recommended)
- **SDK**: [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (net10.0-windows10.0.26100.0)
- **IDE**: [Visual Studio 2026](https://visualstudio.microsoft.com/)  with:
  - *WinUI Application Development* workload
  - *Desktop development with C++* workload

### Clone & Run

1. **Clone the repository**:
   ```bash
   git clone https://github.com/tribeti/Novatune.git
   cd Novatune
   ```

2. **Open in Visual Studio**:
   - Open `Novatune.slnx` or `Novatune.App/Novatune.App.csproj`.

3. **Restore NuGet Packages & Build**:
   ```bash
   dotnet restore
   dotnet build -p:Platform=x64
   ```

4. **Run**:
   - Press <kbd>F5</kbd> in Visual Studio or run `Novatune.App`.

5. **Publish your own** (Optional):
   ```bash
   dotnet publish Novatune.App\Novatune.App.csproj -c Release -r win-x64 -p:Platform=x64 -o ./publish
   ```
---

## Third-Party Open Source Credits
Special thanks to the authors and maintainers of the following open-source projects:

| Library | Author / Organization | License | Description |
| :--- | :--- | :--- | :--- |
| [CommunityToolkit.Mvvm](https://github.com/CommunityToolkit/dotnet) | Microsoft & CommunityToolkit | MIT | MVVM architecture, observable properties & commands |
| [CommunityToolkit.WinUI](https://github.com/CommunityToolkit/WindowsCommunityToolkit) | Microsoft & CommunityToolkit | MIT | UI controls & visual tree extensions |
| [WinUIEx](https://github.com/dotMorten/WinUIEx) | Morten Nielsen | MIT | Windowing, window management & system tray extensions |
| [YoutubeExplode](https://github.com/Tyrrrz/YoutubeExplode) | Alexey Golub (Tyrrrz) | MIT | YouTube stream & metadata extraction |
| [NAudio](https://github.com/naudio/NAudio) | Mark Heath & contributors | MIT | Audio capture, playback & DSP |
| [Win2D](https://github.com/microsoft/Win2D) | Microsoft | MIT | GPU-accelerated 2D graphics rendering |
| [Microsoft.Data.Sqlite](https://github.com/dotnet/Sqlite) | Microsoft | MIT | Lightweight local SQLite database |
| [DiscordRPC](https://github.com/Lachee/discord-rpc-csharp) | Lachee & contributors | MIT | Discord Rich Presence client |
| [Microsoft.WindowsAppSDK](https://github.com/microsoft/WindowsAppSDK) | Microsoft | MIT | Windows App SDK / WinUI 3 UI components |

> For a full list of third-party libraries and dependencies, see [THIRD_PARTY_CREDITS.md](THIRD_PARTY_CREDITS.md).

---

## License

This project is licensed under the **MIT License** - see the [LICENSE](LICENSE) file for details.

Copyright © 2025 **[tribeti](https://github.com/tribeti)**. All rights reserved.

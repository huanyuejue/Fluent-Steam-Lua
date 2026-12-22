<div align="center">
  <img src="https://raw.githubusercontent.com/huanyuejue/Fluent-Steam-Lua/main/Assets/app.png" width="160" alt="Fluent Steam Lua Manager icon">

  <h1>Fluent Steam Lua Manager</h1>

  <p><strong>A modern, lightweight Steam Lua library manager built with WPF + Fluent Design. Currently supports OpenSteamTool only.</strong></p>

  <p>
    <img src="https://img.shields.io/badge/.NET-8.0-512bd4?logo=dotnet&logoColor=white" alt=".NET 8">
    <img src="https://img.shields.io/badge/WPF-Fluent%20Design-512bd4" alt="WPF + Fluent Design">
    <img src="https://img.shields.io/badge/Windows-10%201809%2B%20%7C%2011-0078d6?logo=windows&logoColor=white" alt="Windows 10 1809+ / Windows 11">
    <a href="LICENSE"><img src="https://img.shields.io/badge/License-zlib-2ea44f" alt="zlib License"></a>
    <a href="https://deepwiki.com/huanyuejue/Fluent-Steam-Lua"><img src="https://deepwiki.com/badge.svg" alt="Ask DeepWiki"></a>
  </p>

  <p>
    <a href="https://t.me/FluentSL"><img src="https://img.shields.io/badge/Telegram-Chat-26A5E4?logo=telegram&logoColor=white" alt="FSL Telegram group"></a>
  </p>
  <p>
    <a href="README.md">
      <img src="https://flagcdn.com/w40/cn.png" width="22" alt="China flag">
      简体中文
    </a>
    &nbsp;|&nbsp;
    <a href="README.zh-Hant.md">
      <img src="https://flagcdn.com/w40/tw.png" width="22" alt="Taiwan flag">
      繁體中文
    </a>
    &nbsp;|&nbsp;
    <a href="README.en.md">
      <img src="https://flagcdn.com/w40/us.png" width="22" alt="United States flag">
      <b>English</b>
    </a>
  </p>
</div>

## Preview

<table>
  <tr>
    <td align="center">
      <img src="https://raw.githubusercontent.com/huanyuejue/Fluent-Steam-Lua/assets/screenshots/home.gif" width="400" />
    </td>
    <td align="center">
      <img src="https://raw.githubusercontent.com/huanyuejue/Fluent-Steam-Lua/assets/screenshots/ruku.gif" width="400" />
    </td>
  </tr>
  <tr>
    <td align="center">
      <img src="https://raw.githubusercontent.com/huanyuejue/Fluent-Steam-Lua/assets/screenshots/setting.gif" width="400" />
    </td>
    <td align="center">
      <img src="https://raw.githubusercontent.com/huanyuejue/Fluent-Steam-Lua/assets/screenshots/dlc.gif" width="400" />
    </td>
  </tr>
</table>

## Features

#### Library Management
- Auto-reads imported games and shows cover art and localized names (three switchable layouts)
- Search and preview, then import new games (by AppID or game name)
- Batch import from Steam links: paste multiple links, or drag them onto the library page
- One-click import from the Steam store page (enable it in Settings)
- Check DLC import status for the current game's manifest, with one-click DLC completion
- Extract Lua manifests, achievement Bin files and Manifest files from games you own on a retail Steam account
- Quickly disable or enable a game's Lua manifest without deleting it
- Pin a game's manifest to the latest or currently installed version
- Manifest monitoring auto-fetches manifests to work around download failures caused by network issues
- One-click search and download for 480 and OnlineFix multiplayer patches
- Share local keys to the community key library (SteamQD.CLI)

#### Authorization
- Extract or import Denuvo authorization tickets (appticket / eticket); valid for about 30 minutes
- Clear leftover authorization data for a given AppID, and jump straight to its registry key

#### Trainers
- Search, download and manage game trainers (FLiNG)
- Bind a trainer to a game process so it launches automatically with the game
- After binding, optionally auto-activate specific trainer features when the trainer starts

#### Family Sharing
- Family Sharing co-play: borrowed family-library games run under your own license, so two machines can play the same shared game at once
- Enabled games do not report their running state to Steam, so they do not take up a family sharing slot

#### Kernel
- A personally maintained fork of OpenSteamTool
- Quick install / update / uninstall / disable / enable of the OpenSteamTool kernel
- Fetch opensteamtool.toml with one click
- Purify the environment: restore Steam to its initial clean state (games and saves are kept)
- Customizable scan location for Lua manifest files
- Broadcast real play status to friends for Lua-imported games
- Hot-switch the upstream manifest source used by the kernel

#### Steam
- Quick launch and restart Steam
- Quick switch between Steam accounts with saved local credentials
- Manage achievement data for owned games with cloud backup (unlock / re-lock)

#### Cloud Save Redirection
- Built on [CloudRedirect](https://github.com/huanyuejue/CloudRedirect)
- Redirects Steam cloud saves of Lua-imported games to a storage location of your choice, fixing cloud save errors
- Seven storage backends: local folder, Steam 760 Cloud, Google Drive, OneDrive, Cloudflare R2, S3-compatible storage and WebDAV, switchable at any time in the UI
- Steam 760 Cloud writes saves into the signed-in Steam account's AppID 760 cloud storage under `fsl/<AppID>/`, with no third-party account; requires CloudRedirect 2.7.0+ with Steam running and signed in, the space is shared with Steam screenshots (20 GB quota), and the page shows 760 usage/limit plus per-game file details
- Toggling and storage location changes take effect after a Steam restart; achievements and playtime still sync to cloud
- The target directory supports custom paths and one-click reset to default; switching locations migrates existing saves
- Lists and manages redirected games, with one-click open path and clear saves (restores the game to its original state)
- Deleting saves backs up and verifies the full data first; it only proceeds after verification, and backups can be copied back manually

#### Steam-Free Launch
- One-click SteamStub removal and Goldberg emulator deployment, letting games run without Steam while achievements still pop
- Supports restoring the crack; the emulator can be downloaded/updated (download source follows the mirror preference in settings, auto-switching between direct and mirror)
- Built-in AppID lookup: search candidates by game folder name and fill in
- Optional Steam Web API Key: fills in achievement and inventory info when provided, skipped otherwise, does not affect cracking
- Note: works only for SteamStub games; Denuvo-protected games are not supported

#### Other
- Automatic file change monitoring and cache refresh
- Modern Fluent Design interface, built with WPF
- Theme support: follow system / dark / light
- Backdrop support: Acrylic / Mica / none
- Multi-language UI (Simplified Chinese / Traditional Chinese / English), follows the system language by default, switchable in settings with immediate effect and no restart
- Automatic app and kernel update checks (can be disabled separately)
- Picks the download mirror by IP region at startup (gh-proxy.com in mainland China, direct elsewhere)
- Optionally disable Steam auto-updates (writes `steam.cfg` into the Steam folder)
- Built-in issue feedback channel

## Requirements

- Windows 10 1809+ / Windows 11
- [.NET 8 Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) (not bundled with the release packages; install it separately)

## Building

Prerequisites: [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0). The build automatically fetches the CloudRedirect native DLL (following the latest release of the maintained repo by default, requires network, with SHA256 verification). To reproduce an older build, pin the version: `dotnet build -p:CloudRedirectVersion=v2.6.5`.

Publish as a single-file executable:

```cmd
dotnet publish SteamLuaManager.csproj -c Release -r win-x64 --self-contained false -p:DebugType=none -p:AppExeName="Fluent Steam Lua" -p:PublishSingleFile=true -o publish/single
```

Publish as loose files:

```cmd
dotnet publish SteamLuaManager.csproj -c Release -r win-x64 --self-contained false -p:DebugType=none -o publish/loose
```

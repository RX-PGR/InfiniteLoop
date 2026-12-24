# InfiniteLoop (RX-PGR)

<img width="1500" height="500" alt="image" src="https://github.com/user-attachments/assets/4f627927-7078-49cb-9ce9-6edf1dc49008" />

Play **Punishing: Gray Raven** on your own PC or Android device, against a private server. This repository (`RX-PGR/InfiniteLoop`) merges upstream [reiserFSs/InfiniteLoop](https://github.com/reiserFSs/InfiniteLoop) with local-first enhancements (built-in SQLite backend with zero external DB setup, `/gm` Web GM console, multi-language GM commands, CN region filtering, and Android KuroSDK compatibility).

For Android clients, pair with the dedicated PGR proxy module: **[RX-PGR/InfiniteLoop-Proxy](https://github.com/RX-PGR/InfiniteLoop-Proxy)**.

> **InfiniteLoop is free.** This is a fan project, not an official service. Everything runs locally or on your own private server.

---

## 中文部署与使用指南

### 1. 仓库合并与新增特性

- **开箱即用 SQLite 后端**：默认使用内嵌 SQLite 数据库（`ASCNET_DB_BACKEND=sqlite`，默认路径 `Resources/Data/asc_net.db`），无需安装配置 MongoDB；如需切回 MongoDB，可设置环境变量 `ASCNET_DB_BACKEND=mongo`。
- **内置 Web GM 后台（`/gm`）**：启动服务端后在浏览器或游戏内悬浮窗访问 `http://<服务器IP>:8080/gm`，可直接给指定 UID 执行 GM 指令、切换指令语言、发放角色/装备/道具等。
- **内置数据库管理台（`/dbtool/`）**：本地访问 `http://127.0.0.1:8080/dbtool/`（启动日志会打印一次性令牌文件位置），支持查看、编辑、导入导出玩家存档。
- **GM 指令多语言与扩展指令**：
  - `/lang <en|zh-CN|zh-TW|ja|ko>`：切换服务端 GM 指令返回语言。
  - `/level <等级|max>` 与 `/level honor <1-1000|max>`：设置指挥官等级与荣誉等级。
- **国服（CN）客户端表过滤与 Android KuroSDK 兼容**：内置 `Resources/regions/cn/excluded_ids.json` 过滤非国服资源 ID，支持全区服 Android 客户端登录与上游配置回写。

### 2. 快速部署服务端

#### 环境要求
- **.NET 8 SDK**（Windows / Linux / macOS / Termux ARM64 均可）
- 可选：仅当显式设置 `ASCNET_DB_BACKEND=mongo` 时需要本地或远程 MongoDB（`127.0.0.1:27017`）

#### 从源码构建与启动

```bash
git clone https://github.com/RX-PGR/InfiniteLoop.git
cd InfiniteLoop

# 1. 构建服务端
dotnet build AscNet/AscNet.csproj

# 2. 启动服务端（默认使用 SQLite，监听 HTTP 8080 与游戏 TCP 2335）
dotnet run --project AscNet/AscNet.csproj -- --urls http://0.0.0.0:8080
```

#### 常用环境变量

| 变量名 | 默认值 | 说明 |
| --- | --- | --- |
| `ASCNET_DB_BACKEND` | `sqlite` | 数据库后端：`sqlite`（免依赖）或 `mongo` |
| `ASCNET_SQLITE_PATH` | `Resources/Data/asc_net.db` | 自定义 SQLite 数据库文件路径 |
| `ASCNET_GM_WEB_PASSWORD` | 空（仅本机免密） | 设置后，局域网/公网访问 `/gm` 需验证该密码 |
| `ASCNET_ANDROID_LOCAL_MODE` | 未启用 | 设为 `1` 时启用 Android 本地单机辅助模式 |

> **防火墙与配置提示**：若供手机或局域网设备连接，请放行服务端 **HTTP 端口（默认 `8080`）** 与 **TCP 游戏端口（默认 `2335`）**，并在 `Resources/Configs/config.json` 中确保 `GameServer.Host` 为客户端可访问的服务器 IP（而非 `127.0.0.1`）。

### 3. 客户端连接与使用

#### 方式 A：Android 客户端（推荐搭配 InfiniteLoop Proxy）
1. 从 **[RX-PGR/InfiniteLoop-Proxy Releases](https://github.com/RX-PGR/InfiniteLoop-Proxy/releases)** 下载 `InfiniteLoopProxy-1.0.0.apk`。
2. 通过 **LSPosed（Root）** 激活模块并勾选《战双帕弥什》，或通过 **LSPatch（免 Root）** 将模块嵌入战双 APK。
3. 打开 **InfiniteLoop Proxy → 游戏 → 战双帕弥什**，开启代理并填写：
   - **代理地址**：`http://<服务器IP>:8080`（手机本机运行服务端填 `http://127.0.0.1:8080`）
   - **GM 地址（选填）**：`http://<服务器IP>:8080/gm`
4. 保存配置后启动游戏；首次登录输入任意账号/密码即可自动注册，后续使用同一账号密码即可恢复存档。

#### 方式 B：PC / Steam / 代理桥接
- **Windows 启动器**：可使用上游 `AscNet.Launcher` 流程，或运行 `python3 run_steam.py` / `proxy.py` 将本地客户端流量转发到服务端 `8080` 端口。
- **游戏内 GM 指令**：在游戏世界聊天框输入 `/help` 查看可用指令，或使用 `/gm` 网页控制台直接下发。

---

## What you need (English Guide)

- A Windows 10/11 PC (64-bit). macOS and Linux work through CrossOver or Wine.
- About 72 GB of free space if the launcher downloads the game for you.
- An internet connection for the first setup and the game download.

Game version **7.0.0** is supported, in these editions: English (Global), 繁體中文 (Taiwan), 한국어 (Korea), 日本語 (Japan) and 简体中文 (China).

## Getting started

1. Download `AscNetLauncher.zip` from the [latest release](https://github.com/reiserFSs/InfiniteLoop/releases/latest) and extract it to its own folder.
2. Run `AscNetLauncher.exe`.
3. Press **SELECT GAME** and choose a language and an install folder:
   - An empty folder: press **DOWNLOAD** to install the game.
   - A folder that already has the game (official launcher or Steam): press **ADOPT** to use it, or **UPDATE** if it's an older version.
4. Press **SETUP**. The first setup downloads the tools it needs and builds your local server, so it takes a while.
5. Press **PLAY**.
6. In the game's login screen, enter any email and password. The account is created the first time you use it; use the same details next time to get the same save.

After the first time, just open the launcher and press **PLAY**.

# Infinite Loop for Android

Runs the Infinite Loop server on your phone and points the game at it. Needs an ARM64 Android phone with the Punishing: Gray Raven client installed. Root is not required.

The server runs inside [Termux](https://f-droid.org/packages/com.termux/). Client mods also need [Shizuku](https://shizuku.rikka.app/download/). The app installs both for you; the server's own dependencies (.NET, MongoDB, Python) are installed inside Termux by the **Install server** step.

## Install with the app

Install `Infinite-Loop.apk` and open it. The big button at the top always shows the one thing to do next:

1. **Install Termux** downloads Termux and opens the Android installer. The first time, Android asks you to allow installs from Infinite Loop. Tap Install and come back.
2. **Allow Termux control** asks for the permission that lets this app run commands in Termux.
3. **Copy command and open Termux** copies one short line and opens Termux. Wait for the `$` prompt, long-press, Paste, press Enter, and tap Allow if Android asks for storage access. Termux refuses commands from other apps until this is done, and an app cannot do it for you.
4. **I pasted it — continue** (later **Install server**) downloads the server from this app's release, checks it and installs it. This takes a few minutes.
5. **PLAY** starts the server and the relay and opens the game. The relay redirects the game's traffic through Android's VPN service, so Android asks you once to allow a VPN connection. Tap it again while it is working to cancel.

The region is chosen from the game build installed on the phone. The list below the big button changes it.

## Install by hand

Use this when the app cannot reach Termux. Everything runs in Termux; no app is needed for the server itself.

1. In Termux, allow storage access and install the tools:

   ```sh
   termux-setup-storage
   pkg install -y curl unzip
   ```

2. Download the release archive and its checksums. Replace `1.0.0` with the version you want:

   ```sh
   cd ~
   base=https://github.com/reiserFSs/InfiniteLoop/releases/download/android-v1.0.0
   curl -fLO "$base/Infinite-Loop-Android.zip"
   curl -fLO "$base/SHA256SUMS"
   ```

3. Check the archive. The command must print `Infinite-Loop-Android.zip: OK`:

   ```sh
   grep ' Infinite-Loop-Android.zip$' SHA256SUMS | tr -d '\r' | sha256sum -c -
   ```

4. Unpack it and install the server. This takes a few minutes and needs internet access:

   ```sh
   unzip -q Infinite-Loop-Android.zip -d infinite-loop-android
   bash infinite-loop-android/setup.sh install infinite-loop-android/server-arm64.tar.gz
   ```

5. Start and stop the server, or check which parts are running:

   ```sh
   bash ~/.local/share/infinite-loop/setup.sh start
   bash ~/.local/share/infinite-loop/setup.sh stop
   bash ~/.local/share/infinite-loop/setup.sh status
   ```

   `start` keeps running in that Termux session. Leave it open, or run it from a second session. `status` prints `127.0.0.1:<port> online` for MongoDB (27017), AscNet (8080 and 2335) and the relay (18084).

Running step 4 again updates the server. It keeps the database and your own mods. The APK is installed separately like any other app; the app and the server should be the same version.

## Client mods

Stop the game, keep the server and the relay running, switch **GM Menu** and/or **Lua Mods** on or off, and tap **Apply Mods**. Turning both off restores the original game files. Restart the game afterwards.

Mods need Shizuku to be installed and running. The app shows **Install Shizuku** when it is missing. The server also sends the game its debug setting every time it starts; without it the game ignores the mods.

By hand, with the server and the relay running (use the package name of your region's client):

```sh
bash ~/.local/share/infinite-loop/setup.sh mod-apply <package> <gm:0|1> <lua:0|1>
```

## Updates

**App.** The app checks GitHub Releases each time it is opened. When a newer version exists, a banner appears and **Download and install** fetches the APK, verifies its SHA-256 and opens the Android installer. A release counts when its tag is `android-v<versionName>` (for example `android-v1.0.0`), it is not a draft or pre-release, and it has `Infinite-Loop.apk` and `SHA256SUMS` attached. `versionName` must increase. The APK must be signed with the same key as the installed app, otherwise Android refuses it and you must uninstall first. The repository to read is `updateRepository` in `Android/launcher/gradle.properties` (override with `-PupdateRepository=owner/name`).

**Server.** After the app is updated, **Update server** appears when the installed server is older than the app. It downloads `Infinite-Loop-Android.zip` from the release `android-v<app version>`, checks it against that release's `SHA256SUMS`, and runs `setup.sh install` from it, the same as the manual steps above. The database and custom mods are kept, and the server restarts. Termux needs internet access, and the release must have both files attached.

## Logs

**Export Logs** saves one text file with the app's recent events and these logs, when they exist:

- the server log (`start-cradle.log`), kept after a normal stop too
- the relay log (`relay.log`) and the MongoDB log (`mongodb.log`)
- the game's logcat (`client.log`), collected through Shizuku when you tap Export Logs. Export right after the problem, because Android keeps only recent lines.

The first time, the app asks you to pick `Download/InfiniteLoop`, where the server writes its logs. By hand, find the same files in that folder, or run `bash ~/.local/share/infinite-loop/setup.sh client-log <package>` to write `client.log`.

## Tips

- **Chat commands:** type `/help` in the in-game chat for commands that give currency, items, characters, levels and stage clears.
- **GM menu and client mods:** in the launcher, open **SETTINGS → CLIENT MODS**, switch on **Client mods (game debug mode)**, and enable the mods you want. Restart the game afterwards. The included GM menu opens with **Ctrl+Shift+D**. More in [Mods](Mods/README.md).
- **Repairing the game:** **SETTINGS → Game client…** has **VERIFY & REPAIR**, which re-checks every game file and re-downloads anything damaged. For the Global (EN) client it also restores the in-game patch files (`PGR_Data/StreamingAssets/document`: the newest audio, video and script patch) from Kuro's patch servers, so the game doesn't need to download them itself. That is about 3.7 GB the first time.

## What works

Most of the game is playable: story, characters and gear, gacha, shops, tasks, events, guilds, dorms, friends and the regular PvE modes.

Some things are missing or limited:

- **Multiplayer and co-op rooms** don't work yet.
- **Some older or minor events** have no server support.
- **A few rewards, shops and banners stay closed** because the game files don't contain the data needed to run them; [Docs/closed.md](Docs/closed.md) lists each one.
- **Event calendars:** the game files don't include the official event calendar, so some events are simply always open.

## Having a problem?

For quick questions and help from other players, join the **[InfiniteLoop Discord](https://discord.gg/UVzx3rRkdK)** and post in `#player-support`. Remove passwords and tokens (`ReconnectToken`, `access_token`) from logs before posting them anywhere. Staff never DM you first or ask for payment, and the launcher only comes from this repository's releases.

Confirmed, reproducible bugs for this fork go to [GitHub Issues](https://github.com/RX-PGR/InfiniteLoop/issues).

When you report a bug, include what you did, what happened, your game language, and these log files (`%LOCALAPPDATA%` is `C:\Users\<you>\AppData\Local`):

| Log | Where |
| --- | --- |
| Server | `%LOCALAPPDATA%\AscNetLauncher\local\logs\server.log` (the previous run is `server.previous.log`) |
| Launcher | `launcher.log`, next to `AscNetLauncher.exe` |
| Game patch | `ascnet-patch.log`, next to `PGR.exe` in the game folder |
| Game | the newest file in `%USERPROFILE%\AppData\LocalLow\kurogame\PGR\log\` |

If the game doesn't reach the login screen, the [player diagnostics guide](AscNet.Launcher/docs/player-diagnostics.md) explains what the patch log lines mean.

## For developers

Building the server, running it without the launcher, the protocol and feature notes, and the test suite are in the [developer guide](Docs/development.md). Repository rules for contributors and agents are in [AGENTS.md](AGENTS.md).

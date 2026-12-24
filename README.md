<div align="center">

<img width="1500" height="500" alt="InfiniteLoop Banner" src="https://github.com/user-attachments/assets/4f627927-7078-49cb-9ce9-6edf1dc49008" />

# InfiniteLoop (RX-PGR)

**《战双帕弥什》（Punishing: Gray Raven）私人服务端 — 基于 .NET 8 的全区服 SDK 与游戏网关实现**

[![Runtime](https://img.shields.io/badge/.NET-8.0-512BD4?style=flat-square)](https://dotnet.microsoft.com/download/dotnet/8.0)
[![Database](https://img.shields.io/badge/Database-SQLite%20%7C%20MongoDB-003B57?style=flat-square)](#数据库配置)
[![Client](https://img.shields.io/badge/PGR-7.0.0%20%7C%20CN%20%2F%20EN%20%2F%20JP%20%2F%20TW%20%2F%20KR-E11D48?style=flat-square)](#支持区服与功能范围)
[![Android Proxy](https://img.shields.io/badge/Android%20Proxy-InfiniteLoop--Proxy-16A34A?style=flat-square)](https://github.com/RX-PGR/InfiniteLoop-Proxy)

</div>

`RX-PGR/InfiniteLoop` 在合并上游 [reiserFSs/InfiniteLoop](https://github.com/reiserFSs/InfiniteLoop) 的基础上，整合了零依赖内嵌 SQLite 后端、网页 GM 后台（`/gm`）、多语言指令系统、国服资源过滤及全区服 Android KuroSDK 兼容能力。

- **配套 Android 代理模块**：[RX-PGR/InfiniteLoop-Proxy](https://github.com/RX-PGR/InfiniteLoop-Proxy)（独立战双专用 Xposed / LSPatch 模块，包名 `io.rxpgr.proxy`）
- **问题反馈**：[GitHub Issues](https://github.com/RX-PGR/InfiniteLoop/issues)

> **免责声明**：InfiniteLoop 为开源爱好者研究与本地私服学习项目，非官方服务；请勿用于商业用途或传播未经脱敏的凭证与抓包数据。

---

## 目录

- [核心特性](#核心特性)
- [服务端目录结构（全部可跳转）](#服务端目录结构全部可跳转)
- [快速部署服务端](#快速部署服务端)
  - [1. 环境准备](#1-环境准备)
  - [2. 构建与运行](#2-构建与运行)
  - [3. 跨设备 / 局域网 / 公网部署必查项](#3-跨设备--局域网--公网部署必查项)
- [配置文件与环境变量](#配置文件与环境变量)
  - [配置文件](#配置文件)
  - [常用环境变量](#常用环境变量)
- [客户端连接教程](#客户端连接教程)
  - [方式 A：Android 客户端（推荐搭配 InfiniteLoop Proxy）](#方式-aandroid-客户端推荐搭配-infiniteloop-proxy)
  - [方式 B：PC / Steam / 本地代理桥接](#方式-bpc--steam--本地代理桥接)
- [Web 工具与 GM 指令](#web-工具与-gm-指令)
- [支持区服与功能范围](#支持区服与功能范围)
- [开发构建与测试](#开发构建与测试)
- [文档索引](#文档索引)

---

## 核心特性

- **开箱即用 SQLite 后端**：默认采用内嵌 SQLite（`ASCNET_DB_BACKEND=sqlite`，数据文件默认位于 `Resources/Data/asc_net.db`，目录见 [Resources/Data](https://github.com/RX-PGR/InfiniteLoop/tree/master/Resources/Data)），无需预先安装或配置 MongoDB；也完整保留了 `ASCNET_DB_BACKEND=mongo` 切换支持。
- **内置 Web GM 控制台（`/gm`）**：提供浏览器友好的可视化 GM 管理页（源码见 [GmWebController.cs](https://github.com/RX-PGR/InfiniteLoop/blob/master/AscNet.SDKServer/Controllers/GmWebController.cs) 与 [gm.html](https://github.com/RX-PGR/InfiniteLoop/blob/master/AscNet.SDKServer/Web/gm.html)），支持按 UID 下发指令、切换指令语言，并可在代理模块悬浮窗内直接打开。
- **内置数据库管理台（`/dbtool/`）**：仅允许本机回环访问，配合一次性口令文件查看、备份、导入和导出玩家存档，详见 [Docs/dbtool.md](https://github.com/RX-PGR/InfiniteLoop/blob/master/Docs/dbtool.md)。
- **多语言与扩展 GM 指令**：支持 `/lang <en|zh-CN|zh-TW|ja|ko>` 切换指令反馈语言，支持 `/level honor <1-1000|max>` 等扩展指令（见 [AscNet.GameServer/Commands](https://github.com/RX-PGR/InfiniteLoop/tree/master/AscNet.GameServer/Commands)）。
- **全区服接入与国服资源过滤**：支持 CN / EN / JP / TW / KR 客户端登录网关；内置 [excluded_ids.json](https://github.com/RX-PGR/InfiniteLoop/blob/master/Resources/regions/cn/excluded_ids.json) 过滤非国服表条目，并兼容 Android 端 KuroSDK 登录流（详见 [Docs/cn-sdk-support.md](https://github.com/RX-PGR/InfiniteLoop/blob/master/Docs/cn-sdk-support.md)）。
- **公网托管安全策略与限流**：支持 `ASCNET_PUBLIC_MODE`、`ASCNET_ADMIN_API_KEY`、`ASCNET_GM_WEB_PASSWORD` 及连接数/发包频率限制，兼顾本机单机与多人私服部署（见 [PublicHostingPolicy.cs](https://github.com/RX-PGR/InfiniteLoop/blob/master/AscNet.Common/Util/PublicHostingPolicy.cs)）。

---

## 服务端目录结构（全部可跳转）

| 目录 / 模块 | 关键路径 | 说明 |
| --- | --- | --- |
| [AscNet](https://github.com/RX-PGR/InfiniteLoop/tree/master/AscNet) | [AscNet.csproj](https://github.com/RX-PGR/InfiniteLoop/blob/master/AscNet/AscNet.csproj) · [Program.cs](https://github.com/RX-PGR/InfiniteLoop/blob/master/AscNet/Program.cs) | 服务端主入口，串联公共库、SDK HTTP 服务与游戏 TCP 服务 |
| [AscNet.SDKServer](https://github.com/RX-PGR/InfiniteLoop/tree/master/AscNet.SDKServer) | [Controllers](https://github.com/RX-PGR/InfiniteLoop/tree/master/AscNet.SDKServer/Controllers) · [SDKServer.cs](https://github.com/RX-PGR/InfiniteLoop/blob/master/AscNet.SDKServer/SDKServer.cs) | ASP.NET Core HTTP 服务：账号认证、KuroSDK、`config.tab`、`/gm` 与 `/dbtool/` |
| [AscNet.GameServer](https://github.com/RX-PGR/InfiniteLoop/tree/master/AscNet.GameServer) | [Handlers](https://github.com/RX-PGR/InfiniteLoop/tree/master/AscNet.GameServer/Handlers) · [Commands](https://github.com/RX-PGR/InfiniteLoop/tree/master/AscNet.GameServer/Commands) | 游戏协议处理、TCP 会话（默认 `2335`）、玩法模块与聊天 GM 指令 |
| [AscNet.Common](https://github.com/RX-PGR/InfiniteLoop/tree/master/AscNet.Common) | [Database](https://github.com/RX-PGR/InfiniteLoop/tree/master/AscNet.Common/Database) · [Config.cs](https://github.com/RX-PGR/InfiniteLoop/blob/master/AscNet.Common/Config.cs) | SQLite / MongoDB 数据层、配置加载、账号玩家模型与公网限流策略 |
| [AscNet.Table](https://github.com/RX-PGR/InfiniteLoop/tree/master/AscNet.Table) | [AscNet.Table](https://github.com/RX-PGR/InfiniteLoop/tree/master/AscNet.Table) | 游戏静态配置表模型与读取器（支持多区服表过滤） |
| [AscNet.Logging](https://github.com/RX-PGR/InfiniteLoop/tree/master/AscNet.Logging) | [Logger.cs](https://github.com/RX-PGR/InfiniteLoop/blob/master/AscNet.Logging/Logger.cs) | 服务端分级彩色日志与线程安全文件写入器 |
| [AscNet.P2P](https://github.com/RX-PGR/InfiniteLoop/tree/master/AscNet.P2P) | [Docs/p2p-federated-multiplayer.md](https://github.com/RX-PGR/InfiniteLoop/blob/master/Docs/p2p-federated-multiplayer.md) | 可选联邦联机（P2P）Sidecar 桥接 |
| [AscNet.DiscordBridge](https://github.com/RX-PGR/InfiniteLoop/tree/master/AscNet.DiscordBridge) | [AscNet.DiscordBridge/README.md](https://github.com/RX-PGR/InfiniteLoop/blob/master/AscNet.DiscordBridge/README.md) | 可选 Discord 频道聊天、公会、头像与表情同步桥接 |
| [AscNet.Launcher](https://github.com/RX-PGR/InfiniteLoop/tree/master/AscNet.Launcher) | [player-diagnostics.md](https://github.com/RX-PGR/InfiniteLoop/blob/master/AscNet.Launcher/docs/player-diagnostics.md) | 上游 PC 启动器源码与诊断指南 |
| [AscNet.Patch](https://github.com/RX-PGR/InfiniteLoop/tree/master/AscNet.Patch) | [VersionShim](https://github.com/RX-PGR/InfiniteLoop/tree/master/AscNet.Patch/VersionShim) · [krsdk](https://github.com/RX-PGR/InfiniteLoop/tree/master/AscNet.Patch/krsdk) | PC 客户端补丁与 KuroSDK 垫片组件源码 |
| [AscNet.PcapParser](https://github.com/RX-PGR/InfiniteLoop/tree/master/AscNet.PcapParser) | [PcapParser.cs](https://github.com/RX-PGR/InfiniteLoop/blob/master/AscNet.PcapParser/PcapParser.cs) | 协议抓包解析与加解密调试工具 |
| [Android](https://github.com/RX-PGR/InfiniteLoop/tree/master/Android) | [Android](https://github.com/RX-PGR/InfiniteLoop/tree/master/Android) | 上游 Android Termux 本地启动器源码 |
| [AscNet.Test](https://github.com/RX-PGR/InfiniteLoop/tree/master/AscNet.Test) | [run-tests.sh](https://github.com/RX-PGR/InfiniteLoop/blob/master/AscNet.Test/run-tests.sh) | 协议兼容、登录、Android 网关、区域表与荣誉等级等自动化测试集 |
| [Resources](https://github.com/RX-PGR/InfiniteLoop/tree/master/Resources) | [Configs](https://github.com/RX-PGR/InfiniteLoop/tree/master/Resources/Configs) · [regions/cn](https://github.com/RX-PGR/InfiniteLoop/tree/master/Resources/regions/cn) | 运行配置 `config.json`、表数据、区域规则、商店/卡池规则与公告模板 |
| [Mods](https://github.com/RX-PGR/InfiniteLoop/tree/master/Mods) | [Mods/README.md](https://github.com/RX-PGR/InfiniteLoop/blob/master/Mods/README.md) | 客户端可选 Mod（`gm-menu`、`ascnet-menu`、`core` 等） |
| [Docs](https://github.com/RX-PGR/InfiniteLoop/tree/master/Docs) | [development.md](https://github.com/RX-PGR/InfiniteLoop/blob/master/Docs/development.md) | 架构、开发手册、物品表、已关闭功能清单与专项说明文档 |
| [Scripts](https://github.com/RX-PGR/InfiniteLoop/tree/master/Scripts) | [Scripts](https://github.com/RX-PGR/InfiniteLoop/tree/master/Scripts) | 导表、区域资源同步、Bundle 校验与抓包分析脚本集合 |

---

## 快速部署服务端

### 1. 环境准备

- **.NET 8 SDK**：支持 Windows x64、Linux x64/ARM64、macOS 以及 Android Termux（ARM64）。
- **数据库**：默认使用内置 **SQLite**，无需额外安装服务；仅当显式设置 `ASCNET_DB_BACKEND=mongo` 时需要 MongoDB（默认 `127.0.0.1:27017`）。

### 2. 构建与运行

```bash
git clone https://github.com/RX-PGR/InfiniteLoop.git
cd InfiniteLoop

# 构建服务端
dotnet build AscNet/AscNet.csproj

# 推荐：指定 HTTP 监听端口 8080 启动（非 root 环境也可直接运行）
dotnet run --project AscNet/AscNet.csproj -- --urls http://0.0.0.0:8080
```

> **端口说明**：
> - **HTTP / SDK 端口**：通过 `--urls http://0.0.0.0:8080` 指定为 `8080`（若不传 `--urls`，`SDKServer` 默认尝试监听 `80` 与 `443`，在 Linux 非 root 下可能因权限不足报错）。
> - **游戏 TCP 网关端口**：默认监听 `0.0.0.0:2335`（可在 [Resources/Configs/config.json](https://github.com/RX-PGR/InfiniteLoop/blob/master/Resources/Configs/config.json) 修改 `GameServer.Port`）。

### 3. 跨设备 / 局域网 / 公网部署必查项

如果客户端（例如手机）与服务端不在同一台机器上运行：

1. 在 [Resources/Configs/config.json](https://github.com/RX-PGR/InfiniteLoop/blob/master/Resources/Configs/config.json) 中添加或修改 `GameServer.Host`，将其设为客户端可访问的服务器 IP 或域名（默认值是 `127.0.0.1`，若不修改，客户端登录 HTTP 后拿到的 TCP 游戏网关仍会指向本机导致进服超时）。
2. 在系统防火墙及云主机安全组中放行 **HTTP 端口（如 `8080/tcp`）** 与 **游戏端口（默认 `2335/tcp`）**。
3. 若前面挂有 Nginx / Caddy HTTPS 反向代理，建议设置 `ASCNET_PUBLIC_HTTP_ORIGIN=https://你的域名` 以确保 KuroSDK 下发正确的外网回调地址。

---

## 配置文件与环境变量

### 配置文件

仓库默认附带的 [Resources/Configs/config.json](https://github.com/RX-PGR/InfiniteLoop/blob/master/Resources/Configs/config.json) 为精简配置；未显式填写的字段由 [Config.cs](https://github.com/RX-PGR/InfiniteLoop/blob/master/AscNet.Common/Config.cs) 自动应用默认值。完整可配置结构参考：

```json
{
  "VerboseLevel": "Debug",
  "SkipCommonGuides": false,
  "GameServer": {
    "RegionName": "AscNet",
    "Host": "127.0.0.1",
    "Port": 2335
  },
  "Database": {
    "Host": "127.0.0.1",
    "Port": 27017,
    "Name": "asc_net",
    "SqlitePath": ""
  },
  "Client": {
    "Debug": false,
    "ShowInspector": false
  },
  "P2P": {
    "Enabled": false
  }
}
```

### 常用环境变量

#### 数据库配置

| 变量名 | 默认值 | 说明 |
| --- | --- | --- |
| `ASCNET_DB_BACKEND` | `sqlite` | 数据库后端：`sqlite`（默认免安装）或 `mongo` |
| `ASCNET_SQLITE_PATH` | `Resources/Data/asc_net.db` | 自定义 SQLite 数据库文件路径 |
| `ASCNET_DB_TOOL_DIR` | 默认备份目录 | 自定义 `/dbtool/` 备份输出目录 |

#### 网络、Android 与公网反代

| 变量名 | 默认值 | 说明 |
| --- | --- | --- |
| `ASCNET_GAME_BIND_ADDRESS` | `0.0.0.0` | 游戏 TCP 网关监听地址 |
| `ASCNET_PUBLIC_HTTP_ORIGIN` | 自动识别请求头 | 显式指定 SDK 对外公开的 HTTP/HTTPS 基址（末尾不带 `/`） |
| `ASCNET_ANDROID_LOCAL_MODE` | 未启用 | 设为 `1` 时启用 Android 同机本地辅助模式（网关自动返回 `127.0.0.1`） |
| `ASCNET_ANDROID_MULTI_ACCOUNT` | 未启用 | 设为 `1` 时在 Android 本地模式下支持多账号 Token 登录 |

#### 安全鉴权与联机

| 变量名 | 默认值 | 说明 |
| --- | --- | --- |
| `ASCNET_GM_WEB_PASSWORD` | 空（仅本机免密） | 设置后，所有非本机访问 `/gm` 均需先通过密码校验 |
| `ASCNET_PUBLIC_MODE` | `0` | 设为 `1` 时启用公网托管限制策略（关闭无密码回退并限制普通玩家执行 GM 指令） |
| `ASCNET_DISABLE_PLAYER_COMMANDS` | `0` | 设为 `1` 时禁止普通玩家使用聊天框 GM 指令 |
| `ASCNET_ADMIN_UIDS` | 空 | 逗号分隔的管理员 UID 列表（在公网/限权模式下允许使用游戏内指令） |
| `ASCNET_ADMIN_API_KEY` | 空 | 管理员 HTTP API 密钥（请求头 `X-AscNet-Admin-Key`） |
| `ASCNET_MAX_CONNECTIONS` | `1000` | 全局最大 TCP 并发连接数 |
| `ASCNET_MAX_CONNECTIONS_PER_IP` | `10` | 单 IP 最大并发连接数 |
| `ASCNET_MAX_PACKETS_PER_SEC` | 默认阈值 | 单会话每秒最大收包限制 |
| `ASCNET_P2P_ENABLED` / `ASCNET_P2P_PORT` | 未启用 | 覆盖 `config.json` 中的 P2P 开关与端口 |

---

## 客户端连接教程

### 方式 A：Android 客户端（推荐搭配 InfiniteLoop Proxy）

适用于国服官服/各渠道服及 EN / JP / TW / KR 全区服 APK：

1. 前往 **[RX-PGR/InfiniteLoop-Proxy Releases](https://github.com/RX-PGR/InfiniteLoop-Proxy/releases)** 下载最新版 `InfiniteLoopProxy-1.0.0.apk`。
2. 激活模块（二选一）：
   - **LSPosed（Root）**：安装模块后在 LSPosed 中启用 `InfiniteLoop Proxy` 并勾选《战双帕弥什》。
   - **LSPatch（免 Root）**：将 `InfiniteLoop Proxy` 嵌入《战双帕弥什》APK 重打包安装。
3. 打开 **InfiniteLoop Proxy → 游戏 → 战双帕弥什**：
   - 打开 **启用代理**；
   - **代理地址** 填写 `http://<服务器IP>:8080`（手机本机运行 Termux 服务端时填 `http://127.0.0.1:8080`）；
   - （可选）**GM 地址** 填写 `http://<服务器IP>:8080/gm`，保存配置。
4. 启动游戏，在登录界面的账号密码框输入任意账号密码即可自动注册，之后使用同一账号密码即可恢复存档。

### 方式 B：PC / Steam / 本地代理桥接

- **Python 代理脚本（Linux / Windows / Steam）**：仓库根目录提供 [run_steam.py](https://github.com/RX-PGR/InfiniteLoop/blob/master/run_steam.py)、[proxy.py](https://github.com/RX-PGR/InfiniteLoop/blob/master/proxy.py) 与 [launch-pgr-ascnet.sh](https://github.com/RX-PGR/InfiniteLoop/blob/master/launch-pgr-ascnet.sh)，可将本地 PC 客户端的登录与分流请求转发至服务端 HTTP 端口。
- **Windows 启动器**：仓库包含 [AscNet.Launcher](https://github.com/RX-PGR/InfiniteLoop/tree/master/AscNet.Launcher) 源码；若独立运行服务端，请确保其转发目标端口与服务端 `--urls` 一致。
- **客户端调试与 Mod**：在 [config.json](https://github.com/RX-PGR/InfiniteLoop/blob/master/Resources/Configs/config.json) 中将 `Client.Debug` 设为 `true` 可配合 [Mods](https://github.com/RX-PGR/InfiniteLoop/blob/master/Mods/README.md) 使用 `gm-menu`（快捷键 `Ctrl+Shift+D`）及外部 Lua/表加载器；PC 端异常日志排查可参考 [player-diagnostics.md](https://github.com/RX-PGR/InfiniteLoop/blob/master/AscNet.Launcher/docs/player-diagnostics.md)。

---

## Web 工具与 GM 指令

### 1. Web 管理工具

- **Web GM 后台**：`http://<服务器IP>:8080/gm`
  - 可在桌面浏览器或 `InfiniteLoop Proxy` 悬浮窗内访问，无需在聊天框手敲命令即可给指定 UID 发道具、调等级、切换语言。
  - 若暴露在局域网或公网，**务必设置 `ASCNET_GM_WEB_PASSWORD`**。
- **数据库管理台**：`http://127.0.0.1:8080/dbtool/`
  - 仅限服务端本机访问，启动时会在日志中输出临时授权文件位置，用于浏览数据库及备份还原存档。

### 2. 游戏内聊天框常用指令

在游戏世界聊天频道输入 `/help` 可查看完整命令说明。当前服务端内置的主要指令集包括：

| 指令名 | 用途概要 |
| --- | --- |
| `/help` | 查看全部可用指令帮助 |
| `/lang <en\|zh-CN\|zh-TW\|ja\|ko>` | 切换当前服务端 GM 指令反馈语言 |
| `/level <等级\|max>` / `/level honor <1-1000\|max>` | 设置指挥官等级与荣誉等级 |
| `/character` | 解锁、升阶、管理角色 |
| `/equip` | 发放武器、意识与装备强化 |
| `/item` | 发放道具、材料与资源 |
| `/bc` | 发放黑卡等货币 |
| `/coating` | 解锁角色涂装与武器涂装 |
| `/cub` | 解锁与管理辅助机（CUB） |
| `/stage` | 通关/解锁指定关卡进度 |
| `/unlock` | 一键解锁系统功能或资源 |
| `/warzone` (`/wz`) / `/arenaforge` (`/af`) / `/ppc` | 战区、纷争与囚笼相关测试指令 |
| `/guild` / `/scene` / `/account` / `/save` / `/p2p` | 公会、主界面场景、账号、存档与 P2P 测试指令 |

---

## 支持区服与功能范围

- **支持客户端版本**：围绕 **7.0.0** 适配，覆盖 **简体中文（CN）、日本語（JP）、繁體中文（TW）、한국어（KR）、English（EN）**。
- **已支持主要玩法**：主线剧情、角色养成与装备、研发抽卡、商店兑换、日常任务、宿舍、好友、公会及常规 PvE 玩法。
- **已知限制**：
  - 官方多人联机与协同房间默认未完整开放（可实验性了解 [Docs/p2p-federated-multiplayer.md](https://github.com/RX-PGR/InfiniteLoop/blob/master/Docs/p2p-federated-multiplayer.md)）。
  - 因游戏本地客户端资源不包含部分官方活动排期或服务端专有数据，少数限时奖励/商店保持关闭状态，详单见 [Docs/closed.md](https://github.com/RX-PGR/InfiniteLoop/blob/master/Docs/closed.md)。

---

## 开发构建与测试

```bash
# 编译主服务端与测试工程
dotnet build AscNet.sln --no-restore

# 运行指定核心验证套件（全部运行测试脚本见 AscNet.Test/run-tests.sh）
dotnet run --project AscNet.Test/AscNet.Test.csproj --no-build -- --v70-core-only
dotnet run --project AscNet.Test/AscNet.Test.csproj --no-build -- --login-stall-only
dotnet run --project AscNet.Test/AscNet.Test.csproj --no-build -- --android-compat-only
dotnet run --project AscNet.Test/AscNet.Test.csproj --no-build -- --region-tables-only --honor-level-only
```

Python 辅助测试：

```bash
python3 test_proxy.py
python3 test_run_steam.py
python3 test_activity_schedule.py
python3 test_protocol_gap.py
```

---

## 文档索引

- [Docs/development.md](https://github.com/RX-PGR/InfiniteLoop/blob/master/Docs/development.md) — 开发环境搭建、协议笔记与测试架构说明
- [AGENTS.MD](https://github.com/RX-PGR/InfiniteLoop/blob/master/AGENTS.MD) — 仓库模块映射、开发约束与常用命令规范
- [Docs/cn-sdk-support.md](https://github.com/RX-PGR/InfiniteLoop/blob/master/Docs/cn-sdk-support.md) — 国服（CN）与全区服 KuroSDK 兼容设计
- [Docs/dbtool.md](https://github.com/RX-PGR/InfiniteLoop/blob/master/Docs/dbtool.md) — 内置数据库管理台 `/dbtool/` 使用与鉴权说明
- [Docs/items.md](https://github.com/RX-PGR/InfiniteLoop/blob/master/Docs/items.md) — 常用物品 ID 与指令速查
- [Docs/closed.md](https://github.com/RX-PGR/InfiniteLoop/blob/master/Docs/closed.md) — 客户端缺失配置导致关闭的内容清单
- [Docs/p2p-federated-multiplayer.md](https://github.com/RX-PGR/InfiniteLoop/blob/master/Docs/p2p-federated-multiplayer.md) — P2P 联邦联机 Bridge 架构说明
- [Mods/README.md](https://github.com/RX-PGR/InfiniteLoop/blob/master/Mods/README.md) — 客户端 Mod 目录与安装方法
- [AscNet.Launcher/docs/player-diagnostics.md](https://github.com/RX-PGR/InfiniteLoop/blob/master/AscNet.Launcher/docs/player-diagnostics.md) — 客户端补丁与连接日志诊断指南

# ksu

一个白色简约、专注速度的 Windows 文件下载器：多连接分段、断点续传、GitHub 镜像实测择优，内置更新公告。

![version](https://img.shields.io/badge/version-1.5.7-34D399)
![platform](https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-38BDF8)

## 下载

- [最新版 v1.5.7](https://github.com/yunhuaix/ksu/releases/latest)：安装版、便携版、源码包
- [历史版本](https://github.com/yunhuaix/ksu/releases)：1.0.0–1.5.2（1.0.0–1.2.0 当时名为 GaleDL）

## 功能

- **白色简约界面**：浅灰底、白色卡片、绿到青蓝渐变强调色，主界面与设置页统一
- **多连接分段下载**：默认 16 条连接，最高 64 条，每个分片走独立 TCP 连接，按 512KB 动态派片
- **可选 aria2-next 引擎**：安装版/便携版附带独立 sidecar，默认优先使用；支持多源下载、更成熟的断点与重试，启动失败自动回退内置引擎
- **断点续传**：暂停、退出、崩溃、重启后都能从断点继续；内置引擎每 5 秒落一次进度，aria2 每 10 秒落一次状态
- **GitHub 加速**：GitHub Release 链接自动套用镜像，先小样本测吞吐再选最快线路
- **更新公告**：主界面「公告」按钮打开版本说明；可在设置里填写远程公告地址，检查到新版本时显示红点
- **内置自动更新**：主界面「更新」按钮或设置页「软件更新」检查 GitHub `latest.json`，展示优化内容；可选「补丁包」或「全量包」，补丁默认优先，多源并发检查、断点续传、SHA-256 校验后重启覆盖安装
- **浏览器链接兼容**：从浏览器复制的任意 HTTP / HTTPS 文件链接都能下
- **剪贴板监听**：复制下载链接后自动提示，一键添加
- **拖拽添加**：链接文本、`.url`、含链接的 `.txt` 拖进窗口即可
- **任务队列**：可设置同时下载任务数（1 / 2 / 3 / 5）
- **托盘常驻**：关闭窗口不中断下载，托盘菜单可恢复或退出
- **完成通知**：托盘气泡 + 任务栏闪烁

## 使用

1. 浏览器里对着文件链接右键 → **复制链接地址**
2. 打开 ksu，粘贴到输入框，回车或点「开始下载」
3. GitHub Release 文件直接粘贴原始链接，程序会自动选择最快镜像

默认下载目录：`%USERPROFILE%\Downloads\ksu`，可在「设置」中修改。

> 当前任务入口只接受 HTTP / HTTPS。aria2-next sidecar 本身支持 BT / 磁力 / ED2K / HLS，但这部分界面尚未开放。需要登录的私有资源请先在浏览器确认可下载。
>
> 便携版不是单个 exe：`ksu.exe` 需要和 `Engine/ksu-aria2c.exe` 放在同一目录。删除引擎文件后程序仍可运行，会自动回退内置引擎。

## 软件更新

- 主界面右上角「更新」按钮、设置页「软件更新」入口都可以打开更新页
- 检查源默认是仓库根目录的 `latest.json`，8 个源并发读取，按版本号选最高清单；请求带时间戳，避免 CDN 缓存旧版本
- 更新页提供「补丁包」和「全量包」两种选择；1.5.0 / 1.5.1 升级到 1.5.7 会优先显示补丁包
- 全量包先并发探测各镜像的 Range 速度，再选最快线路；65MB 包默认约 20 个分片、16 路并发，慢线路会自动切换
- 补丁包只下载二进制差异；先校验当前程序 SHA-256，应用后再校验目标 SHA-256，不匹配或失败可切回全量包
- 更新进度同时显示当前速度和本次平均速度，续传或卡顿时不会再把旧字节算成新速度
- 下载中断不会丢掉未完成分片，重新打开软件可以直接「继续下载」；已下载并通过校验的包会保留，重启后直接「重启并安装」
- 补丁包和全量包都只接受 HTTPS，下载完成后按清单校验大小和 SHA-256；下载前检查磁盘空间
- 更新助手先写启动标记，主程序确认后退出；覆盖前备份 `ksu.exe` 和 `Engine`，失败自动恢复旧版本
- 设置、任务记录、aria2 状态和已下载文件不会被覆盖；1.4.x 及更早版本需要手动安装一次 1.5.7；1.5.0 / 1.5.1 可以直接在软件内补丁更新
- 更新清单格式见仓库根目录 `latest.json`，可把 `notes` 写成这次的具体优化说明

## 更新公告

- 主界面右上角「公告」打开公告窗口，显示版本、日期、更新条目和下载入口
- 内置公告来自 `Assets/updates.json`，没有网络也能查看
- 设置 → 更新公告 → 远程公告地址，可填 GitHub Releases API（`https://api.github.com/repos/用户/仓库/releases/latest`）或自定义 JSON；留空时使用内置 GitHub 更新源
- 远程版本比当前版本新时，公告按钮右上角显示红点；点开公告后标记为已读

## 构建

需要 .NET 8 SDK（Windows 或 Linux 交叉编译均可）：

```bash
dotnet publish GaleDL/GaleDL.csproj -c Release -r win-x64 \
  --self-contained true \
  -p:PublishSingleFile=true \
  -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:EnableWindowsTargeting=true \
  -o release/portable
```

把 `aria2-next` 的 Windows x64 二进制放到 `GaleDL/Engine/ksu-aria2c.exe`，发布目录会自动带上；没有这个文件也能构建，程序运行时会回退内置引擎。

安装包（需要 NSIS 3）：

```bash
makensis installer/GaleDL.nsi
```

## 目录结构

```
GaleDL/                 主程序（WPF / .NET 8）
  Models/               任务、设置与公告模型
  Services/             下载引擎、aria2 sidecar、镜像择优、配置存储、公告与软件更新
  Engine/               aria2-next 引擎、GPLv2 许可证与源码声明
  Utils/                格式化工具
  Assets/               图标与内置公告
tests/EngineTests/      下载引擎测试（控制台，跨平台运行）
installer/              NSIS 安装脚本与向导图
release/                构建产物
```

## 设计说明

- 下载核心与 WPF 界面分离：`DownloadTask` 核心模型不依赖 WPF，测试工程直接链接同一份引擎源码
- 分段下载：强制 HTTP/1.1 独立连接，预分配文件 + 512KB 分片动态队列 + 独立文件句柄定位写入
- 断点持久化：`.galedl.part` 存数据，`.galedl.meta` 存分段位置；任务列表另存 `tasks.json`
- 镜像择优：对「直连 + 各镜像」并发拉取 320KB 样本；镜像需明显快于直连才启用，结果缓存 30 分钟
- aria2 后端：主程序启动本地 `aria2-next` RPC 守护进程（随机端口 + `rpc-secret`，只监听 127.0.0.1），通过 `addUri` 把「首选镜像 + 原始链接 + 其他镜像」作为多源候选下发；任务级 `split` 与 `max-connection-per-server` 跟设置里的连接数同步
- aria2 状态：`state-dir` 存断点状态，`save-session` 存任务会话；暂停用 `aria2.pause` 保留状态，删除任务用 `aria2.remove` 并清理临时文件

## 隐私与安全

- 不联网上报任何数据，无遥测、无广告、无捆绑
- 不安装驱动、不注册系统服务、不注入浏览器
- aria2-next 是独立本地进程，只监听 `127.0.0.1` 的随机端口，RPC 使用随机密钥；退出主程序时会关闭
- aria2-next 使用 GPLv2 许可证，许可证与源码声明随包放在 `Engine/` 目录
- GitHub 加速会经第三方镜像中转，可在设置中关闭或替换镜像地址
- 便携版配置写在程序目录 `data/`，不写注册表
- 安装版写入当前用户目录，仅注册一条 HKCU 卸载信息
- 从 1.2 升级时自动迁移设置、任务和 aria2 状态；卸载时可选择一并删除配置与任务记录，已下载的文件永远不会被删除

## 版本

当前版本：1.5.7。

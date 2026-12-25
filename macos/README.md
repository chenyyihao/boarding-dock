# Boarding Dock · macOS 版（独立 Swift 原生桌面小组件工程）

采用 **Swift 5.10 / AppKit + WKWebView** 原生构建的 macOS 轻量桌面航班小组件（Apple Silicon + Intel 通用二进制），完全独立于 Windows 源码，100% 复用 `web/` 前端与离线航司图标。

## 核心特性

- **类苹果原生桌面小组件体验**：无边框 16pt 连续圆角 + 1px 玻璃高光描边，默认贴附在 macOS 桌面壁纸层（`desktopIconWindow + 1`，跨所有桌面 Space 常驻、调度中心不散开），随时可切换「普通浮动」或「始终置顶」。
- **顶部菜单栏一键唤出 + 流体弹簧侧边栏**：菜单栏原生飞机图标实时显示当前机场三字码与出/进港方向；支持 `Option (⌥) + W` 全局快捷键（免辅助功能权限）与 60/120Hz ProMotion 匹配刷新率的 Apple 弹簧侧边栏滑出。
- **开箱即用 + 国内直连与自愈测速**：默认内置香港国际机场（`HKG`）免 Key 官方实时源，原生绕过系统代理直连，支持 Apple `Network.framework` 对 24 个 Cloudflare 节点并发 TLS 测速（0 API 额度）。
- **离线图标缓存 + GitHub 自动检查更新**：自动后台下载缺失航司图标标准化为 48×48 白底 PNG 存入 `~/Library/Application Support/BoardingDock/data/airlines/`；启动自动检测 GitHub Releases 新版 `.dmg`，校验 SHA-256 后自动挂载打开安装镜像。

---

## 零 Mac 云端免费编译 `.dmg`（推荐，2 分钟拿到安装包）

因为你的仓库 `chenyyihao/boarding-dock` 已经在 GitHub 公开，可以直接使用 **GitHub Actions 免费 macOS 构建机** 编译并下载 `.dmg`，无需本地 Mac，也无需 \$99 苹果开发者账号：

1. 将本文件夹内的以下内容上传到你的 GitHub 仓库 `chenyyihao/boarding-dock`：
   - 把 `Package.swift`、`Info.plist.template`、`Sources/`、`Resources/`、`scripts/` 放进仓库的 **`macos/`** 目录；
   - 把 `.github/workflows/build-macos-dmg.yml` 放到仓库的 **`.github/workflows/build-macos-dmg.yml`**。
2. 打开仓库顶部的 **Actions** 选项卡 → 左侧点击 **「Build macOS DMG」** → 右侧点 **「Run workflow」**（填版本号如 `1.0.0`）→ 等待约 2～3 分钟编译完成。
3. 编译结束后，在页面底部 **Artifacts** 区域直接下载 **`BoardingDock-macOS-v1.0.0`**（内含 `BoardingDock_macOS_v1.0.0_Universal.dmg` 与 `SHA256SUMS_macOS.txt`），再上传到你的 GitHub Release 即可！
   - *后续发新版（如 `v1.1.0`）时，你只要发布 Release，该工作流就会自动编好新版 `.dmg` 并直接挂到 Release 附件里。*

---

## 如果手头有 Mac 本地编译

```bash
chmod +x scripts/build-dmg.sh
./scripts/build-dmg.sh --version 1.0.0 --web-dir ../web --airlines-dir ../data/airlines
```

编译产物位于 `dist/BoardingDock_macOS_v1.0.0_Universal.dmg`。

## Mac 用户首次打开提示说明（无付费开发者签名时）

由于本工程默认使用免费 ad-hoc 签名打包，其他 Mac 首次打开时如果系统提示「无法验证开发者」或「已损坏」，任选一种方式放行一次即可正常使用：
- 在「访达 → 应用程序」中**右键** `BoardingDock.app` → 点击 **「打开」**；或
- 在「终端」中执行一次：
  ```bash
  xattr -cr /Applications/BoardingDock.app
  ```

# Boarding Dock · 机场航班信息大屏 (FIDS)

轻量级 Windows 实时机场航班信息大屏（FIDS），基于 **.NET 10 + Microsoft Edge WebView2** 构建，提供常驻桌面小组件与 Windows 11 任务栏弹出侧边栏两种形态，支持全球实时出/进港航班展示、香港国际机场（`HKG`）免 Key 官方直连、离线航司图标缓存与应用内自动检查更新。

> **立即下载安装包**：前往 [GitHub Releases 最新版本](https://github.com/chenyyihao/boarding-dock/releases/latest) 下载 `机场航班大屏_安装程序_v1.0.0.exe` 双击安装，无需管理员权限。

---

## 核心功能

- **双显示形态自由切换**
  - **桌面小组件模式**：无边框自由拖拽定位、8 方向无级缩放、支持透明度调节、贴附桌面底层 / 普通浮动 / 始终置顶与位置锁定。
  - **Win11 任务栏弹出侧边栏模式**：任务栏内置航班按钮（自动适配深浅色与 DPI，支持自定义位置与锁定），单击或按 `Alt + W` 从屏幕左侧或右侧平滑弹出，点击外部自动收起。
- **全球实时航班 + 香港机场免 Key 实时源**
  - **香港国际机场（`HKG`）**：内置香港机管局免费开放实时接口，**无需 API Key、0 额度限制**，自带真实登机口与登机现况。
  - **全球其他机场（`PEK` / `PKX` / `PVG` / `SHA` / `CAN` / `SZX` / `TFU` 等）**：接入 AirLabs API v9（免费版 1,000 次/月，无需绑卡），内置按视图单向拉取、ICAO 本地实时状态演算与隐藏暂停轮询三项省流机制。
  - **国内直连自愈**：支持强制绕过系统代理与晚高峰 Cloudflare 边缘节点自动优选（0 额度消耗），不修改系统 `hosts`。
- **航司图标自动管理**
  - 内置 116 家国内外航司 48×48 高清离线图标；遇到未收录航司时自动后台下载标准化并永久缓存至本地 `data/airlines/`。
- **应用内更新检测与无损升级**
  - 启动自动检测 GitHub Releases 新版本并弹窗展示版本号与更新内容，支持 SHA-256 完整性校验与一键无损升级（自动保留个人配置、API Key 与航司图标缓存）。

---

## 快速上手

1. 前往 [Releases](https://github.com/chenyyihao/boarding-dock/releases/latest) 下载安装程序双击安装。
2. 若查看 **香港国际机场（`HKG`）**：右键大屏空白处 →「打开设置面板」→「机场与数据」→ 点击 `HKG 香港` →「保存并应用」，即可免 Key 实时查看。
3. 若查看 **北京、上海、广州、深圳及全球其他机场**：请参考图文教程 [AirLabs API 免费获取指南](docs/AirLabs_API_获取指南.md)（或直接查看 [PDF 版](docs/AirLabs_API_获取指南.pdf)）获取个人 API Key 后填入设置面板。

---

## 常用快捷键

| 按键 / 操作 | 功能 |
| :--- | :--- |
| 窗口内右键 或按 `S` / `,` | 打开快捷菜单 / 设置面板 |
| `Alt + W` | 全局快捷键：展开 / 收起侧边栏或聚焦小组件 |
| `←` / `→` | 切换出港 / 进港航班 |
| `R` | 立即刷新航班数据 |
| `T` | 切换「香港航蓝」/「机械翻牌」主题 |
| `F11` / 双击表头 | 切换全屏大屏模式（`Esc` 退出） |
| `P` | 打开 / 关闭性能与剩余额度监测面板 |

---

## 目录结构

```text
boarding-dock/
├── config.js               # 默认配置模板（不含个人 API Key）
├── docs/                   # AirLabs 注册与配置图文指南（Markdown + PDF）
├── data/
│   └── airlines/           # 116 家航司 48×48 离线图标
├── web/                    # WebView2 前端界面（HTML / CSS / JS）
│   ├── index.html
│   ├── css/fids.css
│   └── js/
│       ├── airports.js     # 机场与航司中文字典
│       ├── providers.js    # HKG 官方源 & AirLabs v9 数据适配
│       ├── store.js        # 调度缓存、ICAO 本地状态演算与过期滑出队列
│       ├── renderer.js     # 增量渲染、自适应行高与性能面板
│       ├── settings.js     # 设置面板控制器
│       ├── updater.js      # 应用内更新弹窗与下载进度控制器
│       └── app.js          # 主控调度与原生宿主桥接
└── src/                    # C# .NET 10 WinForms + WebView2 桌面壳源码
    ├── AirportFIDS.csproj
    ├── Program.cs
    ├── MainForm.cs
    ├── SidebarHandleForm.cs
    ├── DirectHttpEngine.cs
    └── UpdateService.cs
```

---

## 从源码编译

需要本机已安装 **.NET 10 SDK** 与 **Microsoft Edge WebView2 Runtime**：

```powershell
cd src
dotnet publish -c Release -r win-x64 -o ..\publish_out
Copy-Item ..\publish_out\机场航班大屏.exe ..\机场航班大屏.exe -Force
```

> 安全提示：本地运行生成的 `data/settings.json` 与填入个人密钥后的 `config.js` 均属于个人隐私配置，请勿提交到公开仓库。

## License

[MIT License](LICENSE)

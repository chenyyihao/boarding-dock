# Boarding Dock · 机场航班大屏（Android 原生桌面小组件版）

完全独立于 Windows 与 macOS 源码的原生 Android 工程（Kotlin + 原生 XML `AppWidget` + `ListView` + App 内复用共享 `web/` 完整实时大屏），支持 Android 8.0+（API 26–35）。

## 核心特性
- **真正的安卓原生桌面小组件**：
  - 长按手机桌面添加（或在 App 顶栏点「+ 添至桌面」一键置入），支持 4×2 / 4×3 / 4×4 自由拉伸缩放。
  - 原生 `ListView` 桌面直接上下滑动浏览最多 44 条航班，1:1 复刻香港机场黑金大屏、航司小图标与贯通明黄登机口条。
  - 顶栏自带「切进港/切出港」与「↻ 立即刷新」按钮，点一下直接后台秒刷，同时支持 `WorkManager` 15/30/60 分钟定时自动更新与离线缓存。
- **开箱即用**：默认直连香港国际机场（`HKG`）官方免 Key 免费实时源；填入个人免费 AirLabs API Key 即可切换北京、上海、广州、深圳及全球任意机场。
- **App 内完整动态大屏 + 自动更新**：点开 App 即可查看完整动态大屏（支持全屏床头/桌搭模式），并内置 GitHub Releases 自动检查更新、SHA-256 校验与一键调起安装器升级。

## 云端编译 APK
通过仓库内的 `.github/workflows/build-android-apk.yml` 在 GitHub Actions `ubuntu-latest` 免费云端编译签名，自动产出 `BoardingDock_Android_vX.X.X.apk` 与 `SHA256SUMS_Android.txt`。

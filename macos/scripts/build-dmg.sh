#!/usr/bin/env bash
set -euo pipefail

# ==============================================================================
# Boarding Dock macOS Universal (.app + .dmg) 一键构建打包脚本
# - 编译 Apple Silicon (arm64) + Intel (x86_64) 双架构 Universal 二进制
# - 自动通过 sips + iconutil 从 web/assets/app-icon.png 生成多分辨率 AppIcon.icns
# - 自动检测并脱敏 config.js（确保 0 API Key 泄露）
# - 打包为压缩 UDZO 格式 .dmg（内置 /Applications 拖拽软链与首次打开说明）并输出 SHA-256
# ==============================================================================

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
PROJECT_DIR="$(cd "$SCRIPT_DIR/.." && pwd)"
REPO_ROOT="$(cd "$PROJECT_DIR/.." && pwd)"

APP_VERSION="${APP_VERSION:-1.0.0}"
APP_BUILD="${APP_BUILD:-1}"
ARCH_MODE="universal" # universal | host
WEB_DIR=""
AIRLINES_DIR=""
CONFIG_FILE=""
OUT_DIR="$PROJECT_DIR/dist"
SIGN_IDENTITY="${MACOS_SIGN_IDENTITY:--}"

while [[ $# -gt 0 ]]; do
  case "$1" in
    --version) APP_VERSION="$2"; shift 2 ;;
    --build) APP_BUILD="$2"; shift 2 ;;
    --arch) ARCH_MODE="$2"; shift 2 ;;
    --web-dir) WEB_DIR="$2"; shift 2 ;;
    --airlines-dir) AIRLINES_DIR="$2"; shift 2 ;;
    --config-file) CONFIG_FILE="$2"; shift 2 ;;
    --out-dir) OUT_DIR="$2"; shift 2 ;;
    --sign-identity) SIGN_IDENTITY="$2"; shift 2 ;;
    *) echo "Unknown argument: $1" >&2; exit 1 ;;
  esac
done

APP_VERSION="${APP_VERSION#v}"
APP_VERSION="${APP_VERSION#V}"

# 自动探测共享前端资源与离线航司图标（兼容独立仓库、标准主仓库与嵌套目录布局）
if [[ -z "$WEB_DIR" ]]; then
  if [[ -f "$PROJECT_DIR/Resources/web/index.html" ]]; then
    WEB_DIR="$PROJECT_DIR/Resources/web"
  elif [[ -f "$REPO_ROOT/web/index.html" ]]; then
    WEB_DIR="$REPO_ROOT/web"
  else
    FOUND_INDEX="$(find "$REPO_ROOT" -maxdepth 5 -path '*/web/index.html' -not -path '*/.build/*' -not -path '*/dist*/*' 2>/dev/null | awk 'NR==1{print}')"
    if [[ -n "$FOUND_INDEX" ]]; then
      WEB_DIR="$(dirname "$FOUND_INDEX")"
    else
      echo "ERROR: Cannot find web/index.html directory. Pass --web-dir or run sync-web-assets.ps1 first." >&2
      exit 1
    fi
  fi
fi

if [[ -z "$AIRLINES_DIR" ]]; then
  if [[ -d "$PROJECT_DIR/Resources/data/airlines" ]] && [[ -n "$(find "$PROJECT_DIR/Resources/data/airlines" -maxdepth 1 -type f -name '*.png' 2>/dev/null | awk 'NR==1{print}')" ]]; then
    AIRLINES_DIR="$PROJECT_DIR/Resources/data/airlines"
  elif [[ -d "$REPO_ROOT/data/airlines" ]] && [[ -n "$(find "$REPO_ROOT/data/airlines" -maxdepth 1 -type f -name '*.png' 2>/dev/null | awk 'NR==1{print}')" ]]; then
    AIRLINES_DIR="$REPO_ROOT/data/airlines"
  else
    while IFS= read -r candidate; do
      if [[ -n "$(find "$candidate" -maxdepth 1 -type f -name '*.png' 2>/dev/null | awk 'NR==1{print}')" ]]; then
        AIRLINES_DIR="$candidate"
        break
      fi
    done < <(find "$REPO_ROOT" -maxdepth 5 -type d -name "airlines" -not -path '*/.build/*' -not -path '*/dist*/*' 2>/dev/null)
  fi
fi

if [[ -z "$CONFIG_FILE" ]]; then
  if [[ -f "$PROJECT_DIR/Resources/config.js" ]]; then
    CONFIG_FILE="$PROJECT_DIR/Resources/config.js"
  elif [[ -f "$REPO_ROOT/config.js" ]]; then
    CONFIG_FILE="$REPO_ROOT/config.js"
  fi
fi

echo "==> Building Boarding Dock macOS v${APP_VERSION} (${ARCH_MODE})"
echo "    Project:  $PROJECT_DIR"
echo "    Web Dir:  $WEB_DIR"
echo "    Airlines: ${AIRLINES_DIR:-<none, will auto-download online>}"

cd "$PROJECT_DIR"

BUILD_STAGE="$PROJECT_DIR/.build/dmg_stage"
rm -rf "$BUILD_STAGE"
mkdir -p "$BUILD_STAGE" "$OUT_DIR"

APP_NAME="BoardingDock.app"
APP_BUNDLE="$BUILD_STAGE/$APP_NAME"
CONTENTS_DIR="$APP_BUNDLE/Contents"
MACOS_DIR="$CONTENTS_DIR/MacOS"
RES_DIR="$CONTENTS_DIR/Resources"
mkdir -p "$MACOS_DIR" "$RES_DIR/data/airlines"

# 1. 编译 Swift 二进制
if [[ "$ARCH_MODE" == "universal" ]]; then
  echo "==> Compiling arm64 slice..."
  swift build -c release --arch arm64
  echo "==> Compiling x86_64 slice..."
  swift build -c release --arch x86_64

  ARM_BIN="$PROJECT_DIR/.build/arm64-apple-macosx/release/BoardingDock"
  X64_BIN="$PROJECT_DIR/.build/x86_64-apple-macosx/release/BoardingDock"
  echo "==> Creating Universal binary via lipo..."
  lipo -create "$ARM_BIN" "$X64_BIN" -output "$MACOS_DIR/BoardingDock"
  lipo -info "$MACOS_DIR/BoardingDock"
else
  echo "==> Compiling native host binary..."
  swift build -c release
  BIN_PATH="$(swift build -c release --show-bin-path)/BoardingDock"
  cp "$BIN_PATH" "$MACOS_DIR/BoardingDock"
fi
chmod +x "$MACOS_DIR/BoardingDock"

# 2. 生成 Info.plist
sed \
  -e "s/__APP_VERSION__/${APP_VERSION}/g" \
  -e "s/__APP_BUILD__/${APP_BUILD}/g" \
  "$PROJECT_DIR/Info.plist.template" > "$CONTENTS_DIR/Info.plist"

# 3. 从 web/assets/app-icon.png 生成多分辨率 macOS AppIcon.icns
ICON_PNG="$WEB_DIR/assets/app-icon.png"
if [[ -f "$ICON_PNG" ]] && command -v sips >/dev/null 2>&1 && command -v iconutil >/dev/null 2>&1; then
  echo "==> Generating AppIcon.icns..."
  ICONSET_DIR="$BUILD_STAGE/AppIcon.iconset"
  mkdir -p "$ICONSET_DIR"
  for sz in 16 32 128 256 512; do
    sips -z "$sz" "$sz" "$ICON_PNG" --out "$ICONSET_DIR/icon_${sz}x${sz}.png" >/dev/null
    sz2=$((sz * 2))
    sips -z "$sz2" "$sz2" "$ICON_PNG" --out "$ICONSET_DIR/icon_${sz}x${sz}@2x.png" >/dev/null
  done
  iconutil -c icns "$ICONSET_DIR" -o "$RES_DIR/AppIcon.icns"
  rm -rf "$ICONSET_DIR"
else
  echo "WARN: app-icon.png or sips/iconutil unavailable; skipping .icns generation."
fi

# 4. 复制前端资源与离线航司图标，并对 config.js 执行脱敏兜底
cp -R "$WEB_DIR" "$RES_DIR/web"

if [[ -n "$AIRLINES_DIR" && -d "$AIRLINES_DIR" ]]; then
  find "$AIRLINES_DIR" -maxdepth 1 -type f -name "*.png" -exec cp {} "$RES_DIR/data/airlines/" \;
  PNG_COUNT="$(find "$RES_DIR/data/airlines" -maxdepth 1 -type f -name "*.png" | wc -l | tr -d ' ')"
  echo "==> Bundled ${PNG_COUNT} offline airline logos."
fi

if [[ -n "$CONFIG_FILE" && -f "$CONFIG_FILE" ]]; then
  # 强制清空可能残留的个人 apiKey，杜绝密钥泄露进 DMG
  perl -pe 's/(apiKey\s*:\s*)"[^"]*"/${1}""/g' "$CONFIG_FILE" > "$RES_DIR/config.js"
else
  cat > "$RES_DIR/config.js" <<'EOF'
window.FIDS_CONFIG = {
  airportCode: "HKG",
  provider: "airlabs",
  apiKey: "",
  defaultView: "dep",
  theme: "hkg",
  autoFitRows: true,
  pageSize: 9,
  maxScrollRows: 44,
  singlePageMode: true,
  refreshIntervalSeconds: 300,
  directConnect: true,
  windowPastHours: 0,
  windowFutureHours: 12,
  departedLingerSeconds: 30,
  allowOnlineAirlineLogoFallback: true,
  displayMode: "widget",
  windowLayer: "bottom",
  windowWidth: 960,
  windowHeight: 520,
  windowOpacity: 0.96
};
EOF
fi

# 5. 代码签名（无付费开发者证书时默认 ad-hoc 签名，保证 Apple Silicon 正常加载）
echo "==> Signing $APP_NAME (identity: $SIGN_IDENTITY)..."
codesign --force --deep --sign "$SIGN_IDENTITY" "$APP_BUNDLE"
codesign --verify --deep --strict "$APP_BUNDLE"

# 6. 组装并压缩 .dmg 镜像
DMG_CONTENT="$BUILD_STAGE/dmg_root"
mkdir -p "$DMG_CONTENT"
cp -R "$APP_BUNDLE" "$DMG_CONTENT/$APP_NAME"
ln -s /Applications "$DMG_CONTENT/Applications"

cat > "$DMG_CONTENT/首次打开说明.txt" <<EOF
机场航班大屏（Boarding Dock）macOS 版 v${APP_VERSION}

安装步骤：
1. 将「BoardingDock.app」拖入右侧「Applications（应用程序）」文件夹。
2. 首次启动（未公证开源版）：
   - 如果 macOS 提示“无法验证开发者 / 已损坏”，请打开「终端」执行：
     xattr -cr /Applications/BoardingDock.app
   - 或者在「应用程序」里右键点击 BoardingDock → 选择「打开」。

日常使用：
- 默认贴附在 macOS 桌面层（类原生桌面小组件）；点击顶部菜单栏飞机图标可聚焦或展开侧边栏。
- 全局快捷键：Option (⌥) + W 随时唤出/收起。
- 在大屏空白处点击右键 →「打开设置面板」切换机场、填入个人 AirLabs API Key 或切换桌面层级。
- 香港国际机场（HKG）免 Key 免费直连官方实时源，开箱即用。
EOF

ARCH_LABEL="$([[ "$ARCH_MODE" == "universal" ]] && echo "Universal" || uname -m)"
DMG_NAME="BoardingDock_macOS_v${APP_VERSION}_${ARCH_LABEL}.dmg"
DMG_PATH="$OUT_DIR/$DMG_NAME"
rm -f "$DMG_PATH"

echo "==> Creating DMG image: $DMG_PATH"
hdiutil create \
  -volname "Boarding Dock v${APP_VERSION}" \
  -srcfolder "$DMG_CONTENT" \
  -ov \
  -format UDZO \
  -imagekey zlib-level=9 \
  "$DMG_PATH"

# 生成 SHA-256 校验文件
SHA_FILE="$OUT_DIR/SHA256SUMS_macOS.txt"
(cd "$OUT_DIR" && shasum -a 256 "$DMG_NAME") > "$SHA_FILE"

echo "==> Build succeeded!"
cat "$SHA_FILE"
ls -lh "$DMG_PATH"

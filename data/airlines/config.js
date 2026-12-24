/**
 * 机场航班信息大屏 (FIDS) 外部配置文件
 * ---------------------------------------------------------
 * 用记事本或任意文本编辑器修改并保存，重新打开程序（或按 R 键刷新）即可生效。
 * 支持启动命令行参数或 URL 参数覆盖，例如：
 *   机场航班大屏.exe --airport=PVG --theme=hkg --fullscreen
 */
window.FIDS_CONFIG = {
  // 1. 目标机场 IATA 三字码（不要写死，按需修改：PEK/PKX/PVG/SHA/CAN/SZX/CTU/TFU/HKG 等）
  airportCode: "PEK",

  // 自定义机场名称（留空 "" 时自动按三字码匹配内置中文机场全称）
  airportName: "",

  // 自定义机场标志路径（留空 "" 时自动查找 web/assets/airports/{三字码}.png，找不到则自动隐藏）
  airportLogo: "",

  // 2. 数据源配置
  // 可选值：
  //   "mock"          - 高仿真演示数据（自动随实时时钟演进状态，界面角标提示「演示数据」）
  //   "airlabs"       - AirLabs API v9（免费注册无需信用卡，送 1000 次/月，支持全球机场进出港）
  //   "aerodatabox"   - AeroDataBox API（通过 RapidAPI，单次请求返回进/出港完整字段）
  //   "aviationstack" - Aviationstack API（免费 100 次/月，按进/出港分别拉取）
  //   "custom"        - 自定义后端代理接口（适合对接飞常准等需要企业鉴权的数据源）
  // 注意：若 apiKey 为空且未选择 "custom"，系统会自动安全降级到 "mock" 演示模式。
  provider: "airlabs",

  // 对应数据源的 API Key（香港机场 HKG 无需 Key 自动走免费官方源；其余机场请在设置面板填入个人 AirLabs Key）
  apiKey: "",

  // AeroDataBox RapidAPI Host（一般保持默认）
  aeroDataBoxHost: "aerodatabox.p.rapidapi.com",

  // Aviationstack 协议（免费套餐通常仅支持 http，付费套餐支持 https）
  aviationstackProtocol: "http",

  // 当 provider 为 "custom" 时的自定义代理接口模板（{airport} 会替换为三字码）
  customApiUrl: "http://127.0.0.1:8080/api/flights?airport={airport}",

  // 3. 视图与显示配置
  // 默认视图："dep"（出港）或 "arr"（进港）
  defaultView: "dep",

  // 主题风格："hkg"（香港国际机场宝蓝纯黑明黄风格）或 "splitflap"（经典机械翻牌风格）
  theme: "hkg",

  // 行高与行数随窗口高度自适应（true 时拉长侧边栏或小组件自动按舒适行高增减行数；设为 false 则固定使用 pageSize）
  autoFitRows: true,

  // 固定行数模式下的单页显示行数（5~28 行，可在设置面板随时调整）
  pageSize: 9,

  // 滚动列表最多展示的航班信息条上限（默认 44 条）
  maxScrollRows: 44,

  // 单页滚动模式：true 支持向下滚动查看最多 44 班航班（起飞滑出后后续航班自动补位）
  singlePageMode: true,

  // 多页模式（singlePageMode 为 false）时的自动翻页间隔（秒）；设为 0 表示仅手动翻页
  pageIntervalSeconds: 0,

  // 出港 / 进港自动轮换间隔（秒）；默认 0 表示手动切换（← / → 键或拖动顶部滑块）
  autoSwitchViewSeconds: 0,

  // 4. 刷新、网络与内存窗口配置
  // 数据自动刷新间隔（秒）：AirLabs 免费额度为 1000 次/月，默认 300 秒（5 分钟）且仅按需拉取当前视图，
  // 单视图每小时仅耗 12 次额度；如需更频繁刷新可改为 60~120 秒，或随时按 R 键手动即时刷新
  refreshIntervalSeconds: 300,

  // 单次网络请求超时时间（毫秒，海外航班接口偶尔波动，默认放宽至 25 秒）
  requestTimeoutMs: 25000,

  // 强制国内直连（true 时绕过系统代理并启用连接池与单次超时静默重试）
  directConnect: true,

  // 软件内 Cloudflare 优选直连 IP（留空走系统默认 DNS；不改系统 hosts，失效自动回退 DNS）
  preferredCloudflareIps: "",

  // 内存中仅保留当前时刻及之后窗口期内的航班（windowPastHours = 0 表示严格只显示当前时间点以后的航班）
  windowPastHours: 0,
  windowFutureHours: 12,

  // 「已起飞」（出港）与「取消」（出/进港）航班停留秒数，到期后向左滑出消失、下方航班顺位上移（设为 0 表示不自动移除）
  departedLingerSeconds: 30,

  // 5. 航司标志与本地缓存目录（统一存放在程序同级的 data\ 文件夹中）
  // 优先读取本地离线包 data/airlines/{两字码}.png；
  // 遇到本地未收录的航司时，自动后台联网下载、标准化为 48×48 白底 PNG 并永久缓存到 data/airlines/
  allowOnlineAirlineLogoFallback: true,

  // 6. 显示形态模式与窗口默认行为（可在程序内设置面板实时切换，保存至 data\settings.json）
  // displayMode: "widget"（桌面小组件）或 "sidebar"（Windows 11 风格弹出侧边栏）
  displayMode: "widget",
  sidebarEdge: "left",
  sidebarWidth: 760,
  sidebarHeight: 0,
  sidebarAutoHide: true,
  sidebarShowEdgeHandle: true,
  sidebarButtonX: -1,
  sidebarButtonLocked: false,
  startFullscreen: false,
  windowWidth: 960,
  windowHeight: 520,
  windowOpacity: 0.96,
  windowLayer: "normal",
  lockPosition: false,
  showInTaskbar: false
};

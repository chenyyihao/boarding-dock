package io.github.chenyyihao.boardingdock

import android.annotation.SuppressLint
import android.appwidget.AppWidgetManager
import android.content.ComponentName
import android.content.Intent
import android.graphics.Color
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.provider.Settings
import android.view.View
import android.webkit.JavascriptInterface
import android.webkit.WebResourceRequest
import android.webkit.WebResourceResponse
import android.webkit.WebSettings
import android.webkit.WebView
import android.webkit.WebViewClient
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.RadioButton
import android.widget.RadioGroup
import android.widget.ScrollView
import android.widget.TextView
import android.widget.Toast
import androidx.appcompat.app.AlertDialog
import androidx.appcompat.app.AppCompatActivity
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.WindowInsetsControllerCompat
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import org.json.JSONArray
import org.json.JSONObject
import java.io.ByteArrayInputStream
import java.io.File
import java.io.FileInputStream
import java.io.InputStream
import java.net.HttpURLConnection
import java.net.URL
import java.util.concurrent.atomic.AtomicBoolean

/**
 * Android 主界面：
 * - 上半区轻量原生顶栏：一键添加到桌面小组件、小组件快速设置、全屏床头/桌搭大屏切换
 * - 主区域完整复用仓库共享 web/ 动态航班大屏，通过 chrome.webview 兼容桥与原生层互通
 */
class MainActivity : AppCompatActivity() {

    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main)
    private lateinit var settings: AppSettings
    private lateinit var webView: WebView
    private lateinit var topToolbar: View
    private lateinit var btnExitFullscreen: View

    private var isFullscreen = false
    private var latestUpdateInfo: AndroidUpdateInfo? = null
    private var updateCheckInFlight = false
    private var updateDownloadJob: Job? = null
    private val updateDownloadCancelled = AtomicBoolean(false)

    companion object {
        private const val VIRTUAL_HOST = "fids.app"
        private const val ENTRY_URL = "https://$VIRTUAL_HOST/web/index.html"
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_main)

        settings = AppSettings(this)
        webView = findViewById(R.id.fids_webview)
        topToolbar = findViewById(R.id.top_toolbar)
        btnExitFullscreen = findViewById(R.id.btn_exit_fullscreen)

        findViewById<View>(R.id.btn_pin_widget).setOnClickListener { pinWidgetToHomeScreen() }
        findViewById<View>(R.id.btn_quick_settings).setOnClickListener { showQuickWidgetSettingsDialog() }
        findViewById<View>(R.id.btn_fullscreen).setOnClickListener { setFullscreenMode(true) }
        btnExitFullscreen.setOnClickListener { setFullscreenMode(false) }

        setupWebView()
        FlightRefreshWorker.schedulePeriodic(this)

        if (settings.autoCheckUpdates) {
            scope.launch {
                delay(4000L)
                runUpdateCheck(manual = false)
            }
        }
    }

    override fun onDestroy() {
        updateDownloadCancelled.set(true)
        updateDownloadJob?.cancel()
        scope.cancel()
        webView.destroy()
        super.onDestroy()
    }

    @SuppressLint("SetJavaScriptEnabled")
    private fun setupWebView() {
        webView.setBackgroundColor(Color.parseColor("#080C16"))
        webView.settings.apply {
            javaScriptEnabled = true
            domStorageEnabled = true
            databaseEnabled = true
            cacheMode = WebSettings.LOAD_DEFAULT
            mixedContentMode = WebSettings.MIXED_CONTENT_NEVER_ALLOW
            useWideViewPort = true
            loadWithOverviewMode = true
            builtInZoomControls = false
            displayZoomControls = false
        }

        webView.addJavascriptInterface(AndroidWebBridge(), "AndroidFidsHost")

        webView.webViewClient = object : WebViewClient() {
            override fun shouldInterceptRequest(
                view: WebView?,
                request: WebResourceRequest?
            ): WebResourceResponse? {
                val uri = request?.url ?: return null
                if (!uri.host.equals(VIRTUAL_HOST, ignoreCase = true)) {
                    return super.shouldInterceptRequest(view, request)
                }
                val path = (uri.path ?: "/").trimStart('/')
                if (path == "web/index.html") {
                    return serveIndexHtmlWithBridge()
                }
                return serveAssetOrDisk(path)
            }
        }

        webView.loadUrl(ENTRY_URL)
    }

    private fun serveIndexHtmlWithBridge(): WebResourceResponse {
        val rawHtml = runCatching {
            assets.open("web/index.html").bufferedReader(Charsets.UTF_8).use { it.readText() }
        }.getOrElse {
            "<html><body style='background:#080C16;color:#fff;padding:24px'>未找到 web/index.html 资源</body></html>"
        }
        val bootScript = "<script>${buildBootShimJs()}</script>"
        val injected = if (rawHtml.contains("</head>", ignoreCase = true)) {
            rawHtml.replaceFirst(Regex("</head>", RegexOption.IGNORE_CASE), "$bootScript</head>")
        } else {
            "$bootScript$rawHtml"
        }
        return WebResourceResponse(
            "text/html",
            "utf-8",
            200,
            "OK",
            mapOf("Cache-Control" to "no-store"),
            ByteArrayInputStream(injected.toByteArray(Charsets.UTF_8))
        )
    }

    private fun serveAssetOrDisk(relPath: String): WebResourceResponse {
        val clean = relPath.replace("..", "").trimStart('/')
        val mime = guessMimeType(clean)

        // 1. 优先返回本地缓存的航司图标 / 缓存 JSON
        if (clean.startsWith("data/airlines/")) {
            val name = clean.removePrefix("data/airlines/")
            val diskLogo = File(settings.airlinesDir(), name)
            if (diskLogo.isFile) {
                return okStreamResponse(mime, FileInputStream(diskLogo))
            }
        } else if (clean.startsWith("data/cache/")) {
            val name = clean.removePrefix("data/cache/")
            val diskCache = File(settings.cacheDir(), name)
            if (diskCache.isFile) {
                return okStreamResponse(mime, FileInputStream(diskCache))
            }
        }

        // 2. 回退 APK 内置 assets
        val assetStream = runCatching { assets.open(clean) }.getOrNull()
        if (assetStream != null) {
            return okStreamResponse(mime, assetStream)
        }

        return WebResourceResponse(
            "text/plain",
            "utf-8",
            404,
            "Not Found",
            mapOf("Cache-Control" to "no-store"),
            ByteArrayInputStream(ByteArray(0))
        )
    }

    private fun okStreamResponse(mime: String, stream: InputStream): WebResourceResponse {
        val encoding = if (mime.startsWith("text/") || mime.contains("javascript") || mime.contains("json") || mime.contains("svg")) {
            "utf-8"
        } else {
            null
        }
        return WebResourceResponse(
            mime,
            encoding,
            200,
            "OK",
            mapOf("Cache-Control" to "no-cache"),
            stream
        )
    }

    private fun guessMimeType(path: String): String {
        val lower = path.lowercase()
        return when {
            lower.endsWith(".html") -> "text/html"
            lower.endsWith(".css") -> "text/css"
            lower.endsWith(".js") -> "application/javascript"
            lower.endsWith(".json") -> "application/json"
            lower.endsWith(".png") -> "image/png"
            lower.endsWith(".jpg") || lower.endsWith(".jpeg") -> "image/jpeg"
            lower.endsWith(".svg") -> "image/svg+xml"
            lower.endsWith(".webp") -> "image/webp"
            lower.endsWith(".woff2") -> "font/woff2"
            else -> "application/octet-stream"
        }
    }

    private fun buildBootShimJs(): String {
        val logosArr = JSONArray(settings.listLocalAirlineCodes()).toString()
        val savedJson = settings.getRawSettingsJson()
        val wsObj = JSONObject().apply {
            put("x", 0)
            put("y", 0)
            put("width", resources.displayMetrics.widthPixels)
            put("height", resources.displayMetrics.heightPixels)
            put("opacity", 1.0)
            put("layer", "normal")
            put("locked", true)
            put("fullscreen", isFullscreen)
            put("showInTaskbar", false)
            put("autoStart", false)
            put("displayMode", "widget")
            put("appVersion", UpdateManager.currentVersion())
            put("autoCheckUpdates", settings.autoCheckUpdates)
            put("skippedUpdateVersion", settings.skippedUpdateVersion)
            put("platform", "android")
        }

        return """
        window.FIDS_IS_DESKTOP_HOST = true;
        window.FIDS_PLATFORM = "android";
        window.FIDS_LOCAL_AIRLINE_LOGOS = $logosArr;
        window.FIDS_SAVED_SETTINGS = $savedJson;
        window.FIDS_WINDOW_STATE = $wsObj;
        (function() {
          const listeners = [];
          window.chrome = window.chrome || {};
          window.chrome.webview = {
            postMessage(payload) {
              const str = typeof payload === "string" ? payload : JSON.stringify(payload);
              if (window.AndroidFidsHost && window.AndroidFidsHost.postMessage) {
                window.AndroidFidsHost.postMessage(str);
              }
            },
            addEventListener(type, fn) {
              if (type === "message" && typeof fn === "function") listeners.push(fn);
            },
            removeEventListener(type, fn) {
              const i = listeners.indexOf(fn);
              if (i >= 0) listeners.splice(i, 1);
            }
          };
          window.__fidsDeliverHostMessage = function(payload) {
            const ev = { data: payload };
            for (let i = 0; i < listeners.length; i++) {
              try { listeners[i](ev); } catch (_) {}
            }
          };
        })();
        """.trimIndent()
    }

    private fun sendToWeb(obj: JSONObject) {
        val json = obj.toString()
        runOnUiThread {
            webView.evaluateJavascript(
                "window.__fidsDeliverHostMessage && window.__fidsDeliverHostMessage($json);",
                null
            )
        }
    }

    inner class AndroidWebBridge {
        @JavascriptInterface
        fun postMessage(raw: String) {
            val root = runCatching { JSONObject(raw) }.getOrNull() ?: return
            val type = root.optString("type")
            when (type) {
                "saveSettings" -> {
                    val incoming = root.optJSONObject("settings") ?: return
                    settings.mergeFromWebJson(incoming)
                    FlightRefreshWorker.schedulePeriodic(this@MainActivity)
                    FlightRefreshWorker.enqueueImmediate(this@MainActivity)
                }

                "fetchHkgFlights" -> {
                    val reqId = root.optString("reqId")
                    val date = root.optString("date")
                    val arrival = root.optBoolean("arrival", false)
                    val timeoutMs = root.optInt("timeoutMs", 15000).coerceIn(5000, 30000)
                    if (reqId.isBlank() || date.isBlank()) return
                    scope.launch(Dispatchers.IO) {
                        val url =
                            "https://www.hongkongairport.com/flightinfo-rest/rest/flights/past?date=$date&lang=zh_CN&cargo=false&arrival=$arrival"
                        val resp = nativeHttpFetch(url, timeoutMs)
                        sendToWeb(resp.put("type", "hkgFlightsResponse").put("reqId", reqId))
                    }
                }

                "fetchAirLabsFlights" -> {
                    val reqId = root.optString("reqId")
                    val paramName = root.optString("paramName")
                    val airport = root.optString("airport")
                    val apiKey = root.optString("apiKey")
                    val statusFilter = root.optString("status")
                    val timeoutMs = root.optInt("timeoutMs", 22000).coerceIn(5000, 35000)
                    if (reqId.isBlank() || paramName.isBlank() || airport.isBlank() || apiKey.isBlank()) return
                    scope.launch(Dispatchers.IO) {
                        var url = "https://airlabs.co/api/v9/schedules?$paramName=$airport&api_key=$apiKey"
                        if (statusFilter.isNotBlank()) url += "&status=$statusFilter"
                        val resp = nativeHttpFetch(url, timeoutMs)
                        sendToWeb(resp.put("type", "airLabsResponse").put("reqId", reqId))
                    }
                }

                "saveCache" -> {
                    val file = root.optString("file")
                    val payload = root.optString("payload")
                    if (Regex("^[A-Za-z0-9_-]{1,48}\\.json$").matches(file) && payload.length <= 2_000_000) {
                        scope.launch(Dispatchers.IO) {
                            runCatching {
                                File(settings.cacheDir(), file).writeText(payload, Charsets.UTF_8)
                            }
                        }
                    }
                }

                "cacheAirlineLogo" -> {
                    val code = root.optString("code").trim().uppercase()
                    if (Regex("^[A-Z0-9]{2,3}$").matches(code)) {
                        scope.launch(Dispatchers.IO) {
                            if (downloadAirlineLogo(code)) {
                                sendToWeb(JSONObject().put("type", "airlineLogoCached").put("code", code))
                            }
                        }
                    }
                }

                "checkForUpdates" -> {
                    val manual = root.optBoolean("manual", true)
                    scope.launch { runUpdateCheck(manual = manual) }
                }

                "startUpdateDownload" -> {
                    startUpdateDownload()
                }

                "cancelUpdateDownload" -> {
                    updateDownloadCancelled.set(true)
                    updateDownloadJob?.cancel()
                }

                "skipUpdateVersion" -> {
                    val v = root.optString("version")
                    if (v.isNotBlank()) settings.skippedUpdateVersion = v
                }

                "openExternalUrl" -> {
                    val url = root.optString("url")
                    if (url.startsWith("https://github.com/")) {
                        runOnUiThread {
                            runCatching { startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(url))) }
                        }
                    }
                }

                "toggleFullscreen" -> runOnUiThread { setFullscreenMode(!isFullscreen) }
                "exitFullscreen" -> runOnUiThread { setFullscreenMode(false) }
                "closeApp" -> runOnUiThread { finish() }
            }
        }
    }

    private fun nativeHttpFetch(urlStr: String, timeoutMs: Int): JSONObject {
        val res = JSONObject()
        val conn = (URL(urlStr).openConnection() as HttpURLConnection).apply {
            requestMethod = "GET"
            connectTimeout = timeoutMs
            readTimeout = timeoutMs
            instanceFollowRedirects = true
            setRequestProperty("Accept", "application/json")
            setRequestProperty("User-Agent", "BoardingDock-Android/1.0")
        }
        return try {
            val status = conn.responseCode
            val stream = if (status in 200..299) conn.inputStream else conn.errorStream
            val body = stream?.bufferedReader(Charsets.UTF_8)?.use { it.readText() } ?: ""
            res.put("ok", status in 200..299)
            res.put("status", status)
            res.put("body", body)
            res.put("error", if (status in 200..299) "" else "HTTP $status")
            res.put("timedOut", false)
        } catch (e: Exception) {
            val isTimeout = e is java.net.SocketTimeoutException
            res.put("ok", false)
            res.put("status", 0)
            res.put("body", "")
            res.put("error", e.message ?: "网络请求失败")
            res.put("timedOut", isTimeout)
        } finally {
            conn.disconnect()
        }
    }

    private fun downloadAirlineLogo(code: String): Boolean {
        val target = File(settings.airlinesDir(), "$code.png")
        if (target.isFile && target.length() > 100) return true
        val url = "https://pics.avs.io/48/48/$code.png"
        return runCatching {
            val conn = (URL(url).openConnection() as HttpURLConnection).apply {
                connectTimeout = 8000
                readTimeout = 8000
            }
            try {
                if (conn.responseCode !in 200..299) return false
                val bytes = conn.inputStream.use { it.readBytes() }
                if (bytes.size < 100) return false
                target.writeBytes(bytes)
                true
            } finally {
                conn.disconnect()
            }
        }.getOrDefault(false)
    }

    private suspend fun runUpdateCheck(manual: Boolean) {
        if (updateCheckInFlight) return
        updateCheckInFlight = true
        try {
            val info = withContext(Dispatchers.IO) {
                UpdateManager.checkForUpdate(settings.updateRepo)
            }
            latestUpdateInfo = info
            val skipped = !manual && info.hasUpdate &&
                info.latestVersion.equals(settings.skippedUpdateVersion, ignoreCase = true)
            val shouldPopup = info.hasUpdate && (manual || !skipped)

            sendToWeb(
                JSONObject().apply {
                    put("type", "updateCheckResult")
                    put("manual", manual)
                    put("ok", info.errorMessage.isEmpty())
                    put("currentVersion", info.currentVersion)
                    put("latestVersion", info.latestVersion)
                    put("hasUpdate", info.hasUpdate)
                    put("shouldPopup", shouldPopup)
                    put("releaseName", info.releaseName)
                    put("releaseNotes", info.releaseNotes)
                    put("publishedAt", info.publishedAt)
                    put("releaseUrl", info.releaseUrl)
                    put("downloadUrl", info.downloadUrl)
                    put("assetName", info.assetName)
                    put("assetSize", info.assetSize)
                    put("hasSha256", info.expectedSha256.isNotEmpty())
                    put("noReleaseYet", info.noReleaseYet)
                    put("error", info.errorMessage)
                }
            )
        } finally {
            updateCheckInFlight = false
        }
    }

    private fun startUpdateDownload() {
        val info = latestUpdateInfo
        if (info == null || !info.hasUpdate) {
            sendUpdateProgress("error", 0, 0, 0, 0.0, "请先检查更新后再下载", error = "请先检查更新后再下载")
            return
        }
        updateDownloadCancelled.set(false)
        updateDownloadJob?.cancel()
        updateDownloadJob = scope.launch(Dispatchers.IO) {
            try {
                val apkFile = UpdateManager.downloadApk(
                    context = this@MainActivity,
                    info = info,
                    isCancelled = { updateDownloadCancelled.get() },
                    onProgress = { p ->
                        sendUpdateProgress(p.stage, p.percent, p.downloadedBytes, p.totalBytes, p.speedBytesPerSec, p.message)
                    }
                )
                if (updateDownloadCancelled.get()) return@launch
                sendUpdateProgress("ready", 100, apkFile.length(), apkFile.length(), 0.0, "校验通过，正在调起系统安装器…")
                withContext(Dispatchers.Main) {
                    UpdateManager.installApk(this@MainActivity, apkFile)
                }
            } catch (_: InterruptedException) {
                sendUpdateProgress("cancelled", 0, 0, 0, 0.0, "已取消下载", cancelled = true)
            } catch (e: Exception) {
                val msg = e.message ?: "下载失败"
                sendUpdateProgress("error", 0, 0, 0, 0.0, msg, error = msg)
            }
        }
    }

    private fun sendUpdateProgress(
        stage: String,
        percent: Int,
        downloaded: Long,
        total: Long,
        speed: Double,
        message: String,
        done: Boolean = false,
        cancelled: Boolean = false,
        error: String = ""
    ) {
        sendToWeb(
            JSONObject().apply {
                put("type", "updateDownloadProgress")
                put("stage", stage)
                put("percent", percent)
                put("downloadedBytes", downloaded)
                put("totalBytes", total)
                put("speedBytesPerSec", speed)
                put("message", message)
                put("done", done)
                put("cancelled", cancelled)
                put("error", error)
            }
        )
    }

    private fun pinWidgetToHomeScreen() {
        val mgr = AppWidgetManager.getInstance(this)
        val provider = ComponentName(this, FlightWidgetProvider::class.java)
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O && mgr.isRequestPinAppWidgetSupported) {
            val ok = mgr.requestPinAppWidget(provider, null, null)
            if (ok) {
                Toast.makeText(this, "请在系统弹窗中点击「添加」将航班大屏放上桌面", Toast.LENGTH_LONG).show()
                return
            }
        }
        Toast.makeText(this, "请回到手机桌面长按空白处 → 小组件 → 选择「机场航班大屏」添加", Toast.LENGTH_LONG).show()
    }

    private fun showQuickWidgetSettingsDialog() {
        val dp = resources.displayMetrics.density
        val pad = (18 * dp).toInt()
        val container = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(pad, (12 * dp).toInt(), pad, (8 * dp).toInt())
        }

        fun label(text: String) = TextView(this).apply {
            this.text = text
            textSize = 13f
            setPadding(0, (10 * dp).toInt(), 0, (4 * dp).toInt())
        }

        val airportInput = EditText(this).apply {
            hint = "机场三字码（如 HKG / PEK / PVG / CAN）"
            setText(settings.airportCode)
            isSingleLine = true
        }
        val keyInput = EditText(this).apply {
            hint = "AirLabs API Key（香港 HKG 免 Key 留空即可）"
            setText(settings.apiKey)
            isSingleLine = true
        }

        val viewGroup = RadioGroup(this).apply { orientation = RadioGroup.HORIZONTAL }
        val rbDep = RadioButton(this).apply { text = "出港航班"; id = View.generateViewId() }
        val rbArr = RadioButton(this).apply { text = "进港航班"; id = View.generateViewId() }
        viewGroup.addView(rbDep)
        viewGroup.addView(rbArr)
        if (settings.defaultView == "arr") rbArr.isChecked = true else rbDep.isChecked = true

        val intervalGroup = RadioGroup(this).apply { orientation = RadioGroup.HORIZONTAL }
        val rb15 = RadioButton(this).apply { text = "15 分钟"; id = View.generateViewId() }
        val rb30 = RadioButton(this).apply { text = "30 分钟"; id = View.generateViewId() }
        val rb60 = RadioButton(this).apply { text = "60 分钟"; id = View.generateViewId() }
        intervalGroup.addView(rb15)
        intervalGroup.addView(rb30)
        intervalGroup.addView(rb60)
        when {
            settings.widgetRefreshMinutes <= 15 -> rb15.isChecked = true
            settings.widgetRefreshMinutes <= 30 -> rb30.isChecked = true
            else -> rb60.isChecked = true
        }

        container.addView(label("目标机场 IATA 三字码（HKG 免 Key 免费直连）"))
        container.addView(airportInput)
        container.addView(label("AirLabs API Key（仅非香港机场需要）"))
        container.addView(keyInput)
        container.addView(label("小组件默认视图"))
        container.addView(viewGroup)
        container.addView(label("桌面小组件后台自动刷新周期"))
        container.addView(intervalGroup)
        container.addView(
            TextView(this).apply {
                text = "提示：小米/OPPO/vivo/华为手机建议在「应用信息 → 省电策略」中设为无限制，可确保桌面定时刷新稳定；随时点击小组件右上角 ↻ 亦可立即刷新。"
                textSize = 11.5f
                setPadding(0, (10 * dp).toInt(), 0, 0)
            }
        )

        val scroll = ScrollView(this).apply { addView(container) }

        AlertDialog.Builder(this)
            .setTitle("桌面小组件设置（v${UpdateManager.currentVersion()}）")
            .setView(scroll)
            .setPositiveButton("保存并刷新小组件") { _, _ ->
                settings.airportCode = airportInput.text.toString().trim().uppercase().ifEmpty { "HKG" }
                settings.apiKey = keyInput.text.toString().trim()
                settings.defaultView = if (rbArr.isChecked) "arr" else "dep"
                settings.widgetRefreshMinutes = when {
                    rb60.isChecked -> 60
                    rb30.isChecked -> 30
                    else -> 15
                }
                FlightRefreshWorker.schedulePeriodic(this)
                FlightRefreshWorker.enqueueImmediate(this)
                webView.loadUrl(ENTRY_URL)
                Toast.makeText(this, "已保存，正在刷新桌面小组件与大屏", Toast.LENGTH_SHORT).show()
            }
            .setNeutralButton("检查软件更新") { _, _ ->
                Toast.makeText(this, "正在检查 GitHub 新版本…", Toast.LENGTH_SHORT).show()
                scope.launch { runUpdateCheck(manual = true) }
            }
            .setNegativeButton("应用权限/省电设置") { _, _ ->
                runCatching {
                    startActivity(
                        Intent(
                            Settings.ACTION_APPLICATION_DETAILS_SETTINGS,
                            Uri.parse("package:$packageName")
                        )
                    )
                }
            }
            .show()
    }

    private fun setFullscreenMode(enable: Boolean) {
        isFullscreen = enable
        topToolbar.visibility = if (enable) View.GONE else View.VISIBLE
        btnExitFullscreen.visibility = if (enable) View.VISIBLE else View.GONE
        val controller = WindowCompat.getInsetsController(window, window.decorView)
        if (enable) {
            controller.systemBarsBehavior =
                WindowInsetsControllerCompat.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
            controller.hide(WindowInsetsCompat.Type.systemBars())
        } else {
            controller.show(WindowInsetsCompat.Type.systemBars())
        }
    }
}

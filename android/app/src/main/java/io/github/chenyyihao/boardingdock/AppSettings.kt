package io.github.chenyyihao.boardingdock

import android.content.Context
import android.content.SharedPreferences
import org.json.JSONObject
import java.io.File

/**
 * 统一本地配置存储：
 * - 同时供原生桌面小组件（AppWidget）与 App 内 WebView 大屏共享
 * - 任一端修改机场、API Key 或视图后自动同步到另一端
 */
class AppSettings(context: Context) {
    private val appCtx = context.applicationContext
    private val prefs: SharedPreferences =
        appCtx.getSharedPreferences("boarding_dock_prefs", Context.MODE_PRIVATE)

    var airportCode: String
        get() = (prefs.getString("airportCode", "HKG") ?: "HKG").trim().uppercase().ifEmpty { "HKG" }
        set(value) {
            val clean = value.trim().uppercase().ifEmpty { "HKG" }
            prefs.edit().putString("airportCode", clean).apply()
            patchRawJson("airportCode", clean)
        }

    var defaultView: String
        get() = if (prefs.getString("defaultView", "dep") == "arr") "arr" else "dep"
        set(value) {
            val clean = if (value == "arr") "arr" else "dep"
            prefs.edit().putString("defaultView", clean).apply()
            patchRawJson("defaultView", clean)
        }

    var apiKey: String
        get() = (prefs.getString("apiKey", "") ?: "").trim()
        set(value) {
            val clean = value.trim()
            prefs.edit().putString("apiKey", clean).apply()
            patchRawJson("apiKey", clean)
        }

    var widgetRefreshMinutes: Int
        get() = prefs.getInt("widgetRefreshMinutes", 15).coerceIn(15, 120)
        set(value) {
            prefs.edit().putInt("widgetRefreshMinutes", value.coerceIn(15, 120)).apply()
        }

    var autoCheckUpdates: Boolean
        get() = prefs.getBoolean("autoCheckUpdates", true)
        set(value) {
            prefs.edit().putBoolean("autoCheckUpdates", value).apply()
            patchRawJson("autoCheckUpdates", value)
        }

    var skippedUpdateVersion: String
        get() = (prefs.getString("skippedUpdateVersion", "") ?: "").trim()
        set(value) {
            val clean = value.trim().removePrefix("v").removePrefix("V")
            prefs.edit().putString("skippedUpdateVersion", clean).apply()
            patchRawJson("skippedUpdateVersion", clean)
        }

    var updateRepo: String
        get() = (prefs.getString("updateRepo", UpdateManager.DEFAULT_REPO) ?: UpdateManager.DEFAULT_REPO)
            .trim().trim('/').ifEmpty { UpdateManager.DEFAULT_REPO }
        set(value) {
            val clean = value.trim().trim('/').ifEmpty { UpdateManager.DEFAULT_REPO }
            prefs.edit().putString("updateRepo", clean).apply()
            patchRawJson("updateRepo", clean)
        }

    fun getRawSettingsJson(): String {
        val raw = prefs.getString("rawSettingsJson", null)
        val obj = try {
            if (raw.isNullOrBlank()) JSONObject() else JSONObject(raw)
        } catch (_: Exception) {
            JSONObject()
        }
        obj.put("airportCode", airportCode)
        obj.put("defaultView", defaultView)
        obj.put("apiKey", apiKey)
        obj.put("autoCheckUpdates", autoCheckUpdates)
        obj.put("skippedUpdateVersion", skippedUpdateVersion)
        obj.put("updateRepo", updateRepo)
        return obj.toString()
    }

    fun mergeFromWebJson(jsonObj: JSONObject) {
        val current = try {
            val existing = prefs.getString("rawSettingsJson", null)
            if (existing.isNullOrBlank()) JSONObject() else JSONObject(existing)
        } catch (_: Exception) {
            JSONObject()
        }
        val keys = jsonObj.keys()
        while (keys.hasNext()) {
            val k = keys.next()
            current.put(k, jsonObj.get(k))
        }

        val editor = prefs.edit()
        editor.putString("rawSettingsJson", current.toString())
        if (current.has("airportCode")) {
            val code = current.optString("airportCode", "HKG").trim().uppercase().ifEmpty { "HKG" }
            editor.putString("airportCode", code)
        }
        if (current.has("defaultView")) {
            val v = if (current.optString("defaultView") == "arr") "arr" else "dep"
            editor.putString("defaultView", v)
        }
        if (current.has("apiKey")) {
            editor.putString("apiKey", current.optString("apiKey", "").trim())
        }
        if (current.has("autoCheckUpdates")) {
            editor.putBoolean("autoCheckUpdates", current.optBoolean("autoCheckUpdates", true))
        }
        if (current.has("skippedUpdateVersion")) {
            editor.putString("skippedUpdateVersion", current.optString("skippedUpdateVersion", "").trim())
        }
        if (current.has("updateRepo")) {
            val repo = current.optString("updateRepo", UpdateManager.DEFAULT_REPO).trim().trim('/')
            if (repo.isNotEmpty()) editor.putString("updateRepo", repo)
        }
        editor.apply()
    }

    private fun patchRawJson(key: String, value: Any) {
        val obj = try {
            val existing = prefs.getString("rawSettingsJson", null)
            if (existing.isNullOrBlank()) JSONObject() else JSONObject(existing)
        } catch (_: Exception) {
            JSONObject()
        }
        obj.put(key, value)
        prefs.edit().putString("rawSettingsJson", obj.toString()).apply()
    }

    fun cacheDir(): File = File(appCtx.filesDir, "cache").apply { mkdirs() }
    fun airlinesDir(): File = File(appCtx.filesDir, "airlines").apply { mkdirs() }
    fun updatesDir(): File = File(appCtx.filesDir, "updates").apply { mkdirs() }

    fun listLocalAirlineCodes(): List<String> {
        val codes = HashSet<String>()
        try {
            appCtx.assets.list("data/airlines")?.forEach { name ->
                if (name.lowercase().endsWith(".png")) {
                    val code = name.dropLast(4).uppercase()
                    if (code.isNotEmpty()) codes.add(code)
                }
            }
        } catch (_: Exception) {
        }
        airlinesDir().listFiles()?.forEach { f ->
            if (f.isFile && f.name.lowercase().endsWith(".png")) {
                val code = f.name.dropLast(4).uppercase()
                if (code.isNotEmpty()) codes.add(code)
            }
        }
        return codes.sorted()
    }
}

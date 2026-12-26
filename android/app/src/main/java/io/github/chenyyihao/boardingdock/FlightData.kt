package io.github.chenyyihao.boardingdock

import android.content.Context
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.util.LruCache
import org.json.JSONArray
import org.json.JSONObject
import java.io.File
import java.net.HttpURLConnection
import java.net.URL
import java.text.SimpleDateFormat
import java.util.Calendar
import java.util.Date
import java.util.Locale
import java.util.TimeZone

enum class FlightStatusKind {
    NORMAL,
    PREP,
    BOARDING,
    FINAL,
    CLOSED,
    DELAY,
    CANCEL,
    INFO
}

data class FlightItem(
    val scheduledTime: String,
    val flightNumber: String,
    val airlineCode: String,
    val cityName: String,
    val gate: String,
    val statusText: String,
    val statusKind: FlightStatusKind
)

data class WidgetSnapshot(
    val airportCode: String,
    val view: String,
    val updatedAt: String,
    val notice: String,
    val flights: List<FlightItem>
)

/**
 * 原生桌面小组件实时航班拉取与离线缓存引擎：
 * - 香港国际机场（HKG）直连香港机管局免费开放实时接口（0 Key、真实登机口与登机现况）
 * - 全球其他机场接入 AirLabs API v9（含本地 ICAO 登机现况演算与中文城市名映射）
 */
object FlightRepository {
    private const val MAX_WIDGET_ROWS = 44
    private const val CACHE_FILE_NAME = "widget_snapshot.json"

    private val logoCache = object : LruCache<String, Bitmap>(64) {}

    private val cityNames = mapOf(
        "HKG" to "香港", "MFM" to "澳门", "TPE" to "台北/桃园", "TSA" to "台北/松山", "KHH" to "高雄",
        "PEK" to "北京/首都", "PKX" to "北京/大兴", "PVG" to "上海/浦东", "SHA" to "上海/虹桥",
        "CAN" to "广州", "SZX" to "深圳", "TFU" to "成都/天府", "CTU" to "成都/双流",
        "CKG" to "重庆", "XIY" to "西安", "HGH" to "杭州", "NKG" to "南京", "WUH" to "武汉",
        "CSX" to "长沙", "KMG" to "昆明", "TAO" to "青岛", "XMN" to "厦门", "FOC" to "福州",
        "DLC" to "大连", "SHE" to "沈阳", "HRB" to "哈尔滨", "TSN" to "天津", "CGO" to "郑州",
        "HAK" to "海口", "SYX" to "三亚", "NNG" to "南宁", "KWE" to "贵阳", "URC" to "乌鲁木齐",
        "TYN" to "太原", "TNA" to "济南", "NGB" to "宁波", "WNZ" to "温州", "WUX" to "无锡",
        "NRT" to "东京/成田", "HND" to "东京/羽田", "KIX" to "大阪/关西", "NGO" to "名古屋",
        "FUK" to "福冈", "CTS" to "札幌", "OKA" to "冲绳",
        "ICN" to "首尔/仁川", "GMP" to "首尔/金浦", "PUS" to "釜山", "CJU" to "济州",
        "SIN" to "新加坡", "BKK" to "曼谷/素万那普", "DMK" to "曼谷/廊曼", "HKT" to "普吉",
        "CNX" to "清迈", "KUL" to "吉隆坡", "PEN" to "槟城", "BKI" to "亚庇",
        "MNL" to "马尼拉", "CEB" to "宿务", "SGN" to "胡志明市", "HAN" to "河内", "DAD" to "岘港",
        "CGK" to "雅加达", "DPS" to "巴厘岛", "SUB" to "泗水", "PNH" to "金边", "KTI" to "金边", "RGN" to "仰光",
        "SYD" to "悉尼", "MEL" to "墨尔本", "BNE" to "布里斯班", "PER" to "珀斯", "AKL" to "奥克兰",
        "LHR" to "伦敦/希思罗", "LGW" to "伦敦/盖特威克", "MAN" to "曼彻斯特",
        "CDG" to "巴黎/戴高乐", "FRA" to "法兰克福", "MUC" to "慕尼黑", "AMS" to "阿姆斯特丹",
        "ZRH" to "苏黎世", "MXP" to "米兰", "FCO" to "罗马", "MAD" to "马德里", "BCN" to "巴塞罗那",
        "ARN" to "斯德哥尔摩", "HEL" to "赫尔辛基", "IST" to "伊斯坦布尔", "SVO" to "莫斯科",
        "DXB" to "迪拜", "AUH" to "阿布扎比", "DOH" to "多哈", "RUH" to "利雅得", "DEL" to "德里", "BOM" to "孟买",
        "LAX" to "洛杉矶", "SFO" to "旧金山", "JFK" to "纽约/肯尼迪", "ORD" to "芝加哥",
        "SEA" to "西雅图", "BOS" to "波士顿", "DFW" to "达拉斯", "YVR" to "温哥华", "YYZ" to "多伦多"
    )

    fun airportLabel(code: String): String {
        val c = code.uppercase()
        return cityNames[c] ?: c
    }

    fun loadCachedSnapshot(context: Context): WidgetSnapshot {
        val settings = AppSettings(context)
        val file = File(settings.cacheDir(), CACHE_FILE_NAME)
        if (!file.exists()) {
            return WidgetSnapshot(settings.airportCode, settings.defaultView, "--:--", "", emptyList())
        }
        return try {
            val root = JSONObject(file.readText(Charsets.UTF_8))
            val arr = root.optJSONArray("flights") ?: JSONArray()
            val list = ArrayList<FlightItem>(arr.length())
            for (i in 0 until arr.length()) {
                val o = arr.optJSONObject(i) ?: continue
                val kind = runCatching {
                    FlightStatusKind.valueOf(o.optString("statusKind", "NORMAL"))
                }.getOrDefault(FlightStatusKind.NORMAL)
                list.add(
                    FlightItem(
                        scheduledTime = o.optString("scheduledTime", "--:--"),
                        flightNumber = o.optString("flightNumber", ""),
                        airlineCode = o.optString("airlineCode", ""),
                        cityName = o.optString("cityName", ""),
                        gate = o.optString("gate", "N/A"),
                        statusText = o.optString("statusText", "计划"),
                        statusKind = kind
                    )
                )
            }
            WidgetSnapshot(
                airportCode = root.optString("airportCode", settings.airportCode),
                view = root.optString("view", settings.defaultView),
                updatedAt = root.optString("updatedAt", "--:--"),
                notice = root.optString("notice", ""),
                flights = list
            )
        } catch (_: Exception) {
            WidgetSnapshot(settings.airportCode, settings.defaultView, "--:--", "", emptyList())
        }
    }

    private fun saveSnapshot(context: Context, snapshot: WidgetSnapshot) {
        try {
            val settings = AppSettings(context)
            val arr = JSONArray()
            snapshot.flights.forEach { f ->
                arr.put(
                    JSONObject().apply {
                        put("scheduledTime", f.scheduledTime)
                        put("flightNumber", f.flightNumber)
                        put("airlineCode", f.airlineCode)
                        put("cityName", f.cityName)
                        put("gate", f.gate)
                        put("statusText", f.statusText)
                        put("statusKind", f.statusKind.name)
                    }
                )
            }
            val root = JSONObject().apply {
                put("airportCode", snapshot.airportCode)
                put("view", snapshot.view)
                put("updatedAt", snapshot.updatedAt)
                put("notice", snapshot.notice)
                put("flights", arr)
            }
            val target = File(settings.cacheDir(), CACHE_FILE_NAME)
            val tmp = File(settings.cacheDir(), "$CACHE_FILE_NAME.tmp")
            tmp.writeText(root.toString(), Charsets.UTF_8)
            tmp.renameTo(target)
        } catch (_: Exception) {
        }
    }

    fun fetchAndCache(context: Context): WidgetSnapshot {
        val settings = AppSettings(context)
        val code = settings.airportCode
        val view = settings.defaultView
        val nowStr = SimpleDateFormat("HH:mm", Locale.US).format(Date())

        return try {
            val flights = if (code == "HKG") {
                fetchHkgFlights(isArrival = view == "arr")
            } else {
                val key = settings.apiKey
                if (key.isBlank()) {
                    val empty = WidgetSnapshot(
                        airportCode = code,
                        view = view,
                        updatedAt = nowStr,
                        notice = "查看 $code 需在设置中填入免费 AirLabs Key，或切换为 HKG 免 Key 实时源",
                        flights = emptyList()
                    )
                    saveSnapshot(context, empty)
                    return empty
                }
                fetchAirLabsFlights(airportCode = code, isArrival = view == "arr", apiKey = key)
            }

            val notice = if (flights.isEmpty()) "当前时段暂无可展示航班" else ""
            val snap = WidgetSnapshot(code, view, nowStr, notice, flights.take(MAX_WIDGET_ROWS))
            saveSnapshot(context, snap)
            snap
        } catch (e: Exception) {
            val prev = loadCachedSnapshot(context)
            if (prev.airportCode == code && prev.view == view && prev.flights.isNotEmpty()) {
                prev
            } else {
                val errSnap = WidgetSnapshot(
                    airportCode = code,
                    view = view,
                    updatedAt = nowStr,
                    notice = "拉取失败：${e.message ?: "请检查网络"}",
                    flights = emptyList()
                )
                saveSnapshot(context, errSnap)
                errSnap
            }
        }
    }

    private fun fetchHkgFlights(isArrival: Boolean): List<FlightItem> {
        val tz = TimeZone.getTimeZone("Asia/Hong_Kong")
        val dateFmt = SimpleDateFormat("yyyy-MM-dd", Locale.US).apply { timeZone = tz }
        val nowCal = Calendar.getInstance(tz)
        val today = dateFmt.format(nowCal.time)
        val nowMins = nowCal.get(Calendar.HOUR_OF_DAY) * 60 + nowCal.get(Calendar.MINUTE)

        val urlStr =
            "https://www.hongkongairport.com/flightinfo-rest/rest/flights/past?date=$today&lang=zh_CN&cargo=false&arrival=$isArrival"
        val body = httpGet(urlStr, timeoutMs = 14000)
        val daysArr = JSONArray(body)

        val results = ArrayList<Pair<Int, FlightItem>>()
        for (dIdx in 0 until daysArr.length()) {
            val dayObj = daysArr.optJSONObject(dIdx) ?: continue
            val dayDate = dayObj.optString("date", today)
            val dayOffsetMins = if (dayDate > today) 1440 else if (dayDate < today) -1440 else 0
            val list = dayObj.optJSONArray("list") ?: continue

            for (i in 0 until list.length()) {
                val row = list.optJSONObject(i) ?: continue
                val timeStr = row.optString("time", "").trim()
                val mins = parseHmToMinutes(timeStr) ?: continue
                val relMins = (mins + dayOffsetMins) - nowMins

                val rawStatus = row.optString("status", "").trim()
                val statusLower = rawStatus.lowercase()
                val isCompleted = rawStatus.contains("已起飞") || rawStatus.contains("已離港") ||
                    rawStatus.contains("已抵港") || rawStatus.contains("已着陆") ||
                    statusLower.contains("dep ") || statusLower.contains("at gate")

                if (isCompleted && relMins < -10) continue
                if (relMins < -25 || relMins > 720) continue

                val flightsArr = row.optJSONArray("flight") ?: continue
                val firstFlight = flightsArr.optJSONObject(0) ?: continue
                val fltNo = firstFlight.optString("no", "").trim()
                val iataPrefix = fltNo.split(" ", limit = 2).firstOrNull()?.trim()?.uppercase().orEmpty()
                val airline = if (iataPrefix.length == 2) {
                    iataPrefix
                } else {
                    firstFlight.optString("airline", "").trim().uppercase()
                }

                val destArr = if (isArrival) row.optJSONArray("origin") else row.optJSONArray("destination")
                val destCode = destArr?.optString(0, "")?.trim()?.uppercase() ?: ""
                val city = cityNames[destCode] ?: destCode.ifEmpty { "--" }

                val gateRaw = if (isArrival) {
                    row.optString("baggage", "").trim().ifEmpty { row.optString("stand", "").trim() }
                } else {
                    row.optString("gate", "").trim()
                }
                val gate = gateRaw.ifEmpty { "N/A" }

                val (stText, stKind) = normalizeStatus(rawStatus, relMins, isArrival)
                results.add(
                    (mins + dayOffsetMins) to FlightItem(
                        scheduledTime = timeStr,
                        flightNumber = fltNo,
                        airlineCode = airline,
                        cityName = city,
                        gate = gate,
                        statusText = stText,
                        statusKind = stKind
                    )
                )
            }
        }

        return results.sortedBy { it.first }.map { it.second }
    }

    private fun fetchAirLabsFlights(airportCode: String, isArrival: Boolean, apiKey: String): List<FlightItem> {
        val param = if (isArrival) "arr_iata" else "dep_iata"
        val urlStr = "https://airlabs.co/api/v9/schedules?$param=$airportCode&api_key=$apiKey"
        val body = httpGet(urlStr, timeoutMs = 18000)
        val root = JSONObject(body)
        if (root.has("error")) {
            val errObj = root.optJSONObject("error")
            throw IllegalStateException(errObj?.optString("message") ?: "AirLabs API 返回错误")
        }

        val respArr = root.optJSONArray("response") ?: JSONArray()
        val nowMs = System.currentTimeMillis()
        val parseFmt = SimpleDateFormat("yyyy-MM-dd HH:mm", Locale.US)

        val results = ArrayList<Pair<Long, FlightItem>>()
        for (i in 0 until respArr.length()) {
            val o = respArr.optJSONObject(i) ?: continue
            val fltNo = o.optString("flight_iata", "").trim().ifEmpty {
                o.optString("flight_icao", "").trim()
            }
            if (fltNo.isEmpty()) continue

            val timeFull = if (isArrival) o.optString("arr_time", "") else o.optString("dep_time", "")
            val estFull = if (isArrival) o.optString("arr_estimated", "") else o.optString("dep_estimated", "")
            val hm = extractHm(timeFull)
            if (hm == "--:--") continue

            val tsMs = runCatching { parseFmt.parse(timeFull)?.time }.getOrNull() ?: nowMs
            val diffMins = ((tsMs - nowMs) / 60_000L).toInt()
            if (diffMins < -20 || diffMins > 720) continue

            val airline = o.optString("airline_iata", "").trim().uppercase().ifEmpty {
                fltNo.takeWhile { it.isLetter() }.uppercase()
            }
            val otherIata = (if (isArrival) o.optString("dep_iata", "") else o.optString("arr_iata", ""))
                .trim().uppercase()
            val city = cityNames[otherIata] ?: otherIata.ifEmpty { "--" }

            val gateRaw = if (isArrival) {
                o.optString("arr_baggage", "").trim().ifEmpty { o.optString("arr_gate", "").trim() }
            } else {
                o.optString("dep_gate", "").trim()
            }
            val gate = gateRaw.ifEmpty { "N/A" }

            val rawStatus = o.optString("status", "").trim().lowercase()
            val delayedMins = o.optInt("delayed", 0)
            val estHm = extractHm(estFull)

            val (stText, stKind) = when {
                rawStatus == "cancelled" -> "取消" to FlightStatusKind.CANCEL
                rawStatus == "landed" -> "已抵达" to FlightStatusKind.INFO
                rawStatus == "active" -> (if (isArrival) "飞行中" else "已起飞") to FlightStatusKind.INFO
                delayedMins >= 15 -> "延误" to FlightStatusKind.DELAY
                !isArrival && diffMins in 1..10 -> "登机关闭" to FlightStatusKind.CLOSED
                !isArrival && diffMins in 11..20 -> "最后召集" to FlightStatusKind.FINAL
                !isArrival && diffMins in 21..40 -> "正在登机" to FlightStatusKind.BOARDING
                !isArrival && diffMins in 41..55 -> "准备登机" to FlightStatusKind.PREP
                estHm != "--:--" && estHm != hm -> "预计 $estHm" to FlightStatusKind.DELAY
                else -> "计划" to FlightStatusKind.NORMAL
            }

            results.add(
                tsMs to FlightItem(
                    scheduledTime = hm,
                    flightNumber = fltNo,
                    airlineCode = airline,
                    cityName = city,
                    gate = gate,
                    statusText = stText,
                    statusKind = stKind
                )
            )
        }

        return results.sortedBy { it.first }.map { it.second }
    }

    private fun normalizeStatus(raw: String, relMins: Int, isArrival: Boolean): Pair<String, FlightStatusKind> {
        val s = raw.trim()
        val lower = s.lowercase()
        return when {
            s.contains("取消") || lower.contains("cancel") -> "取消" to FlightStatusKind.CANCEL
            s.contains("最后召集") || s.contains("最後召集") || lower.contains("final") -> "最后召集" to FlightStatusKind.FINAL
            s.contains("正在登机") || s.contains("登机中") || s.contains("登機") || lower.contains("boarding") ->
                if (s.contains("关闭") || s.contains("關閉") || lower.contains("closed")) {
                    "登机关闭" to FlightStatusKind.CLOSED
                } else {
                    "正在登机" to FlightStatusKind.BOARDING
                }
            s.contains("延误") || s.contains("延誤") || lower.contains("delay") -> "延误" to FlightStatusKind.DELAY
            s.contains("已起飞") || s.contains("已離港") || lower.startsWith("dep ") -> "已起飞" to FlightStatusKind.INFO
            s.contains("已抵港") || s.contains("已着陆") || lower.contains("landed") || lower.contains("at gate") ->
                "已抵达" to FlightStatusKind.INFO
            s.isNotEmpty() -> {
                val compact = s.replace("预计 ", "预计").take(8)
                compact to (if (s.contains("预计") || lower.contains("est")) FlightStatusKind.PREP else FlightStatusKind.NORMAL)
            }
            !isArrival && relMins in 11..35 -> "正在登机" to FlightStatusKind.BOARDING
            else -> "计划" to FlightStatusKind.NORMAL
        }
    }

    private fun parseHmToMinutes(hm: String): Int? {
        val parts = hm.split(":")
        if (parts.size != 2) return null
        val h = parts[0].toIntOrNull() ?: return null
        val m = parts[1].toIntOrNull() ?: return null
        return h * 60 + m
    }

    private fun extractHm(dateTime: String): String {
        val idx = dateTime.indexOf(' ')
        val timePart = if (idx >= 0) dateTime.substring(idx + 1) else dateTime
        return if (timePart.length >= 5 && timePart[2] == ':') timePart.substring(0, 5) else "--:--"
    }

    fun httpGet(urlStr: String, timeoutMs: Int = 15000): String {
        val conn = (URL(urlStr).openConnection() as HttpURLConnection).apply {
            requestMethod = "GET"
            connectTimeout = timeoutMs
            readTimeout = timeoutMs
            instanceFollowRedirects = true
            setRequestProperty("Accept", "application/json")
            setRequestProperty("User-Agent", "BoardingDock-Android/1.0")
        }
        return try {
            val code = conn.responseCode
            val stream = if (code in 200..299) conn.inputStream else conn.errorStream
            val text = stream?.bufferedReader(Charsets.UTF_8)?.use { it.readText() } ?: ""
            if (code !in 200..299) {
                throw IllegalStateException("HTTP $code")
            }
            text
        } finally {
            conn.disconnect()
        }
    }

    /**
     * 安全加载并缩放到 48×48 的航司图标 Bitmap（防止 RemoteViews 超出系统位图内存上限）
     */
    fun loadAirlineLogoBitmap(context: Context, airlineCode: String): Bitmap? {
        val code = airlineCode.trim().uppercase()
        if (code.isEmpty()) return null
        logoCache.get(code)?.let { return it }

        val appCtx = context.applicationContext
        val opts = BitmapFactory.Options().apply {
            inPreferredConfig = Bitmap.Config.ARGB_8888
        }

        val rawBmp: Bitmap? = runCatching {
            val diskFile = File(AppSettings(appCtx).airlinesDir(), "$code.png")
            if (diskFile.exists()) {
                BitmapFactory.decodeFile(diskFile.absolutePath, opts)
            } else {
                appCtx.assets.open("data/airlines/$code.png").use {
                    BitmapFactory.decodeStream(it, null, opts)
                }
            }
        }.getOrNull()

        if (rawBmp == null) return null
        val scaled = if (rawBmp.width > 48 || rawBmp.height > 48) {
            Bitmap.createScaledBitmap(rawBmp, 48, 48, true).also {
                if (it !== rawBmp) rawBmp.recycle()
            }
        } else {
            rawBmp
        }
        logoCache.put(code, scaled)
        return scaled
    }
}

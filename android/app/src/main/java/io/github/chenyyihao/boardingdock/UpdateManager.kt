package io.github.chenyyihao.boardingdock

import android.content.Context
import android.content.Intent
import android.net.Uri
import android.os.Build
import android.provider.Settings
import androidx.core.content.FileProvider
import org.json.JSONObject
import java.io.File
import java.io.FileOutputStream
import java.net.HttpURLConnection
import java.net.URL
import java.security.MessageDigest
import java.util.Locale

data class AndroidUpdateInfo(
    val currentVersion: String,
    val latestVersion: String,
    val hasUpdate: Boolean,
    val releaseName: String,
    val releaseNotes: String,
    val publishedAt: String,
    val releaseUrl: String,
    val downloadUrl: String,
    val assetName: String,
    val assetSize: Long,
    val expectedSha256: String,
    val noReleaseYet: Boolean = false,
    val errorMessage: String = ""
)

data class AndroidUpdateProgress(
    val stage: String,
    val percent: Int,
    val downloadedBytes: Long,
    val totalBytes: Long,
    val speedBytesPerSec: Double,
    val message: String
)

/**
 * 基于 GitHub Releases 的 Android APK 应用内自更新服务：
 * - 自动匹配最新正式 Release 中的 .apk 安装包与 SHA-256 校验码
 * - 应用内流式下载并校验完整度，校验通过后通过 FileProvider 拉起系统安装器无损升级
 */
object UpdateManager {
    const val DEFAULT_REPO = "chenyyihao/boarding-dock"

    fun currentVersion(): String = normalizeVersion(BuildConfig.VERSION_NAME)

    fun normalizeVersion(raw: String?): String {
        val s = raw?.trim()?.trimStart('v', 'V')?.trim().orEmpty()
        return s.ifEmpty { "0.0.0" }
    }

    fun isNewer(candidate: String?, than: String?): Boolean = compareVersions(candidate, than) > 0

    fun compareVersions(rawA: String?, rawB: String?): Int {
        val (numsA, preA) = parseSemVer(rawA)
        val (numsB, preB) = parseSemVer(rawB)
        val len = maxOf(numsA.size, numsB.size)
        for (i in 0 until len) {
            val va = if (i < numsA.size) numsA[i] else 0
            val vb = if (i < numsB.size) numsB[i] else 0
            if (va != vb) return if (va < vb) -1 else 1
        }
        if (preA.isEmpty() && preB.isEmpty()) return 0
        if (preA.isEmpty()) return 1
        if (preB.isEmpty()) return -1
        return preA.compareTo(preB, ignoreCase = true)
    }

    private fun parseSemVer(raw: String?): Pair<IntArray, String> {
        var s = normalizeVersion(raw)
        val plus = s.indexOf('+')
        if (plus >= 0) s = s.substring(0, plus)
        var pre = ""
        val dash = s.indexOf('-')
        if (dash >= 0) {
            pre = s.substring(dash + 1).trim()
            s = s.substring(0, dash)
        }
        val parts = s.split(".")
        val nums = IntArray(maxOf(3, parts.size))
        for (i in parts.indices) {
            val digits = parts[i].takeWhile { it.isDigit() }
            nums[i] = digits.toIntOrNull() ?: 0
        }
        return nums to pre
    }

    fun checkForUpdate(repoOverride: String? = null): AndroidUpdateInfo {
        val current = currentVersion()
        val repo = repoOverride?.trim()?.trim('/')?.ifEmpty { DEFAULT_REPO } ?: DEFAULT_REPO
        val fallbackUrl = "https://github.com/$repo/releases/latest"
        val apiUrl = "https://api.github.com/repos/$repo/releases/latest"

        return try {
            val conn = (URL(apiUrl).openConnection() as HttpURLConnection).apply {
                requestMethod = "GET"
                connectTimeout = 10_000
                readTimeout = 12_000
                setRequestProperty("Accept", "application/vnd.github+json")
                setRequestProperty("User-Agent", "BoardingDock-Android-Updater/1.0")
            }
            val code = conn.responseCode
            val body = try {
                val stream = if (code in 200..299) conn.inputStream else conn.errorStream
                stream?.bufferedReader(Charsets.UTF_8)?.use { it.readText() } ?: ""
            } finally {
                conn.disconnect()
            }

            if (code == 404) {
                return AndroidUpdateInfo(
                    currentVersion = current, latestVersion = current, hasUpdate = false,
                    releaseName = "v$current", releaseNotes = "", publishedAt = "",
                    releaseUrl = fallbackUrl, downloadUrl = "", assetName = "", assetSize = 0L,
                    expectedSha256 = "", noReleaseYet = true
                )
            }
            if (code == 403 || code == 429) {
                return makeError(current, fallbackUrl, "GitHub 接口请求过于频繁，请稍后重试。")
            }
            if (code !in 200..299) {
                return makeError(current, fallbackUrl, "更新服务器返回异常状态码 $code")
            }

            val obj = JSONObject(body)
            val isDraft = obj.optBoolean("draft", false)
            val isPre = obj.optBoolean("prerelease", false)
            val latest = normalizeVersion(obj.optString("tag_name"))
            val rawName = obj.optString("name").trim()
            val releaseName = rawName.ifEmpty { "v$latest" }
            val notes = obj.optString("body", "")
            val pubAt = obj.optString("published_at", "")
            val htmlUrl = obj.optString("html_url", fallbackUrl).ifEmpty { fallbackUrl }

            var bestUrl = ""
            var bestName = ""
            var bestSize = 0L
            var bestScore = -1
            var shaAssetUrl = ""
            var shaAssetSize = 0L

            val assets = obj.optJSONArray("assets")
            if (assets != null) {
                for (i in 0 until assets.length()) {
                    val a = assets.optJSONObject(i) ?: continue
                    val name = a.optString("name")
                    val dl = a.optString("browser_download_url")
                    val size = a.optLong("size", 0L)
                    if (name.isEmpty() || dl.isEmpty()) continue
                    val lower = name.lowercase(Locale.ROOT)
                    if (lower.endsWith(".apk")) {
                        val score = when {
                            lower.contains("android") || lower.contains("boarding") -> 3
                            else -> 1
                        }
                        if (score > bestScore) {
                            bestScore = score
                            bestUrl = dl
                            bestName = name
                            bestSize = size
                        }
                    } else if (lower.contains("sha256") && (lower.endsWith(".txt") || lower.endsWith(".sha256"))) {
                        if (lower.contains("android") || shaAssetUrl.isEmpty()) {
                            shaAssetUrl = dl
                            shaAssetSize = size
                        }
                    }
                }
            }

            var expectedSha = extractSha256(notes, bestName)
            if (expectedSha.isEmpty() && shaAssetUrl.isNotEmpty() && shaAssetSize in 1..32_768) {
                val shaText = runCatching { FlightRepository.httpGet(shaAssetUrl, 8_000) }.getOrDefault("")
                expectedSha = extractSha256(shaText, bestName)
            }

            val hasUpdate = !isDraft && !isPre && isNewer(latest, current)
            AndroidUpdateInfo(
                currentVersion = current,
                latestVersion = latest,
                hasUpdate = hasUpdate,
                releaseName = releaseName,
                releaseNotes = notes,
                publishedAt = pubAt,
                releaseUrl = htmlUrl,
                downloadUrl = bestUrl,
                assetName = bestName,
                assetSize = bestSize,
                expectedSha256 = expectedSha
            )
        } catch (e: Exception) {
            makeError(current, fallbackUrl, "检查更新失败：${e.message ?: "请检查网络"}")
        }
    }

    fun downloadApk(
        context: Context,
        info: AndroidUpdateInfo,
        isCancelled: () -> Boolean,
        onProgress: (AndroidUpdateProgress) -> Unit
    ): File {
        if (info.downloadUrl.isBlank() || !info.downloadUrl.startsWith("https://")) {
            throw IllegalStateException("该版本暂未上传 Android .apk 安装包，请点击「查看发布页」查看。")
        }

        val updatesDir = AppSettings(context).updatesDir()
        val safeName = info.assetName.ifBlank { "BoardingDock_Android_v${info.latestVersion}.apk" }
            .replace(Regex("[^A-Za-z0-9._-]"), "_")
        val finalFile = File(updatesDir, safeName)
        val tempFile = File(updatesDir, "$safeName.downloading")
        if (tempFile.exists()) tempFile.delete()

        onProgress(
            AndroidUpdateProgress("connecting", 0, 0L, info.assetSize, 0.0, "正在连接下载服务器…")
        )

        val conn = (URL(info.downloadUrl).openConnection() as HttpURLConnection).apply {
            requestMethod = "GET"
            connectTimeout = 15_000
            readTimeout = 30_000
            instanceFollowRedirects = true
            setRequestProperty("User-Agent", "BoardingDock-Android-Updater/1.0")
        }

        try {
            val code = conn.responseCode
            if (code !in 200..299) {
                throw IllegalStateException("下载失败（HTTP $code）")
            }

            val total = if (conn.contentLengthLong > 0) conn.contentLengthLong else info.assetSize
            val digest = MessageDigest.getInstance("SHA-256")
            var downloaded = 0L
            val startMs = System.currentTimeMillis()
            var lastReportMs = 0L

            conn.inputStream.use { input ->
                FileOutputStream(tempFile).use { output ->
                    val buf = ByteArray(16 * 1024)
                    while (true) {
                        if (isCancelled()) throw InterruptedException("已取消下载")
                        val n = input.read(buf)
                        if (n <= 0) break
                        output.write(buf, 0, n)
                        digest.update(buf, 0, n)
                        downloaded += n

                        val now = System.currentTimeMillis()
                        if (now - lastReportMs >= 120 || (total > 0 && downloaded >= total)) {
                            lastReportMs = now
                            val pct = if (total > 0) ((downloaded * 100.0) / total).toInt().coerceIn(0, 99) else 0
                            val elapsedSec = ((now - startMs) / 1000.0).coerceAtLeast(0.1)
                            onProgress(
                                AndroidUpdateProgress(
                                    stage = "downloading",
                                    percent = pct,
                                    downloadedBytes = downloaded,
                                    totalBytes = total,
                                    speedBytesPerSec = downloaded / elapsedSec,
                                    message = "正在下载安装包 v${info.latestVersion}…"
                                )
                            )
                        }
                    }
                }
            }

            onProgress(AndroidUpdateProgress("verifying", 99, downloaded, total, 0.0, "正在校验 APK 完整性…"))

            if (tempFile.length() < 65_536L) {
                throw IllegalStateException("下载的 APK 文件体积异常，请重试。")
            }
            if (info.expectedSha256.isNotBlank()) {
                val actualSha = digest.digest().joinToString("") { "%02x".format(it) }
                if (!actualSha.equals(info.expectedSha256.trim(), ignoreCase = true)) {
                    throw IllegalStateException("APK SHA-256 校验未通过，文件已自动清理。")
                }
            }

            if (finalFile.exists()) finalFile.delete()
            if (!tempFile.renameTo(finalFile)) {
                tempFile.copyTo(finalFile, overwrite = true)
                tempFile.delete()
            }
            return finalFile
        } catch (e: Exception) {
            runCatching { if (tempFile.exists()) tempFile.delete() }
            throw e
        } finally {
            conn.disconnect()
        }
    }

    fun installApk(context: Context, apkFile: File) {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O &&
            !context.packageManager.canRequestPackageInstalls()
        ) {
            val permIntent = Intent(
                Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES,
                Uri.parse("package:${context.packageName}")
            ).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
            context.startActivity(permIntent)
            return
        }

        val uri = FileProvider.getUriForFile(context, "${context.packageName}.fileprovider", apkFile)
        val intent = Intent(Intent.ACTION_VIEW).apply {
            setDataAndType(uri, "application/vnd.android.package-archive")
            addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
            addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        }
        context.startActivity(intent)
    }

    private fun extractSha256(text: String, targetFileName: String): String {
        if (text.isBlank()) return ""
        val hexRe = Regex("""\b([0-9a-fA-F]{64})\b""")
        val lines = text.lines()
        if (targetFileName.isNotBlank()) {
            for (line in lines) {
                if (line.contains(targetFileName, ignoreCase = true)) {
                    val m = hexRe.find(line)
                    if (m != null) return m.groupValues[1].lowercase(Locale.ROOT)
                }
            }
        }
        val nonEmpty = lines.filter { it.isNotBlank() }
        if (nonEmpty.size <= 3) {
            val m = hexRe.find(text)
            if (m != null) return m.groupValues[1].lowercase(Locale.ROOT)
        }
        return ""
    }

    private fun makeError(current: String, releaseUrl: String, message: String): AndroidUpdateInfo =
        AndroidUpdateInfo(
            currentVersion = current, latestVersion = current, hasUpdate = false,
            releaseName = "", releaseNotes = "", publishedAt = "",
            releaseUrl = releaseUrl, downloadUrl = "", assetName = "", assetSize = 0L,
            expectedSha256 = "", noReleaseYet = false, errorMessage = message
        )
}

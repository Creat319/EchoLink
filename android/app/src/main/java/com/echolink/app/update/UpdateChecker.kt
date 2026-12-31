package com.echolink.app.update

import java.net.HttpURLConnection
import java.net.URL
import org.json.JSONObject

/**
 * 版本自检。查一个极简的版本接口，把服务端版本和本地版本比较，供 UI 提示"有新版本"。
 *
 * 只做**提示 + 打开下载页**，不自动下载、不自动安装：更新包是 APK，
 * 静默安装要么做不到、要么需要危险权限，都会把更新通道变成攻击面。
 *
 * 接口是 HTTP（非 HTTPS），所以只能当"提示"，绝不能作为安全边界：
 * 被中间人改返回值的后果是"弹一个假的下载提示"，而下载页同样走浏览器，用户仍能看到域名。
 */
object UpdateChecker {

    /** 版本接口。key 公开在客户端里，只算粗粒度防扫描，不是机密。 */
    const val ENDPOINT =
        "http://carovo.shop/api/version.php?format=json&key=ae5d71d171e39cc04defc29293506fc0"

    /**
     * 版本接口开关。当前**保持开启**：版本接口仍然正常。
     *
     * 将来版本接口也停掉时改成 false：不再发请求，也不会让用户白等超时。
     */
    const val VERSION_CHECK_ENABLED = true

        /** 新服务器上的 APK 直链（80 端口）。 */
        const val ANDROID_DOWNLOAD_URL = "http://119.29.52.92/dl/android"

        /** 新服务器上的 Windows 安装包直链（80 端口），给手机端引导里的电脑端下载按钮用。 */
        const val WINDOWS_DOWNLOAD_URL = "http://119.29.52.92/dl/windows"

    data class Result(
        val latestVersion: String,
        val isNewer: Boolean,
        /** 服务端随版本号返回的「更新内容」；旧服务端没有 notes 字段时为空串。 */
        val notes: String = "",
    )

    /**
     * 同步查询（调用方负责放到 IO 线程）。任何失败返回 null，不影响主流程。
     *
     * [endpoint] 可覆盖，仅为了让单元测试能指向本地服务端——线上永远用 [ENDPOINT]。
     */
    fun check(currentVersion: String, endpoint: String = ENDPOINT): Result? {
        // 只在用线上接口时才短路；单元测试传本地 endpoint，仍然走真实请求
        if (!VERSION_CHECK_ENABLED && endpoint == ENDPOINT) {
            return null
        }

        var connection: HttpURLConnection? = null
        return try {
            connection = (URL(endpoint).openConnection() as HttpURLConnection).apply {
                requestMethod = "GET"
                connectTimeout = 5_000
                readTimeout = 5_000
                setRequestProperty("Accept", "application/json")
            }

            if (connection.responseCode != HttpURLConnection.HTTP_OK) {
                return null
            }

            val body = connection.inputStream.bufferedReader().use { it.readText() }
            val json = JSONObject(body)
            if (json.optInt("code", -1) != 0) {
                return null
            }

            val latest = json.optString("version", "")
            if (latest.isBlank()) {
                return null
            }

            // 旧版服务端没有 notes 字段：按空串处理，不能影响版本检查
            val rawNotes = if (json.has("notes") && !json.isNull("notes")) {
                json.opt("notes") as? String
            } else {
                null
            }

            Result(
                latestVersion = latest,
                isNewer = isNewer(latest, currentVersion),
                notes = normalizeNotes(rawNotes),
            )
        } catch (_: Throwable) {
            null
        } finally {
            connection?.disconnect()
        }
    }

    private const val MAX_NOTES_LENGTH = 2000

    /**
     * 规范化更新内容：统一换行、去掉控制字符、限制长度，避免异常响应把弹窗撑爆。
     * 空白内容返回空串，界面据此决定是否展示「更新内容」区块。
     */
    fun normalizeNotes(raw: String?): String {
        if (raw.isNullOrBlank()) {
            return ""
        }
        val text = raw.replace("\r\n", "\n").replace('\r', '\n').trim()
        val filtered = buildString {
            for (ch in text) {
                if (length >= MAX_NOTES_LENGTH) {
                    break
                }
                if (ch != '\n' && ch != '\t' && ch.isISOControl()) {
                    continue
                }
                append(ch)
            }
        }
        return filtered.trim()
    }

    /**
     * 是否要弹窗提醒。
     *
     * - 手点「检查更新」：[manual] = true，**每次都弹**（用户主动问的，必须给结果）
     * - 启动时自动检查：只有"没对这个版本说过不再提示"才弹
     *
     * 存的是版本号而不是布尔开关：下次发新版仍会弹，不会因为点过一次就永久静音。
     */
    fun shouldPrompt(latestVersion: String, skippedVersion: String?, manual: Boolean): Boolean
        = manual || latestVersion != skippedVersion

    /** remote 是否比 local 新。 */
    fun isNewer(remote: String?, local: String?): Boolean = compareVersions(remote, local) > 0

    /**
     * 逐段比较点分版本号。非数字段按 0、缺段按 0 补齐，
     * 这样 "0.3.10" 正确大于 "0.3.9"（字符串比较会搞错）。
     */
    fun compareVersions(left: String?, right: String?): Int {
        val a = split(left)
        val b = split(right)
        val length = maxOf(a.size, b.size)
        for (i in 0 until length) {
            val x = a.getOrElse(i) { 0 }
            val y = b.getOrElse(i) { 0 }
            if (x != y) {
                return if (x > y) 1 else -1
            }
        }

        return 0
    }

    private fun split(version: String?): List<Int> {
        if (version.isNullOrBlank()) {
            return emptyList()
        }

        return version.trim().trimStart('v', 'V')
            .split('.')
            .filter { it.isNotEmpty() }
            .map { piece -> piece.takeWhile { it.isDigit() }.toIntOrNull() ?: 0 }
    }
}

package dev.agentbridge.android.data

import android.net.Uri
import android.os.Build
import org.json.JSONArray
import org.json.JSONException
import org.json.JSONObject
import java.io.ByteArrayOutputStream
import java.io.IOException
import java.net.HttpURLConnection
import java.net.URI
import java.net.URL

class CommunicatorApi(
    baseUrl: String,
    private val accessToken: String? = null
) {
    private val normalizedBaseUrl = validateBaseUrl(baseUrl)

    @Throws(IOException::class, JSONException::class)
    fun pair(pairingCode: String): PairingResult {
        val request = JSONObject()
            .put("pairingCode", pairingCode)
            .put("deviceName", Build.MODEL ?: "Android device")
            .put("platform", "android")
        val response = execute("POST", "/v1/mobile/pair", request)

        return PairingResult(
            accessToken = response.requiredString("accessToken"),
            deviceId = response.requiredString("deviceId")
        )
    }

    @Throws(IOException::class, JSONException::class)
    fun disconnect() {
        execute("DELETE", "/v1/mobile/device")
    }

    @Throws(IOException::class, JSONException::class)
    fun getInbox(): InboxSnapshot {
        val response = execute("GET", "/v1/mobile/inbox")
        val pending = response.getJSONArray("pendingRequests").toPendingRequests()
        val recent = response.getJSONArray("recentEvents").toActivityEvents()
        val activeTask = response.optJSONObject("activeTask")?.toActiveTaskProgress()
        val hostStatus = response.optJSONObject("hostStatus")?.let {
            HostPresence(
                online = it.getBoolean("online"),
                lastSeenAt = it.optionalString("lastSeenAt")
            )
        }
        return InboxSnapshot(pending, recent, hostStatus, activeTask)
    }

    @Throws(IOException::class, JSONException::class)
    fun cancelTask(taskId: String) {
        execute("POST", taskPath(taskId) + "/cancel", JSONObject())
    }

    @Throws(IOException::class, JSONException::class)
    fun clearRecentActivity() {
        execute("POST", "/v1/mobile/activity/clear", JSONObject())
    }

    @Throws(IOException::class, JSONException::class)
    fun submitChoice(requestId: String, choiceId: String) {
        val request = JSONObject().put("choiceId", choiceId)
        execute("POST", requestPath(requestId), request)
    }

    @Throws(IOException::class, JSONException::class)
    fun submitText(requestId: String, answer: String) {
        val request = JSONObject().put("text", answer)
        execute("POST", requestPath(requestId), request)
    }

    @Throws(IOException::class, JSONException::class)
    fun registerPushToken(pushToken: String) {
        val request = JSONObject()
            .put("token", pushToken)
            .put("platform", "android")
        execute("POST", "/v1/mobile/devices/push-token", request)
    }

    @Throws(IOException::class, JSONException::class)
    fun submitTask(instruction: String, controlDesktop: Boolean = false): String {
        val request = JSONObject()
            .put("instruction", instruction)
        if (controlDesktop) {
            request.put("controlDesktop", true)
        }
        return execute("POST", "/v1/mobile/tasks", request).requiredString("taskId")
    }

    @Throws(IOException::class, JSONException::class)
    fun closeCopilotSession(): Boolean =
        execute("POST", "/v1/mobile/session/close", JSONObject()).getBoolean("closed")

    @Throws(IOException::class, JSONException::class)
    fun getCopilotSessions(): CopilotSessionsSnapshot =
        execute("GET", "/v1/mobile/sessions").toCopilotSessionsSnapshot()

    @Throws(IOException::class, JSONException::class)
    fun getCopilotSessionDetail(
        sessionId: String,
        offset: Int = 0
    ): CopilotSessionDetail {
        require(offset in 0..MAX_SESSION_TASK_OFFSET) {
            "The session history offset is outside the supported range."
        }
        val path = "/v1/mobile/sessions/${Uri.encode(sessionId)}?offset=$offset"
        return execute("GET", path).toCopilotSessionDetail()
    }

    @Throws(IOException::class, JSONException::class)
    fun continueCopilotSession(sessionId: String) {
        val response = execute(
            "POST",
            "/v1/mobile/sessions/${Uri.encode(sessionId)}/continue",
            JSONObject()
        )
        if (!response.getBoolean("continued")) {
            throw JSONException("The relay did not continue the Copilot session.")
        }
    }

    @Throws(IOException::class, JSONException::class)
    fun requestScreenshot(): String =
        execute("POST", "/v1/mobile/screenshots/request")
            .requiredString("commandId")

    @Throws(IOException::class)
    fun downloadScreenshot(screenshotId: String): ByteArray {
        val connection =
            URL("$normalizedBaseUrl/v1/mobile/screenshots/${Uri.encode(screenshotId)}")
                .openConnection() as? HttpURLConnection
                ?: throw IOException("The relay URL did not create an HTTP connection.")

        try {
            connection.requestMethod = "GET"
            connection.connectTimeout = CONNECT_TIMEOUT_MS
            connection.readTimeout = SCREENSHOT_READ_TIMEOUT_MS
            connection.setRequestProperty("Accept", "image/png")
            accessToken?.let {
                connection.setRequestProperty("Authorization", "Bearer $it")
            }

            val statusCode = connection.responseCode
            if (statusCode !in 200..299) {
                val responseText = connection.errorStream
                    ?.bufferedReader(Charsets.UTF_8)
                    ?.use { it.readText() }
                    .orEmpty()
                throw RelayApiException(statusCode, responseText.toErrorDetail())
            }

            val contentType = connection.contentType
                ?.substringBefore(';')
                ?.trim()
            if (contentType != "image/png") {
                throw IOException("The relay did not return a PNG screenshot.")
            }

            if (connection.contentLengthLong > MAX_SCREENSHOT_BYTES) {
                throw IOException("The screenshot is larger than the supported limit.")
            }

            val output = ByteArrayOutputStream()
            connection.inputStream.use { input ->
                val buffer = ByteArray(8 * 1024)
                var totalBytes = 0L
                while (true) {
                    val bytesRead = input.read(buffer)
                    if (bytesRead < 0) break
                    totalBytes += bytesRead
                    if (totalBytes > MAX_SCREENSHOT_BYTES) {
                        throw IOException("The screenshot is larger than the supported limit.")
                    }
                    output.write(buffer, 0, bytesRead)
                }
            }
            if (output.size() == 0) {
                throw IOException("The relay returned an empty screenshot.")
            }
            return output.toByteArray()
        } finally {
            connection.disconnect()
        }
    }

    private fun requestPath(requestId: String): String =
        "/v1/mobile/requests/${Uri.encode(requestId)}/answer"

    private fun taskPath(taskId: String): String =
        "/v1/mobile/tasks/${Uri.encode(taskId)}"

    @Throws(IOException::class, JSONException::class)
    private fun execute(method: String, path: String, body: JSONObject? = null): JSONObject {
        val connection = URL("$normalizedBaseUrl$path").openConnection() as? HttpURLConnection
            ?: throw IOException("The relay URL did not create an HTTP connection.")

        try {
            connection.requestMethod = method
            connection.connectTimeout = CONNECT_TIMEOUT_MS
            connection.readTimeout = READ_TIMEOUT_MS
            connection.setRequestProperty("Accept", "application/json")
            accessToken?.let {
                connection.setRequestProperty("Authorization", "Bearer $it")
            }

            if (body != null) {
                connection.doOutput = true
                connection.setRequestProperty("Content-Type", "application/json; charset=utf-8")
                connection.outputStream.bufferedWriter(Charsets.UTF_8).use { writer ->
                    writer.write(body.toString())
                }
            }

            val statusCode = connection.responseCode
            val responseStream = if (statusCode in 200..299) {
                connection.inputStream
            } else {
                connection.errorStream
            }
            val responseText = responseStream?.bufferedReader(Charsets.UTF_8)?.use { it.readText() }
                .orEmpty()

            if (statusCode !in 200..299) {
                val detail = responseText.toErrorDetail()
                throw RelayApiException(statusCode, detail)
            }

            return if (responseText.isBlank()) JSONObject() else JSONObject(responseText)
        } finally {
            connection.disconnect()
        }
    }

    private fun validateBaseUrl(value: String): String {
        val trimmed = value.trim().trimEnd('/')
        val uri = try {
            URI(trimmed)
        } catch (exception: java.net.URISyntaxException) {
            throw IllegalArgumentException("Enter a valid relay URL.", exception)
        }

        require(uri.scheme.equals("https", ignoreCase = true) && !uri.host.isNullOrBlank()) {
            "The relay URL must use HTTPS."
        }
        require(uri.userInfo == null && uri.query == null && uri.fragment == null) {
            "The relay URL must not contain credentials, a query, or a fragment."
        }
        return trimmed
    }

    private fun JSONArray.toPendingRequests(): List<PendingRequest> =
        (0 until length()).map { index ->
            val item = getJSONObject(index)
            val choices = item.getJSONArray("choices").toAnswerChoices()

            PendingRequest(
                id = item.requiredString("id"),
                title = item.requiredString("title"),
                question = item.requiredString("question"),
                choices = choices,
                allowsFreeText = item.getBoolean("allowsFreeText"),
                expiresAt = item.optionalString("expiresAt")
            )
        }

    private fun JSONArray.toAnswerChoices(): List<AnswerChoice> =
        (0 until length()).map { index ->
            val item = getJSONObject(index)
            AnswerChoice(
                id = item.requiredString("id"),
                label = item.requiredString("label")
            )
        }

    private fun JSONArray.toActivityEvents(): List<ActivityEvent> =
        (0 until length()).map { index ->
            val item = getJSONObject(index)
            ActivityEvent(
                id = item.requiredString("id"),
                title = item.requiredString("title"),
                summary = item.requiredString("summary"),
                createdAt = item.optionalString("createdAt"),
                screenshotId = item.optionalString("screenshotId")
            )
        }

    private fun JSONObject.toActiveTaskProgress(): ActiveTaskProgress {
        val createdAt = requiredString("createdAt")
        val actions = optJSONArray("actions")?.let { values ->
            (0 until values.length()).map { index -> values.getString(index) }
        }.orEmpty()
        return ActiveTaskProgress(
            id = requiredString("id"),
            kind = requiredString("kind"),
            status = requiredString("status"),
            phase = requiredString("phase"),
            message = requiredString("message"),
            output = optString("output"),
            actions = actions,
            createdAt = createdAt,
            updatedAt = optionalString("updatedAt") ?: createdAt
        )
    }

    private fun JSONObject.toCopilotSessionsSnapshot(): CopilotSessionsSnapshot {
        val sessions = getJSONArray("sessions")
        return CopilotSessionsSnapshot(
            currentSessionId = optionalString("currentSessionId"),
            totalCount = getInt("totalCount"),
            sessions = (0 until sessions.length()).map { index ->
                val item = sessions.getJSONObject(index)
                CopilotSessionSummary(
                    sessionId = item.requiredString("sessionId"),
                    isCurrent = item.getBoolean("isCurrent"),
                    taskCount = item.getInt("taskCount"),
                    preview = item.requiredString("preview"),
                    startedAt = item.requiredString("startedAt"),
                    lastActivityAt = item.requiredString("lastActivityAt")
                )
            }
        )
    }

    private fun JSONObject.toCopilotSessionDetail(): CopilotSessionDetail {
        val tasks = getJSONArray("tasks")
        return CopilotSessionDetail(
            sessionId = requiredString("sessionId"),
            isCurrent = getBoolean("isCurrent"),
            totalTaskCount = getInt("totalTaskCount"),
            offset = getInt("offset"),
            hasMore = getBoolean("hasMore"),
            tasks = (0 until tasks.length()).map { index ->
                val item = tasks.getJSONObject(index)
                CopilotSessionTask(
                    id = item.requiredString("id"),
                    instruction = item.requiredString("instruction"),
                    status = item.requiredString("status"),
                    summary = item.optionalString("summary"),
                    output = item.optString("output"),
                    createdAt = item.requiredString("createdAt"),
                    completedAt = item.optionalString("completedAt")
                )
            }
        )
    }

    private fun JSONObject.requiredString(key: String): String {
        val value = optString(key).takeIf { it.isNotBlank() && it != JSONObject.NULL.toString() }
            ?: throw JSONException("Relay response is missing '$key'.")
        return value
    }

    private fun JSONObject.optionalString(key: String): String? =
        optString(key).takeIf { it.isNotBlank() && it != JSONObject.NULL.toString() }

    private fun String.toErrorDetail(): String {
        if (isBlank()) return "The relay returned an HTTP error."
        return try {
            JSONObject(this).optString("message").ifBlank { this }
        } catch (_: JSONException) {
            this
        }
    }

    companion object {
        private const val CONNECT_TIMEOUT_MS = 10_000
        private const val READ_TIMEOUT_MS = 15_000
        private const val SCREENSHOT_READ_TIMEOUT_MS = 60_000
        private const val MAX_SCREENSHOT_BYTES = 25L * 1024 * 1024
        private const val MAX_SESSION_TASK_OFFSET = 100_000
    }
}

class RelayApiException(
    val statusCode: Int,
    detail: String
) : IOException("Relay returned HTTP $statusCode: $detail")

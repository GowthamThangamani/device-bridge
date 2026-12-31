package dev.agentbridge.android

import android.Manifest
import android.app.Activity
import android.app.AlertDialog
import android.content.pm.PackageManager
import android.content.res.ColorStateList
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.graphics.Color
import android.graphics.Typeface
import android.graphics.drawable.GradientDrawable
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.text.Editable
import android.text.InputType
import android.text.TextWatcher
import android.view.Gravity
import android.view.View
import android.view.ViewGroup
import android.widget.Button
import android.widget.EditText
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.TextView
import android.widget.Toast
import com.google.mlkit.vision.barcode.common.Barcode
import com.google.mlkit.vision.codescanner.GmsBarcodeScannerOptions
import com.google.mlkit.vision.codescanner.GmsBarcodeScanning
import dev.agentbridge.android.data.ActiveTaskProgress
import dev.agentbridge.android.data.ActivityEvent
import dev.agentbridge.android.data.CommunicatorApi
import dev.agentbridge.android.data.InboxSnapshot
import dev.agentbridge.android.data.PendingRequest
import dev.agentbridge.android.data.PushTokenRegistration
import dev.agentbridge.android.data.RelayApiException
import dev.agentbridge.android.data.SecureTokenStore
import dev.agentbridge.android.data.hasSameVisibleContentAs
import com.google.firebase.FirebaseApp
import com.google.firebase.messaging.FirebaseMessaging
import org.json.JSONException
import org.json.JSONObject
import java.io.IOException
import java.security.GeneralSecurityException
import java.util.concurrent.Executors

class MainActivity : Activity() {
    private val preferences by lazy {
        getSharedPreferences(PREFERENCES_NAME, MODE_PRIVATE)
    }
    private val tokenStore by lazy { SecureTokenStore(this) }
    private val ioExecutor = Executors.newSingleThreadExecutor()
    private val mainHandler = Handler(Looper.getMainLooper())

    private var relayUrl: String? = null
    private var accessToken: String? = null
    private var inbox = InboxSnapshot(emptyList(), emptyList())
    private var isLoading = false
    private var statusError: String? = null
    private var relayReachable: Boolean? = null
    private var pushStatus: String? = null
    private var pushTokenRequestInFlight = false
    private var isActivityResumed = false
    private var isRefreshingInbox = false
    private var requestedRequestId: String? = null
    private var submittedTaskId: String? = null
    private var stopRequestedTaskId: String? = null
    private var taskDraft = ""
    private var copilotSessionStatus: String? = null
    private var contentScrollView: ScrollView? = null

    private val pollRunnable = object : Runnable {
        override fun run() {
            if (accessToken != null) {
                refreshInbox()
            }
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        requestedRequestId = intent.getStringExtra(EXTRA_REQUEST_ID)
        relayUrl = preferences.getString(KEY_RELAY_URL, null)
        try {
            accessToken = tokenStore.read()
        } catch (exception: GeneralSecurityException) {
            statusError = "The saved session could not be opened. Pair this device again."
            tokenStore.clear()
        } catch (exception: IllegalArgumentException) {
            statusError = "The saved session is invalid. Pair this device again."
            tokenStore.clear()
        }

        render()
    }

    override fun onResume() {
        super.onResume()
        isActivityResumed = true
        mainHandler.removeCallbacks(pollRunnable)
        if (accessToken != null) {
            refreshInbox()
            registerForPush()
            scheduleNextInboxPoll()
        }
    }

    override fun onNewIntent(intent: android.content.Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        requestedRequestId = intent.getStringExtra(EXTRA_REQUEST_ID)
        refreshInbox()
        scheduleNextInboxPoll()
    }

    @Deprecated("Use the platform permission flow while this app stays dependency-light.")
    override fun onRequestPermissionsResult(
        requestCode: Int,
        permissions: Array<out String>,
        grantResults: IntArray
    ) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults)
        if (requestCode != REQUEST_NOTIFICATION_PERMISSION) return

        if (grantResults.firstOrNull() == PackageManager.PERMISSION_GRANTED) {
            registerForPush()
        } else {
            pushStatus = "Notification permission is off; Android cannot show push alerts."
            render()
        }
    }

    override fun onPause() {
        isActivityResumed = false
        mainHandler.removeCallbacks(pollRunnable)
        super.onPause()
    }

    private fun scheduleNextInboxPoll() {
        mainHandler.removeCallbacks(pollRunnable)
        if (!isActivityResumed || accessToken == null) return

        val hasLiveWork = submittedTaskId != null ||
            inbox.activeTask != null ||
            inbox.pendingRequests.isNotEmpty()
        val delay = if (hasLiveWork) ACTIVE_POLL_INTERVAL_MS else IDLE_POLL_INTERVAL_MS
        mainHandler.postDelayed(pollRunnable, delay)
    }

    override fun onDestroy() {
        ioExecutor.shutdownNow()
        super.onDestroy()
    }

    private fun render() {
        val previousScrollY = contentScrollView?.scrollY ?: 0
        val scrollView = ScrollView(this).apply {
            setBackgroundColor(COLOR_BACKGROUND)
            isFillViewport = true
        }
        val content = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(dp(20), dp(28), dp(20), dp(28))
        }

        content.addView(
            label("Device Bridge", 28f, COLOR_TEXT, bold = true),
            spacedParams(bottom = 4)
        )
        content.addView(
            label(
                "Your CLI can reach you wherever you are.",
                15f,
                COLOR_MUTED
            ),
            spacedParams(bottom = 20)
        )

        content.addView(buildConnectionCard(), spacedParams(bottom = 14))

        val actions = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
        }
        actions.addView(
            actionButton(if (accessToken == null) "Pair device" else "Manage connection", true) {
                showPairingDialog()
            },
            LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f).apply {
                marginEnd = dp(8)
            }
        )
        actions.addView(
            actionButton("Refresh", false) { refreshInbox() },
            LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f)
        )
        content.addView(actions, spacedParams(bottom = 24))

        content.addView(
            label("Send a task to Copilot", 20f, COLOR_TEXT, bold = true),
            spacedParams(bottom = 10)
        )
        content.addView(buildTaskCard(), spacedParams(bottom = 24))

        inbox.activeTask?.let { activeTask ->
            content.addView(
                label("Live task", 20f, COLOR_TEXT, bold = true),
                spacedParams(bottom = 10)
            )
            content.addView(
                buildActiveTaskCard(activeTask),
                spacedParams(bottom = 24)
            )
        }

        content.addView(
            label("Needs your response", 20f, COLOR_TEXT, bold = true),
            spacedParams(bottom = 10)
        )
        if (inbox.pendingRequests.isEmpty()) {
            content.addView(
                informationCard(
                    if (accessToken == null) {
                        "Pair this phone with your relay to receive questions from Copilot CLI."
                    } else {
                        "No questions are waiting for your response."
                    }
                ),
                spacedParams(bottom = 22)
            )
        } else {
            val orderedRequests = inbox.pendingRequests.sortedBy {
                it.id != requestedRequestId
            }
            orderedRequests.forEach { request ->
                content.addView(buildRequestCard(request), spacedParams(bottom = 12))
            }
        }

        val activityHeader = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
        }
        activityHeader.addView(
            label("Recent activity", 20f, COLOR_TEXT, bold = true),
            LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f)
        )
        if (inbox.recentEvents.isNotEmpty()) {
            activityHeader.addView(
                actionButton("Clear", false) { confirmClearRecentActivity() }
            )
        }
        content.addView(activityHeader, spacedParams(bottom = 10, top = 10))
        if (inbox.recentEvents.isEmpty()) {
            content.addView(
                informationCard("Job completion updates will appear here."),
                spacedParams(bottom = 12)
            )
        } else {
            inbox.recentEvents.forEach { event ->
                content.addView(buildActivityCard(event), spacedParams(bottom = 10))
            }
        }

        scrollView.addView(content)
        setContentView(scrollView)
        contentScrollView = scrollView
        if (previousScrollY > 0) {
            scrollView.post { scrollView.scrollTo(0, previousScrollY) }
        }
    }

    private fun buildConnectionCard(): View {
        val card = card()
        val paired = accessToken != null
        card.addView(
            label(
                when {
                    !paired && isLoading -> "Connecting…"
                    paired -> "Device paired"
                    else -> "Not connected"
                },
                17f,
                COLOR_TEXT,
                bold = true
            ),
            spacedParams(bottom = 5)
        )

        card.addView(
            label(
                if (paired) {
                    "Relay: ${relayUrl ?: "unknown"}"
                } else {
                    "Pair this phone with your Copilot CLI relay."
                },
                14f,
                COLOR_MUTED
            )
        )

        if (paired) {
            val relayStatus = when (relayReachable) {
                true -> "Relay is reachable."
                false -> "Relay is unavailable."
                null -> "Checking relay connection…"
            }
            card.addView(
                label(
                    relayStatus,
                    13f,
                    if (relayReachable == false) COLOR_ERROR else COLOR_MUTED
                ),
                spacedParams(top = 8)
            )

            val hostStatus = inbox.hostStatus
            val hostStatusText = when {
                relayReachable == false ->
                    "Windows host status cannot be checked while the relay is unavailable."
                hostStatus == null ->
                    if (relayReachable == true) {
                        "Windows host status is unavailable; update the relay to enable it."
                    } else {
                        "Checking Windows host status…"
                    }
                hostStatus.online ->
                    "Windows host is connected."
                hostStatus.lastSeenAt != null ->
                    "Windows host is offline. Last seen: ${hostStatus.lastSeenAt}"
                else ->
                    "Windows host has not connected yet."
            }
            card.addView(label(hostStatusText, 13f, COLOR_MUTED), spacedParams(top = 4))
        }

        statusError?.let {
            card.addView(label(it, 13f, COLOR_ERROR), spacedParams(top = 8))
        }
        pushStatus?.let {
            card.addView(label(it, 13f, COLOR_MUTED), spacedParams(top = 8))
        }
        return card
    }

    private fun buildRequestCard(request: PendingRequest): View {
        val card = card()
        card.addView(label(request.title, 17f, COLOR_TEXT, bold = true), spacedParams(bottom = 8))
        card.addView(label(request.question, 15f, COLOR_TEXT), spacedParams(bottom = 12))
        request.expiresAt?.let {
            card.addView(label("Expires: $it", 12f, COLOR_MUTED), spacedParams(bottom = 10))
        }

        request.choices.forEach { choice ->
            card.addView(
                actionButton(choice.label, false) {
                    submitChoice(request.id, choice.id)
                },
                spacedParams(bottom = 6)
            )
        }

        if (request.allowsFreeText) {
            val answer = EditText(this).apply {
                hint = "Type your response"
                minLines = 2
                gravity = Gravity.TOP or Gravity.START
                inputType = InputType.TYPE_CLASS_TEXT or
                    InputType.TYPE_TEXT_FLAG_CAP_SENTENCES or
                    InputType.TYPE_TEXT_FLAG_MULTI_LINE
                setPadding(dp(12), dp(10), dp(12), dp(10))
                background = roundedBackground(COLOR_INPUT, COLOR_BORDER, 12)
            }
            card.addView(answer, spacedParams(top = 8, bottom = 8))
            card.addView(
                actionButton("Send response", true) {
                    val response = answer.text.toString().trim()
                    if (response.isBlank()) {
                        answer.error = "Enter a response."
                    } else {
                        submitText(request.id, response)
                    }
                }
            )
        } else if (request.choices.isEmpty()) {
            card.addView(
                label("This request has no available response options.", 13f, COLOR_ERROR)
            )
        }

        return card
    }

    private fun buildActivityCard(event: ActivityEvent): View {
        val card = card()
        card.addView(label(event.title, 16f, COLOR_TEXT, bold = true), spacedParams(bottom = 5))
        card.addView(label(event.summary, 14f, COLOR_MUTED))
        event.createdAt?.let {
            card.addView(label(it, 12f, COLOR_MUTED), spacedParams(top = 8))
        }
        event.screenshotId?.let { screenshotId ->
            card.addView(
                actionButton("View screenshot", false) {
                    downloadScreenshot(screenshotId)
                },
                spacedParams(top = 10)
            )
        }
        return card
    }

    private fun buildActiveTaskCard(task: ActiveTaskProgress): View {
        val card = card()
        val taskName = if (task.kind == "desktop") "Windows desktop control" else "Copilot task"
        card.addView(
            label(
                "$taskName · ${formatTaskPhase(task.status, task.phase)}",
                17f,
                COLOR_TEXT,
                bold = true
            ),
            spacedParams(bottom = 8)
        )
        card.addView(label(task.message, 14f, COLOR_MUTED), spacedParams(bottom = 8))

        task.actions.forEach { action ->
            card.addView(
                label("• $action", 13f, COLOR_MUTED),
                spacedParams(top = 4)
            )
        }

        val outputText = task.output.ifBlank {
            "Copilot output will appear here as it streams."
        }
        val outputView = TextView(this).apply {
            text = outputText
            textSize = 12f
            setTextColor(Color.WHITE)
            typeface = Typeface.MONOSPACE
            setTextIsSelectable(true)
            setPadding(dp(10), dp(10), dp(10), dp(10))
            background = roundedBackground(
                Color.rgb(32, 38, 51),
                Color.rgb(32, 38, 51),
                10
            )
        }
        card.addView(outputView, spacedParams(top = 10, bottom = 8))

        if (task.status == "queued" || task.status == "running") {
            val stopRequested = stopRequestedTaskId == task.id
            card.addView(
                actionButton(if (stopRequested) "Stop requested" else "Stop task", false) {
                    if (!stopRequested) confirmStopTask(task.id)
                }.apply {
                    isEnabled = !isLoading && !stopRequested
                },
                spacedParams(top = 6)
            )
        }
        return card
    }

    private fun formatTaskPhase(status: String, phase: String): String {
        if (status == "queued") return "queued"
        return when (phase) {
            "starting" -> "starting"
            "capturing" -> "capturing screen"
            "planning" -> "Copilot is thinking"
            "waiting_for_approval" -> "waiting for your approval"
            "executing" -> "performing action"
            "verifying" -> "checking result"
            "uploading" -> "sending final screenshot"
            "cancelling" -> "stopping"
            "completed" -> "completed"
            "failed" -> "stopped"
            else -> phase.replace('_', ' ')
        }
    }

    private fun confirmStopTask(taskId: String) {
        AlertDialog.Builder(this)
            .setTitle("Stop this task?")
            .setMessage(
                "The Windows host will stop the current Copilot task. Any approved-all mode applies only to this task and will end when it stops."
            )
            .setNegativeButton("Keep running", null)
            .setPositiveButton("Stop task") { _, _ ->
                stopTask(taskId)
            }
            .show()
    }

    private fun stopTask(taskId: String) {
        val endpoint = relayUrl
        val token = accessToken
        if (endpoint.isNullOrBlank() || token.isNullOrBlank()) {
            statusError = "Pair this phone with the Windows host before stopping a task."
            render()
            return
        }

        isLoading = true
        render()
        ioExecutor.execute {
            try {
                CommunicatorApi(endpoint, token).cancelTask(taskId)
                runOnUiThread {
                    isLoading = false
                    statusError = null
                    stopRequestedTaskId = taskId
                    copilotSessionStatus = "Stop requested. The Windows host is stopping the task."
                    render()
                    refreshInbox()
                }
            } catch (exception: IOException) {
                showError(exception.message ?: "Could not stop the task.")
            } catch (exception: JSONException) {
                showError("The relay returned an invalid stop-task response.")
            } catch (exception: IllegalArgumentException) {
                showError(exception.message ?: "The relay URL is invalid.")
            }
        }
    }

    private fun confirmClearRecentActivity() {
        AlertDialog.Builder(this)
            .setTitle("Clear recent activity?")
            .setMessage(
                "This hides recent activity on this phone only. It does not delete screenshots from the relay."
            )
            .setNegativeButton("Cancel", null)
            .setPositiveButton("Clear") { _, _ ->
                clearRecentActivity()
            }
            .show()
    }

    private fun clearRecentActivity() {
        val endpoint = relayUrl
        val token = accessToken
        if (endpoint.isNullOrBlank() || token.isNullOrBlank()) {
            statusError = "Pair this phone before clearing recent activity."
            render()
            return
        }

        isLoading = true
        render()
        ioExecutor.execute {
            try {
                CommunicatorApi(endpoint, token).clearRecentActivity()
                runOnUiThread {
                    isLoading = false
                    statusError = null
                    render()
                    refreshInbox()
                }
            } catch (exception: IOException) {
                showError(exception.message ?: "Could not clear recent activity.")
            } catch (exception: JSONException) {
                showError("The relay returned an invalid clear-activity response.")
            } catch (exception: IllegalArgumentException) {
                showError(exception.message ?: "The relay URL is invalid.")
            }
        }
    }

    private fun buildTaskCard(): View {
        val card = card()
        card.addView(
            label(
                if (accessToken == null) {
                    "Pair this phone with the Windows host to send an instruction or request a screenshot."
                } else {
                    "Send instruction asks Copilot for a text response. Use Control Windows desktop for mouse and keyboard actions on the PC."
                },
                14f,
                COLOR_MUTED
            ),
            spacedParams(bottom = 10)
        )

        val instruction = EditText(this).apply {
            hint = "What should Copilot do?"
            minLines = 3
            maxLines = 6
            gravity = Gravity.TOP or Gravity.START
            inputType = InputType.TYPE_CLASS_TEXT or
                InputType.TYPE_TEXT_FLAG_CAP_SENTENCES or
                InputType.TYPE_TEXT_FLAG_MULTI_LINE
            setPadding(dp(12), dp(10), dp(12), dp(10))
            background = roundedBackground(COLOR_INPUT, COLOR_BORDER, 12)
            setText(taskDraft)
            isEnabled = accessToken != null && !isLoading
            addTextChangedListener(object : TextWatcher {
                override fun beforeTextChanged(
                    text: CharSequence?,
                    start: Int,
                    count: Int,
                    after: Int
                ) = Unit

                override fun onTextChanged(
                    text: CharSequence?,
                    start: Int,
                    before: Int,
                    count: Int
                ) {
                    taskDraft = text?.toString().orEmpty()
                }

                override fun afterTextChanged(text: Editable?) = Unit
            })
        }
        card.addView(instruction, spacedParams(bottom = 10))

        val commandActions = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
        }
        val sendTaskButton = actionButton("Send instruction", true) {
            submitTask(taskDraft)
        }.apply {
            isEnabled = accessToken != null && !isLoading
        }
        commandActions.addView(
            sendTaskButton,
            LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f).apply {
                marginEnd = dp(8)
            }
        )
        commandActions.addView(
            actionButton("Request screenshot", false) {
                requestScreenshot()
            }.apply {
                isEnabled = accessToken != null && !isLoading
            },
            LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f)
        )
        card.addView(commandActions)
        card.addView(
            label(
                "Desktop tasks check a fresh screenshot between actions. Approve actions one-by-one or choose Approve all for the rest of that task; progress and actions appear live below. Copilot still needs a vision step after each action. You can stop a task from its live card.",
                13f,
                COLOR_MUTED
            ),
            spacedParams(top = 12, bottom = 6)
        )
        card.addView(
            actionButton("Control Windows desktop", false) {
                confirmDesktopTask(taskDraft)
            }.apply {
                isEnabled = accessToken != null && !isLoading
            }
        )
        card.addView(
            label(
                copilotSessionStatus
                    ?: "Follow-up instructions use the same Copilot session until you close it. Queued or running tasks will finish after closing.",
                13f,
                COLOR_MUTED
            ),
            spacedParams(top = 8, bottom = 8)
        )
        card.addView(
            actionButton("Close Copilot session", false) {
                closeCopilotSession()
            }.apply {
                isEnabled = accessToken != null && !isLoading
            }
        )
        return card
    }

    private fun informationCard(message: String): View =
        card().apply { addView(label(message, 14f, COLOR_MUTED)) }

    private fun showPairingDialog(
        initialRelayUrl: String? = relayUrl,
        initialPairingCode: String = ""
    ) {
        val form = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(dp(20), dp(8), dp(20), dp(4))
        }
        val urlInput = EditText(this).apply {
            hint = "Relay HTTPS URL"
            isSingleLine = true
            inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_URI
            setText(initialRelayUrl.orEmpty())
        }
        val codeInput = EditText(this).apply {
            hint = "One-time pairing code"
            isSingleLine = true
            inputType = InputType.TYPE_CLASS_TEXT
        }
        codeInput.setText(initialPairingCode)
        form.addView(urlInput, spacedParams(bottom = 8))
        form.addView(codeInput)

        val dialog = AlertDialog.Builder(this)
            .setTitle("Pair this phone")
            .setMessage("Scan the QR code shown on the Windows host, or enter the HTTPS relay address and one-time code.")
            .setView(form)
            .setNegativeButton("Cancel", null)
            .setPositiveButton("Connect", null)
            .create()

        form.addView(
            actionButton("Scan pairing QR", false) {
                val enteredRelayUrl = urlInput.text.toString()
                val enteredPairingCode = codeInput.text.toString()
                dialog.dismiss()
                scanPairingQrCode(enteredRelayUrl, enteredPairingCode)
            },
            0,
            spacedParams(bottom = 8)
        )

        dialog.setOnShowListener {
            dialog.getButton(AlertDialog.BUTTON_POSITIVE).setOnClickListener {
                val endpoint = urlInput.text.toString().trim().trimEnd('/')
                val pairingCode = codeInput.text.toString().trim()
                if (endpoint.isBlank()) {
                    urlInput.error = "Enter the relay URL."
                    return@setOnClickListener
                }
                if (pairingCode.isBlank()) {
                    codeInput.error = "Enter the pairing code."
                    return@setOnClickListener
                }
                dialog.dismiss()
                pairWithRelay(endpoint, pairingCode)
            }
        }
        dialog.show()
    }

    private fun scanPairingQrCode(initialRelayUrl: String, initialPairingCode: String) {
        val options = GmsBarcodeScannerOptions.Builder()
            .setBarcodeFormats(Barcode.FORMAT_QR_CODE)
            .enableAutoZoom()
            .build()

        GmsBarcodeScanning.getClient(this, options)
            .startScan()
            .addOnSuccessListener(this) { barcode ->
                val pairing = parsePairingQrPayload(barcode.rawValue)
                if (pairing == null) {
                    showPairingDialog(initialRelayUrl, initialPairingCode)
                    Toast.makeText(
                        this,
                        "That QR code is not a Device Bridge pairing code.",
                        Toast.LENGTH_LONG
                    ).show()
                    return@addOnSuccessListener
                }

                Toast.makeText(
                    this,
                    "QR code scanned. Pairing with relay…",
                    Toast.LENGTH_SHORT
                ).show()
                pairWithRelay(pairing.relayUrl, pairing.pairingCode)
            }
            .addOnCanceledListener(this) {
                showPairingDialog(initialRelayUrl, initialPairingCode)
            }
            .addOnFailureListener(this) {
                showPairingDialog(initialRelayUrl, initialPairingCode)
                Toast.makeText(
                    this,
                    "QR scanning is unavailable. Enter the URL and code manually.",
                    Toast.LENGTH_LONG
                ).show()
            }
    }

    private fun parsePairingQrPayload(rawValue: String?): PairingQrDetails? {
        if (rawValue.isNullOrBlank() || rawValue.length > MAX_PAIRING_QR_LENGTH) {
            return null
        }

        return try {
            val payload = JSONObject(rawValue)
            if (payload.optString("type") != PAIRING_QR_TYPE ||
                payload.optInt("version") != PAIRING_QR_VERSION
            ) {
                return null
            }

            val endpoint = payload.optString("relayUrl").trim().trimEnd('/')
            val pairingCode = payload.optString("pairingCode").trim()
            if (endpoint.isBlank() || !endpoint.startsWith("https://", ignoreCase = true) ||
                pairingCode.isBlank()
            ) {
                null
            } else {
                PairingQrDetails(endpoint, pairingCode)
            }
        } catch (_: JSONException) {
            null
        }
    }

    private fun pairWithRelay(endpoint: String, pairingCode: String) {
        statusError = null
        isLoading = true
        render()

        ioExecutor.execute {
            try {
                val result = CommunicatorApi(endpoint).pair(pairingCode)
                tokenStore.save(result.accessToken)
                preferences.edit()
                    .putString(KEY_RELAY_URL, endpoint)
                    .putString(KEY_DEVICE_ID, result.deviceId)
                    .apply()

                runOnUiThread {
                    relayUrl = endpoint
                    accessToken = result.accessToken
                    statusError = null
                    isLoading = false
                    render()
                    registerForPush()
                    refreshInbox()
                }
            } catch (exception: IOException) {
                showError(exception.message ?: "Could not connect to the relay.")
            } catch (exception: JSONException) {
                showError("The relay returned an invalid pairing response.")
            } catch (exception: GeneralSecurityException) {
                showError("The session token could not be stored securely.")
            } catch (exception: IllegalArgumentException) {
                showError(exception.message ?: "Check the relay URL and try again.")
            }
        }
    }

    private fun refreshInbox() {
        val endpoint = relayUrl
        val token = accessToken
        if (endpoint.isNullOrBlank() || token.isNullOrBlank()) {
            return
        }
        if (isLoading || isRefreshingInbox) {
            scheduleNextInboxPoll()
            return
        }

        isRefreshingInbox = true
        ioExecutor.execute {
            try {
                val result = CommunicatorApi(endpoint, token).getInbox()
                runOnUiThread {
                    val trackedTaskFinished =
                        submittedTaskId != null && result.activeTask == null
                    val shouldRender =
                        !result.hasSameVisibleContentAs(inbox) ||
                            relayReachable != true ||
                            statusError != null ||
                            trackedTaskFinished
                    inbox = result
                    relayReachable = true
                    statusError = null
                    isRefreshingInbox = false
                    if (submittedTaskId != null &&
                        (result.activeTask?.id == submittedTaskId || result.activeTask == null)
                    ) {
                        submittedTaskId = null
                    }
                    if (trackedTaskFinished) {
                        copilotSessionStatus = "Task finished. See Recent activity for the result."
                    }
                    if (stopRequestedTaskId != null &&
                        result.activeTask?.id != stopRequestedTaskId
                    ) {
                        stopRequestedTaskId = null
                    }
                    if (shouldRender) render()
                    scheduleNextInboxPoll()
                }
            } catch (exception: IOException) {
                runOnUiThread {
                    val reachable = exception is RelayApiException
                    val message = exception.message ?: "Could not refresh the relay inbox."
                    val shouldRender =
                        statusError != message || relayReachable != reachable || inbox.hostStatus != null
                    relayReachable = reachable
                    inbox = inbox.copy(hostStatus = null)
                    statusError = message
                    isRefreshingInbox = false
                    if (shouldRender) render()
                    scheduleNextInboxPoll()
                }
            } catch (exception: JSONException) {
                runOnUiThread {
                    val message = "The relay returned an invalid inbox response."
                    val shouldRender =
                        statusError != message || relayReachable != true || inbox.hostStatus != null
                    relayReachable = true
                    inbox = inbox.copy(hostStatus = null)
                    statusError = message
                    isRefreshingInbox = false
                    if (shouldRender) render()
                    scheduleNextInboxPoll()
                }
            } catch (exception: IllegalArgumentException) {
                runOnUiThread {
                    val message = exception.message ?: "The relay URL is invalid."
                    val shouldRender =
                        statusError != message || relayReachable != false || inbox.hostStatus != null
                    relayReachable = false
                    inbox = inbox.copy(hostStatus = null)
                    statusError = message
                    isRefreshingInbox = false
                    if (shouldRender) render()
                    scheduleNextInboxPoll()
                }
            }
        }
    }

    private fun registerForPush() {
        if (accessToken == null || pushTokenRequestInFlight) return
        if (FirebaseApp.getApps(this).isEmpty()) {
            pushStatus = "Background push needs this app's Firebase project configuration."
            render()
            return
        }

        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU &&
            checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) !=
            PackageManager.PERMISSION_GRANTED
        ) {
            pushStatus = "Allow notifications to receive background alerts."
            render()
            requestPermissions(
                arrayOf(Manifest.permission.POST_NOTIFICATIONS),
                REQUEST_NOTIFICATION_PERMISSION
            )
            return
        }

        pushTokenRequestInFlight = true
        FirebaseMessaging.getInstance().token
            .addOnSuccessListener { pushToken ->
                pushTokenRequestInFlight = false
                PushTokenRegistration.register(
                    this,
                    pushToken,
                    onRegistered = {
                        runOnUiThread {
                            pushStatus = "Background push is registered."
                            render()
                        }
                    },
                    onFailure = { message ->
                        runOnUiThread {
                            pushStatus = "Push registration failed: $message"
                            render()
                        }
                    }
                )
            }
            .addOnFailureListener { exception ->
                pushTokenRequestInFlight = false
                pushStatus = "Could not get a push token: ${exception.message ?: "unknown error"}"
                render()
            }
    }

    private fun submitChoice(requestId: String, choiceId: String) {
        submitAnswer(requestId) {
            it.submitChoice(requestId, choiceId)
        }
    }

    private fun submitText(requestId: String, answer: String) {
        submitAnswer(requestId) {
            it.submitText(requestId, answer)
        }
    }

    private fun confirmDesktopTask(instruction: String) {
        if (instruction.trim().isBlank()) {
            statusError = "Enter an instruction for the Windows desktop task."
            render()
            return
        }

        AlertDialog.Builder(this)
            .setTitle("Start a Windows desktop task?")
            .setMessage(
                "A screenshot of the desktop will be sent to Copilot before each step. If Device Bridge is foreground, Copilot can only click the Windows taskbar until another app opens; it cannot interact with Device Bridge itself. " +
                    "You can approve each proposed click, scroll, text entry, or key press individually, or approve all remaining actions for this task. Clicks can target the active app or Windows taskbar; scrolling is limited to the active app. " +
                    "A final screenshot appears in Recent activity after the task completes. " +
                    "The Windows host must also have desktop control enabled. Do not approve typing passwords or secrets."
            )
            .setNegativeButton("Cancel", null)
            .setPositiveButton("Continue") { _, _ ->
                submitTask(instruction, controlDesktop = true)
            }
            .show()
    }

    private fun submitTask(instruction: String, controlDesktop: Boolean = false) {
        val trimmedInstruction = instruction.trim()
        if (trimmedInstruction.isBlank()) {
            statusError = "Enter an instruction for Copilot."
            render()
            return
        }

        val endpoint = relayUrl
        val token = accessToken
        if (endpoint.isNullOrBlank() || token.isNullOrBlank()) {
            statusError = "Pair this device before sending a Copilot task."
            render()
            return
        }

        isLoading = true
        render()
        ioExecutor.execute {
            try {
                val taskId = CommunicatorApi(endpoint, token).submitTask(
                    trimmedInstruction,
                    controlDesktop
                )
                runOnUiThread {
                    isLoading = false
                    statusError = null
                    taskDraft = ""
                    submittedTaskId = taskId
                    stopRequestedTaskId = null
                    copilotSessionStatus =
                        "Task queued. Live Copilot progress appears below; Approve All applies only to the rest of a desktop task."
                    Toast.makeText(
                        this,
                        if (controlDesktop) {
                            "Desktop task sent to the Windows host."
                        } else {
                            "Instruction sent to the Windows host."
                        },
                        Toast.LENGTH_SHORT
                    )
                        .show()
                    render()
                    refreshInbox()
                    scheduleNextInboxPoll()
                }
            } catch (exception: IOException) {
                showError(exception.message ?: "Could not send the Copilot task.")
            } catch (exception: JSONException) {
                showError("The relay returned an invalid task response.")
            } catch (exception: IllegalArgumentException) {
                showError(exception.message ?: "The relay URL is invalid.")
            }
        }
    }

    private fun closeCopilotSession() {
        val endpoint = relayUrl
        val token = accessToken
        if (endpoint.isNullOrBlank() || token.isNullOrBlank()) {
            statusError = "Pair this device before closing a Copilot session."
            render()
            return
        }

        isLoading = true
        render()
        ioExecutor.execute {
            try {
                val closed = CommunicatorApi(endpoint, token).closeCopilotSession()
                runOnUiThread {
                    isLoading = false
                    statusError = null
                    copilotSessionStatus = if (closed) {
                        "Copilot session closed. The next instruction starts a new session."
                    } else {
                        "No session was open. The next instruction starts a new session."
                    }
                    Toast.makeText(
                        this,
                        "Copilot session closed.",
                        Toast.LENGTH_SHORT
                    ).show()
                    render()
                }
            } catch (exception: IOException) {
                showError(exception.message ?: "Could not close the Copilot session.")
            } catch (exception: JSONException) {
                showError("The relay returned an invalid session response.")
            } catch (exception: IllegalArgumentException) {
                showError(exception.message ?: "The relay URL is invalid.")
            }
        }
    }

    private fun requestScreenshot() {
        val endpoint = relayUrl
        val token = accessToken
        if (endpoint.isNullOrBlank() || token.isNullOrBlank()) {
            statusError = "Pair this device before requesting a screenshot."
            render()
            return
        }

        isLoading = true
        render()
        ioExecutor.execute {
            try {
                CommunicatorApi(endpoint, token).requestScreenshot()
                runOnUiThread {
                    isLoading = false
                    statusError = null
                    Toast.makeText(
                        this,
                        "Screenshot requested. It will appear in Recent activity.",
                        Toast.LENGTH_LONG
                    ).show()
                    render()
                    refreshInbox()
                }
            } catch (exception: IOException) {
                showError(exception.message ?: "Could not request a screenshot.")
            } catch (exception: JSONException) {
                showError("The relay returned an invalid screenshot response.")
            } catch (exception: IllegalArgumentException) {
                showError(exception.message ?: "The relay URL is invalid.")
            }
        }
    }

    private fun downloadScreenshot(screenshotId: String) {
        val endpoint = relayUrl
        val token = accessToken
        if (endpoint.isNullOrBlank() || token.isNullOrBlank()) {
            statusError = "Pair this device before viewing screenshots."
            render()
            return
        }
        if (isLoading) return

        isLoading = true
        render()
        ioExecutor.execute {
            try {
                val imageData = CommunicatorApi(endpoint, token).downloadScreenshot(screenshotId)
                val bitmap = decodeScreenshot(imageData)
                runOnUiThread {
                    isLoading = false
                    statusError = null
                    render()
                    showScreenshot(bitmap)
                }
            } catch (exception: IOException) {
                showError(exception.message ?: "Could not download the screenshot.")
            } catch (exception: IllegalArgumentException) {
                showError(exception.message ?: "The relay URL is invalid.")
            }
        }
    }

    private fun decodeScreenshot(imageData: ByteArray): Bitmap {
        val bounds = BitmapFactory.Options().apply { inJustDecodeBounds = true }
        BitmapFactory.decodeByteArray(imageData, 0, imageData.size, bounds)
        if (bounds.outWidth <= 0 || bounds.outHeight <= 0) {
            throw IOException("The downloaded screenshot is not a valid image.")
        }

        val targetWidth = (resources.displayMetrics.widthPixels * 2).coerceAtLeast(1)
        val targetHeight = (resources.displayMetrics.heightPixels * 2).coerceAtLeast(1)
        var sampleSize = 1
        while (
            bounds.outWidth / sampleSize > targetWidth ||
            bounds.outHeight / sampleSize > targetHeight
        ) {
            sampleSize *= 2
        }

        return BitmapFactory.decodeByteArray(
            imageData,
            0,
            imageData.size,
            BitmapFactory.Options().apply { inSampleSize = sampleSize }
        ) ?: throw IOException("The downloaded screenshot could not be decoded.")
    }

    private fun showScreenshot(bitmap: Bitmap) {
        val image = ImageView(this).apply {
            setImageBitmap(bitmap)
            adjustViewBounds = true
            scaleType = ImageView.ScaleType.FIT_CENTER
        }
        val imageScroll = ScrollView(this).apply {
            isFillViewport = true
            setPadding(dp(8), dp(8), dp(8), dp(8))
            addView(
                image,
                ViewGroup.LayoutParams(
                    ViewGroup.LayoutParams.MATCH_PARENT,
                    ViewGroup.LayoutParams.WRAP_CONTENT
                )
            )
        }
        val dialog = AlertDialog.Builder(this)
            .setTitle("Desktop screenshot")
            .setView(imageScroll)
            .setPositiveButton("Close", null)
            .create()
        dialog.setOnDismissListener {
            image.setImageDrawable(null)
            if (!bitmap.isRecycled) bitmap.recycle()
        }
        dialog.show()
    }

    private fun submitAnswer(
        requestId: String,
        send: (CommunicatorApi) -> Unit
    ) {
        val endpoint = relayUrl
        val token = accessToken
        if (endpoint.isNullOrBlank() || token.isNullOrBlank()) {
            statusError = "Pair this device before sending a response."
            render()
            return
        }

        isLoading = true
        render()
        ioExecutor.execute {
            try {
                send(CommunicatorApi(endpoint, token))
                runOnUiThread {
                    isLoading = false
                    statusError = null
                    Toast.makeText(this, "Response sent.", Toast.LENGTH_SHORT).show()
                    render()
                    refreshInbox()
                }
            } catch (exception: IOException) {
                showError(exception.message ?: "Could not send your response.")
            } catch (exception: JSONException) {
                showError("The relay returned an invalid response.")
            } catch (exception: IllegalArgumentException) {
                showError(exception.message ?: "The relay URL is invalid.")
            }
        }
    }

    private fun showError(message: String) {
        runOnUiThread {
            if (isFinishing || isDestroyed) return@runOnUiThread
            isLoading = false
            statusError = message
            render()
            Toast.makeText(this, message, Toast.LENGTH_LONG).show()
        }
    }

    private fun card(): LinearLayout =
        LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(dp(16), dp(16), dp(16), dp(16))
            background = roundedBackground(Color.WHITE, COLOR_BORDER, 18)
            elevation = dp(2).toFloat()
        }

    private fun label(
        value: String,
        sizeSp: Float,
        color: Int,
        bold: Boolean = false
    ): TextView =
        TextView(this).apply {
            text = value
            textSize = sizeSp
            setTextColor(color)
            if (bold) setTypeface(typeface, Typeface.BOLD)
            setLineSpacing(dp(2).toFloat(), 1f)
        }

    private fun actionButton(
        title: String,
        primary: Boolean,
        onClick: () -> Unit
    ): Button =
        Button(this).apply {
            text = title
            isAllCaps = false
            minHeight = dp(48)
            backgroundTintList = ColorStateList.valueOf(
                if (primary) COLOR_PRIMARY else COLOR_SECONDARY
            )
            setTextColor(if (primary) Color.WHITE else COLOR_PRIMARY)
            setOnClickListener { onClick() }
        }

    private fun roundedBackground(
        fillColor: Int,
        strokeColor: Int,
        radiusDp: Int
    ): GradientDrawable =
        GradientDrawable().apply {
            setColor(fillColor)
            cornerRadius = dp(radiusDp).toFloat()
            setStroke(dp(1), strokeColor)
        }

    private fun spacedParams(
        top: Int = 0,
        bottom: Int = 0
    ): LinearLayout.LayoutParams =
        LinearLayout.LayoutParams(
            ViewGroup.LayoutParams.MATCH_PARENT,
            ViewGroup.LayoutParams.WRAP_CONTENT
        ).apply {
            topMargin = dp(top)
            bottomMargin = dp(bottom)
        }

    private fun dp(value: Int): Int =
        (value * resources.displayMetrics.density).toInt()

    companion object {
        const val PREFERENCES_NAME = "relay_settings"
        const val KEY_RELAY_URL = "relay_url"
        const val KEY_DEVICE_ID = "device_id"
        const val EXTRA_REQUEST_ID = "in.co.rithamic.devicebridge.REQUEST_ID"
        const val IDLE_POLL_INTERVAL_MS = 30_000L
        const val ACTIVE_POLL_INTERVAL_MS = 1_000L
        const val REQUEST_NOTIFICATION_PERMISSION = 1001
        const val PAIRING_QR_TYPE = "device-bridge-pairing"
        const val PAIRING_QR_VERSION = 1
        const val MAX_PAIRING_QR_LENGTH = 4096

        val COLOR_BACKGROUND = Color.rgb(244, 246, 250)
        val COLOR_TEXT = Color.rgb(32, 38, 51)
        val COLOR_MUTED = Color.rgb(102, 111, 130)
        val COLOR_PRIMARY = Color.rgb(55, 89, 199)
        val COLOR_SECONDARY = Color.rgb(232, 237, 250)
        val COLOR_BORDER = Color.rgb(226, 230, 238)
        val COLOR_INPUT = Color.rgb(250, 251, 253)
        val COLOR_ERROR = Color.rgb(177, 42, 55)
    }
}

private data class PairingQrDetails(
    val relayUrl: String,
    val pairingCode: String
)

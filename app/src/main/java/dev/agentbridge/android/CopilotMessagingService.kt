package dev.agentbridge.android

import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.os.Build
import android.util.Log
import dev.agentbridge.android.data.PushTokenRegistration
import com.google.firebase.messaging.FirebaseMessagingService
import com.google.firebase.messaging.RemoteMessage

class CopilotMessagingService : FirebaseMessagingService() {
    override fun onNewToken(token: String) {
        super.onNewToken(token)
        PushTokenRegistration.register(applicationContext, token)
    }

    override fun onMessageReceived(message: RemoteMessage) {
        super.onMessageReceived(message)

        val kind = message.data["kind"]
        val notification = notificationText(kind)
        if (notification == null) {
            Log.w(TAG, "Ignoring push message with an unsupported or missing kind.")
            return
        }

        showNotification(
            kind = kind!!,
            requestId = message.data["requestId"],
            title = notification.first,
            body = notification.second
        )
    }

    private fun showNotification(
        kind: String,
        requestId: String?,
        title: String,
        body: String
    ) {
        val manager = getSystemService(Context.NOTIFICATION_SERVICE) as NotificationManager
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            manager.createNotificationChannel(
                NotificationChannel(
                    CHANNEL_ID,
                    "Copilot updates",
                    NotificationManager.IMPORTANCE_HIGH
                ).apply {
                    description = "Questions and completion updates from Copilot CLI"
                }
            )
        }

        val intent = Intent(this, MainActivity::class.java).apply {
            flags = Intent.FLAG_ACTIVITY_CLEAR_TOP or Intent.FLAG_ACTIVITY_SINGLE_TOP
            requestId?.let { putExtra(MainActivity.EXTRA_REQUEST_ID, it) }
        }
        val pendingIntent = PendingIntent.getActivity(
            this,
            requestId?.hashCode() ?: kind.hashCode(),
            intent,
            PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE
        )
        val notification = android.app.Notification.Builder(this, CHANNEL_ID)
            .setSmallIcon(android.R.drawable.stat_notify_chat)
            .setContentTitle(title)
            .setContentText(body)
            .setContentIntent(pendingIntent)
            .setAutoCancel(true)
            .build()

        manager.notify(requestId?.hashCode() ?: System.currentTimeMillis().toInt(), notification)
    }

    private fun notificationText(kind: String?): Pair<String, String>? =
        when (kind) {
            "question", "stuck" ->
                "Copilot needs your input" to "Open the app to review and respond."
            "completed" ->
                "Copilot job completed" to "Open the app to view the update."
            "screenshot" ->
                "Desktop screenshot is ready" to "Open the app and tap View screenshot."
            else -> null
        }

    private companion object {
        const val CHANNEL_ID = "copilot_updates"
        const val TAG = "CopilotMessagingService"
    }
}

package dev.agentbridge.android.data

data class AnswerChoice(
    val id: String,
    val label: String
)

data class PendingRequest(
    val id: String,
    val title: String,
    val question: String,
    val choices: List<AnswerChoice>,
    val allowsFreeText: Boolean,
    val expiresAt: String?
)

data class ActivityEvent(
    val id: String,
    val title: String,
    val summary: String,
    val createdAt: String?,
    val screenshotId: String? = null
)

data class HostPresence(
    val online: Boolean,
    val lastSeenAt: String?
)

data class InboxSnapshot(
    val pendingRequests: List<PendingRequest>,
    val recentEvents: List<ActivityEvent>,
    val hostStatus: HostPresence? = null
)

data class PairingResult(
    val accessToken: String,
    val deviceId: String
)

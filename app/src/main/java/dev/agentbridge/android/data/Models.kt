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

data class ActiveTaskProgress(
    val id: String,
    val kind: String,
    val status: String,
    val phase: String,
    val message: String,
    val output: String,
    val actions: List<String>,
    val createdAt: String,
    val updatedAt: String
)

data class CopilotSessionSummary(
    val sessionId: String,
    val isCurrent: Boolean,
    val taskCount: Int,
    val preview: String,
    val startedAt: String,
    val lastActivityAt: String
)

data class CopilotSessionsSnapshot(
    val currentSessionId: String?,
    val totalCount: Int,
    val sessions: List<CopilotSessionSummary>
)

data class CopilotSessionTask(
    val id: String,
    val instruction: String,
    val status: String,
    val summary: String?,
    val output: String,
    val createdAt: String,
    val completedAt: String?
)

data class CopilotSessionDetail(
    val sessionId: String,
    val isCurrent: Boolean,
    val totalTaskCount: Int,
    val offset: Int,
    val hasMore: Boolean,
    val tasks: List<CopilotSessionTask>
)

data class HostPresence(
    val online: Boolean,
    val lastSeenAt: String?
)

data class InboxSnapshot(
    val pendingRequests: List<PendingRequest>,
    val recentEvents: List<ActivityEvent>,
    val hostStatus: HostPresence? = null,
    val activeTask: ActiveTaskProgress? = null
)

data class PairingResult(
    val accessToken: String,
    val deviceId: String
)

internal fun InboxSnapshot.hasSameVisibleContentAs(other: InboxSnapshot): Boolean =
    pendingRequests == other.pendingRequests &&
        recentEvents == other.recentEvents &&
        hostStatus.hasSameVisibleContentAs(other.hostStatus) &&
        activeTask.hasSameVisibleContentAs(other.activeTask)

private fun HostPresence?.hasSameVisibleContentAs(other: HostPresence?): Boolean =
    when {
        this == null || other == null -> this == other
        online != other.online -> false
        online -> true
        else -> lastSeenAt == other.lastSeenAt
    }

private fun ActiveTaskProgress?.hasSameVisibleContentAs(
    other: ActiveTaskProgress?
): Boolean =
    when {
        this == null || other == null -> this == other
        else -> copy(updatedAt = other.updatedAt) == other
    }

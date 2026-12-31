package dev.agentbridge.android.data

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class InboxSnapshotVisibilityTest {
    @Test
    fun heartbeatAndProgressTimestampsDoNotChangeVisibleContent() {
        val before = snapshot()
        val after = before.copy(
            hostStatus = HostPresence(true, "2026-01-01T10:00:01.500Z"),
            activeTask = before.activeTask?.copy(updatedAt = "2026-01-01T10:00:01.500Z")
        )

        assertTrue(before.hasSameVisibleContentAs(after))
    }

    @Test
    fun approvalAndTaskStateChangesRemainVisible() {
        val before = snapshot()
        val request = PendingRequest(
            id = "request-1",
            title = "Approve desktop action",
            question = "Approve the click?",
            choices = listOf(AnswerChoice("approve", "Approve")),
            allowsFreeText = false,
            expiresAt = "2026-01-01T10:30:00Z"
        )

        assertFalse(
            before.hasSameVisibleContentAs(
                before.copy(pendingRequests = listOf(request))
            )
        )
        assertFalse(
            before.hasSameVisibleContentAs(
                before.copy(activeTask = before.activeTask?.copy(phase = "executing"))
            )
        )
        assertFalse(
            before.hasSameVisibleContentAs(
                before.copy(hostStatus = HostPresence(false, "2026-01-01T10:00:00Z"))
            )
        )
    }

    @Test
    fun offlineLastSeenChangesRemainVisible() {
        val before = InboxSnapshot(
            pendingRequests = emptyList(),
            recentEvents = emptyList(),
            hostStatus = HostPresence(false, "2026-01-01T10:00:00Z")
        )
        val after = before.copy(
            hostStatus = HostPresence(false, "2026-01-01T09:59:00Z")
        )

        assertFalse(before.hasSameVisibleContentAs(after))
    }

    private fun snapshot() = InboxSnapshot(
        pendingRequests = emptyList(),
        recentEvents = emptyList(),
        hostStatus = HostPresence(true, "2026-01-01T10:00:00Z"),
        activeTask = ActiveTaskProgress(
            id = "task-1",
            kind = "desktop",
            status = "running",
            phase = "waiting_for_approval",
            message = "Waiting for your approval.",
            output = "{\"action\":\"click\"}",
            actions = listOf("Proposed: Click the Start button."),
            createdAt = "2026-01-01T09:59:00Z",
            updatedAt = "2026-01-01T10:00:00Z"
        )
    )
}

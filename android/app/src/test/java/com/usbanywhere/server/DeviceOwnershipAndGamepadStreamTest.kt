package com.usbanywhere.server

import java.util.concurrent.CopyOnWriteArrayList
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.CoroutineStart
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withContext
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class DeviceOwnershipAndGamepadStreamTest {

    @Test
    fun gamepadClaimAtomicallyBlocksRawUsbIpAndPreemptsActiveRawOwner() {
        val coordinator = DeviceOwnershipCoordinator<String>()
        val rawClosedLatch = CountDownLatch(1)
        val rawCloseFinished = AtomicBoolean(false)

        val rawConn =
            coordinator.tryAcquire(
                busId = "1-5",
                identity = "dev-1-5",
                hardwareId = "2dc8:310b",
                ownerKind = ExclusiveOwnerKind.RAW_USBIP,
                requestClose = {
                    Thread {
                        Thread.sleep(60)
                        coordinator.release(
                            busId = "1-5",
                            expectedConnection = "raw-conn",
                            closeResources = {
                                Thread.sleep(40)
                                rawCloseFinished.set(true)
                            },
                        )
                        rawClosedLatch.countDown()
                    }
                        .start()
                },
                openConnection = { "raw-conn" },
            )
        assertEquals("raw-conn", rawConn)

        // Updating gamepad claims atomically blocks new raw USB/IP acquires and preempts active raw
        // owner
        val preempted = coordinator.updateGamepadClaimedHardwareIds(setOf("2dc8:310b"))
        assertEquals(listOf("1-5"), preempted)
        assertTrue(coordinator.isClaimedByGamepad("2DC8:310B"))

        // Gamepad acquisition waits cleanly for raw owner to finish closing its USB handle
        val gamepadConn =
            coordinator.tryAcquire(
                busId = "1-5",
                identity = "dev-1-5",
                hardwareId = "2dc8:310b",
                ownerKind = ExclusiveOwnerKind.GAMEPAD_SLOT,
                requestClose = {},
                preemptTimeoutMs = 1_500L,
                openConnection = {
                    assertTrue(
                        "Raw connection must finish closeResources before gamepad opens handle",
                        rawCloseFinished.get(),
                    )
                    "gamepad-conn"
                },
            )
        assertEquals("gamepad-conn", gamepadConn)
        assertTrue(rawClosedLatch.await(2, TimeUnit.SECONDS))

        // While gamepad lease holds the claim, raw USB/IP cannot acquire even after gamepad
        // releases
        coordinator.release("1-5", expectedConnection = "gamepad-conn")
        val rejectedRaw =
            coordinator.tryAcquire(
                busId = "1-5",
                identity = "dev-1-5",
                hardwareId = "2dc8:310b",
                ownerKind = ExclusiveOwnerKind.RAW_USBIP,
                requestClose = {},
                openConnection = { "should-not-open" },
            )
        assertNull(rejectedRaw)

        // Once gamepad claims are cleared, raw USB/IP can acquire again
        coordinator.updateGamepadClaimedHardwareIds(emptySet())
        assertFalse(coordinator.isClaimedByGamepad("2dc8:310b"))
        val reacquiredRaw =
            coordinator.tryAcquire(
                busId = "1-5",
                identity = "dev-1-5",
                hardwareId = "2dc8:310b",
                ownerKind = ExclusiveOwnerKind.RAW_USBIP,
                requestClose = {},
                openConnection = { "raw-conn-2" },
            )
        assertEquals("raw-conn-2", reacquiredRaw)
    }

    @Test
    fun rawAcquireMidOpenRollsBackIfGamepadClaimArrivesConcurrently() {
        val coordinator = DeviceOwnershipCoordinator<String>()
        val openEntered = CountDownLatch(1)
        val allowOpenFinish = CountDownLatch(1)
        val rolledBack = AtomicBoolean(false)
        var rawResult: String? = "unset"

        val rawThread = Thread {
            rawResult =
                coordinator.tryAcquire(
                    busId = "1-6",
                    identity = "dev-1-6",
                    hardwareId = "045e:028e",
                    ownerKind = ExclusiveOwnerKind.RAW_USBIP,
                    requestClose = {},
                    openConnection = {
                        openEntered.countDown()
                        assertTrue(allowOpenFinish.await(2, TimeUnit.SECONDS))
                        "raw-mid-open"
                    },
                    onRollback = { rolledBack.set(true) },
                )
        }
        rawThread.start()
        assertTrue(openEntered.await(2, TimeUnit.SECONDS))

        coordinator.updateGamepadClaimedHardwareIds(setOf("045e:028e"))
        allowOpenFinish.countDown()
        rawThread.join(2000)

        assertNull(rawResult)
        assertTrue(rolledBack.get())
        assertFalse(coordinator.isAttached("1-6"))
    }

    @Test
    fun reconfigurationDrainsOldStreamUsbReleaseBeforeReplacementStreamAcquires() = runBlocking {
        val coordinator = DeviceOwnershipCoordinator<String>()
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
        val events = CopyOnWriteArrayList<String>()
        val generation = AtomicInteger(0)
        val gen1Running = CountDownLatch(1)
        val gen2Running = CountDownLatch(1)
        val acquireFailures = AtomicInteger(0)

        lateinit var orchestrator: GamepadStreamOrchestrator
        orchestrator =
            GamepadStreamOrchestrator(
                scopeProvider = { scope },
                drainTimeoutMs = 1_500L,
                onReconcile = { orch ->
                    if (!orch.hasActiveStream("dev-1")) {
                        val gen = generation.incrementAndGet()
                        val job =
                            scope.launch(start = CoroutineStart.LAZY) {
                                val myJob = coroutineContext[Job]
                                val conn =
                                    coordinator.tryAcquire(
                                        busId = "1-7",
                                        identity = "dev-1",
                                        hardwareId = "2dc8:310b",
                                        ownerKind = ExclusiveOwnerKind.GAMEPAD_SLOT,
                                        requestClose = { myJob?.cancel() },
                                        openConnection = { "conn-$gen" },
                                    )
                                if (conn == null) {
                                    acquireFailures.incrementAndGet()
                                    orch.onStreamFinished("dev-1", myJob, triggerReconcile = false)
                                    return@launch
                                }
                                events.add("acquired-$gen")
                                if (gen == 1) gen1Running.countDown()
                                if (gen == 2) gen2Running.countDown()
                                try {
                                    delay(60_000L)
                                } finally {
                                    withContext(NonCancellable) {
                                        // Simulate slow USB bulkTransfer/close teardown
                                        delay(80L)
                                        coordinator.release("1-7", expectedConnection = conn)
                                        events.add("released-$gen")
                                        orch.onStreamFinished(
                                            "dev-1",
                                            myJob,
                                            triggerReconcile = false,
                                        )
                                    }
                                }
                            }
                        orch.registerStream("dev-1", job)
                        job.start()
                    }
                },
            )

        try {
            orchestrator.requestReconcile()
            assertTrue(gen1Running.await(2, TimeUnit.SECONDS))

            // Simulate RECONFIGURE: stop old streams and immediately request reconcile
            orchestrator.stopAllStreams()
            orchestrator.requestReconcile()

            assertTrue(gen2Running.await(2, TimeUnit.SECONDS))
            assertEquals(0, acquireFailures.get())
            assertEquals(listOf("acquired-1", "released-1", "acquired-2"), events)
        } finally {
            orchestrator.reset()
            scope.cancel()
        }
    }

    @Test
    fun slowStreamExceedingDrainTimeoutTriggersImmediateRecoveryOnRelease() = runBlocking {
        val coordinator = DeviceOwnershipCoordinator<String>()
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
        val generation = AtomicInteger(0)
        val gen1Running = CountDownLatch(1)
        val recoveredLatch = CountDownLatch(1)
        val activeBindings = AtomicBoolean(true)

        lateinit var orchestrator: GamepadStreamOrchestrator
        orchestrator =
            GamepadStreamOrchestrator(
                scopeProvider = { scope },
                drainTimeoutMs = 40L, // deliberately shorter than gen 1's 150ms teardown
                onReconcile = { orch ->
                    if (!activeBindings.get() || orch.hasActiveStream("dev-2"))
                        return@GamepadStreamOrchestrator
                    val gen = generation.incrementAndGet()
                    val job =
                        scope.launch(start = CoroutineStart.LAZY) {
                            val myJob = coroutineContext[Job]
                            val conn =
                                coordinator.tryAcquire(
                                    busId = "1-8",
                                    identity = "dev-2",
                                    hardwareId = "2dc8:310b",
                                    ownerKind = ExclusiveOwnerKind.GAMEPAD_SLOT,
                                    requestClose = { myJob?.cancel() },
                                    preemptTimeoutMs = 10L,
                                    openConnection = { "conn-$gen" },
                                )
                            if (conn == null) {
                                orch.onStreamFinished("dev-2", myJob, triggerReconcile = false)
                                return@launch
                            }
                            if (gen == 1) {
                                gen1Running.countDown()
                            } else {
                                recoveredLatch.countDown()
                            }
                            try {
                                delay(60_000L)
                            } finally {
                                withContext(NonCancellable) {
                                    if (gen == 1) delay(150L)
                                    coordinator.release("1-8", expectedConnection = conn)
                                    orch.onStreamFinished(
                                        "dev-2",
                                        myJob,
                                        triggerReconcile = activeBindings.get(),
                                    )
                                }
                            }
                        }
                    orch.registerStream("dev-2", job)
                    job.start()
                },
            )

        try {
            orchestrator.requestReconcile()
            assertTrue(gen1Running.await(2, TimeUnit.SECONDS))

            orchestrator.stopAllStreams()
            orchestrator.requestReconcile()

            // Even though gen 1 exceeded drainTimeoutMs, its finally block triggers immediate
            // reconciliation so recovery completes in ~200ms rather than stalling 10 seconds.
            assertTrue(recoveredLatch.await(2, TimeUnit.SECONDS))
            assertNotNull(coordinator.ownerFor("1-8"))
        } finally {
            activeBindings.set(false)
            orchestrator.reset()
            scope.cancel()
        }
    }
}

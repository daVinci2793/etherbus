package com.usbanywhere.server

import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.withTimeoutOrNull

/**
 * Serializes gamepad stream start/stop/reconfiguration transitions so canceled streams finish
 * releasing their USB handles before replacement streams acquire the same device.
 */
internal class GamepadStreamOrchestrator(
    private val scopeProvider: () -> CoroutineScope,
    private val drainTimeoutMs: Long = DEFAULT_DRAIN_TIMEOUT_MS,
    private val onReconcile: (GamepadStreamOrchestrator) -> Unit,
) {
    companion object {
        const val DEFAULT_DRAIN_TIMEOUT_MS = 1_500L
    }

    private val lock = Any()
    private val activeStreams = mutableMapOf<String, Job>()
    private val drainingJobs = mutableSetOf<Job>()
    private var reconcileJob: Job? = null
    private var reconcilePending = false

    fun hasActiveStream(deviceKey: String): Boolean =
        synchronized(lock) { activeStreams[deviceKey]?.isActive == true }

    fun activeStreamKeys(): Set<String> = synchronized(lock) { activeStreams.keys.toSet() }

    fun registerStream(deviceKey: String, job: Job) {
        synchronized(lock) {
            activeStreams[deviceKey]?.let { previous ->
                if (previous !== job) {
                    previous.cancel()
                    drainingJobs.add(previous)
                }
            }
            activeStreams[deviceKey] = job
        }
    }

    fun cancelStream(deviceKey: String) {
        synchronized(lock) {
            activeStreams.remove(deviceKey)?.let { job ->
                job.cancel()
                drainingJobs.add(job)
            }
        }
    }

    fun stopAllStreams(): List<Job> {
        return synchronized(lock) {
            val stopped = activeStreams.values.toList()
            for (job in stopped) {
                job.cancel()
                drainingJobs.add(job)
            }
            activeStreams.clear()
            stopped
        }
    }

    /**
     * Marks a stream finished after its finally block has closed the USB handle. Optionally
     * triggers an immediate reconciliation pass so slow-releasing streams recover without waiting
     * for the periodic lease renewal.
     */
    fun onStreamFinished(deviceKey: String, job: Job?, triggerReconcile: Boolean) {
        synchronized(lock) {
            if (job != null) {
                if (activeStreams[deviceKey] === job) {
                    activeStreams.remove(deviceKey)
                }
                drainingJobs.remove(job)
            } else {
                activeStreams.remove(deviceKey)
            }
        }
        if (triggerReconcile) {
            requestReconcile()
        }
    }

    fun requestReconcile() {
        synchronized(lock) {
            reconcilePending = true
            if (reconcileJob?.isActive == true) return
            val scope = scopeProvider()
            if (!scope.isActive) {
                reconcilePending = false
                return
            }
            reconcileJob = scope.launch { runReconcileLoop() }
        }
    }

    fun reset() {
        synchronized(lock) {
            reconcilePending = false
            reconcileJob?.cancel()
            reconcileJob = null
            for (job in activeStreams.values) {
                job.cancel()
            }
            activeStreams.clear()
            for (job in drainingJobs) {
                job.cancel()
            }
            drainingJobs.clear()
        }
    }

    private suspend fun runReconcileLoop() {
        val myJob = currentCoroutineContext()[Job]
        try {
            while (true) {
                val toDrain: List<Job> =
                    synchronized(lock) {
                        if (!reconcilePending) {
                            if (reconcileJob === myJob) reconcileJob = null
                            return
                        }
                        reconcilePending = false
                        drainingJobs.removeAll { it.isCompleted }
                        drainingJobs.toList()
                    }

                if (toDrain.isNotEmpty()) {
                    withTimeoutOrNull(drainTimeoutMs) {
                        for (job in toDrain) {
                            job.join()
                        }
                    }
                    synchronized(lock) { drainingJobs.removeAll { it.isCompleted } }
                }

                onReconcile(this)
            }
        } finally {
            synchronized(lock) {
                if (reconcileJob === myJob) reconcileJob = null
            }
        }
    }
}

package com.usbanywhere.server

import java.util.concurrent.ArrayBlockingQueue
import java.util.concurrent.Future
import java.util.concurrent.ThreadPoolExecutor
import java.util.concurrent.TimeUnit

internal fun boundedControlExecutor(name: String, capacity: Int = 32): ThreadPoolExecutor =
    ThreadPoolExecutor(
        1,
        1,
        0,
        TimeUnit.MILLISECONDS,
        ArrayBlockingQueue(capacity),
        { task -> Thread(task, name) },
        ThreadPoolExecutor.AbortPolicy(),
    )

internal fun ThreadPoolExecutor.cancelAndRemove(future: Future<*>?) {
    if (future == null) return
    future.cancel(false)
    if (future is Runnable) {
        remove(future)
    } else {
        purge()
    }
}

package com.usbanywhere.server

import java.util.concurrent.ArrayBlockingQueue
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

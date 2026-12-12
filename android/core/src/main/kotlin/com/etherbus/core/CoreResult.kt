package com.etherbus.core

/**
 * Explicit discriminated result type for pure domain operations (Constitution Article I.2).
 * Expected validation and protocol errors return Fail instead of throwing unchecked exceptions.
 */
sealed interface CoreResult<out T> {
    data class Ok<T>(val value: T) : CoreResult<T>

    data class Fail(val errorCode: String, val errorMessage: String) : CoreResult<Nothing>

    val isSuccess: Boolean
        get() = this is Ok

    fun getOrNull(): T? = (this as? Ok)?.value
}

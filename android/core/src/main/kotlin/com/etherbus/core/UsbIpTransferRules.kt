package com.etherbus.core

object UsbIpTransferRules {
    fun completionStatus(
        status: Int,
        transferFlags: Int,
        isIn: Boolean,
        isIso: Boolean,
        requestedLength: Int,
        actualLength: Int,
    ): Int =
        if (
            status == 0 &&
                isIn &&
                !isIso &&
                transferFlags and 0x01 != 0 &&
                actualLength < requestedLength
        ) {
            -121 // Linux EREMOTEIO for URB_SHORT_NOT_OK.
        } else {
            status
        }
}

package com.tabextend.client.network

import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.hardware.usb.UsbAccessory
import android.hardware.usb.UsbManager
import android.os.ParcelFileDescriptor
import java.io.FileInputStream
import java.io.FileOutputStream

/**
 * Handles direct Android Open Accessory (AOA 2.0) USB transport when connected to a
 * Windows host without ADB debugging enabled, plus ADB reverse detection.
 */
class UsbAccessoryTransport(private val context: Context) {
    private val usbManager: UsbManager? = context.getSystemService(Context.USB_SERVICE) as? UsbManager

    fun findConnectedAccessory(): UsbAccessory? {
        val list = usbManager?.accessoryList ?: return null
        return list.firstOrNull {
            it.manufacturer.equals("TabExtend", ignoreCase = true)
        }
    }

    fun hasPermission(accessory: UsbAccessory): Boolean =
        usbManager?.hasPermission(accessory) == true

    fun requestPermission(accessory: UsbAccessory, action: String) {
        val intent = PendingIntent.getBroadcast(
            context,
            0,
            Intent(action).setPackage(context.packageName),
            PendingIntent.FLAG_MUTABLE
        )
        usbManager?.requestPermission(accessory, intent)
    }

    fun openStreams(accessory: UsbAccessory): AccessoryConnection? {
        val pfd = usbManager?.openAccessory(accessory) ?: return null
        val fd = pfd.fileDescriptor
        return AccessoryConnection(pfd, FileInputStream(fd), FileOutputStream(fd))
    }

    class AccessoryConnection(
        private val pfd: ParcelFileDescriptor,
        val input: FileInputStream,
        val output: FileOutputStream
    ) : AutoCloseable {
        override fun close() {
            runCatching { input.close() }
            runCatching { output.close() }
            runCatching { pfd.close() }
        }
    }
}

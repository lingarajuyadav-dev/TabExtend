package com.tabextend.client.network

import android.content.Context
import android.net.nsd.NsdManager
import android.net.nsd.NsdServiceInfo
import android.net.wifi.WifiManager
import com.tabextend.client.protocol.DiscoveredHost
import com.tabextend.client.protocol.ProtocolConstants
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.withContext
import org.json.JSONObject
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.Socket
import java.nio.ByteBuffer
import java.nio.ByteOrder
import java.util.UUID

class HostDiscoveryClient(private val context: Context) {
    private val _hosts = MutableStateFlow<List<DiscoveredHost>>(emptyList())
    val hosts: StateFlow<List<DiscoveredHost>> = _hosts

    private val discoveredMap = LinkedHashMap<String, DiscoveredHost>()
    private var nsdManager: NsdManager? = null
    private var nsdListener: NsdManager.DiscoveryListener? = null
    private var multicastLock: WifiManager.MulticastLock? = null

    fun startNsdDiscovery() {
        stopNsdDiscovery()
        runCatching {
            val wifi = context.applicationContext.getSystemService(Context.WIFI_SERVICE) as? WifiManager
            multicastLock = wifi?.createMulticastLock("TabExtendMdns")?.apply {
                setReferenceCounted(true)
                acquire()
            }

            val mgr = context.getSystemService(Context.NSD_SERVICE) as NsdManager
            nsdManager = mgr
            val listener = object : NsdManager.DiscoveryListener {
                override fun onDiscoveryStarted(regType: String) {}
                override fun onServiceFound(serviceInfo: NsdServiceInfo) {
                    if (!serviceInfo.serviceType.contains("_tabextend")) return
                    mgr.resolveService(serviceInfo, object : NsdManager.ResolveListener {
                        override fun onResolveFailed(si: NsdServiceInfo, errorCode: Int) {}
                        override fun onServiceResolved(si: NsdServiceInfo) {
                            val ip = si.host?.hostAddress ?: return
                            val id = si.attributes["id"]?.toString(Charsets.UTF_8) ?: ip
                            val fp = si.attributes["fp"]?.toString(Charsets.UTF_8) ?: ""
                            addOrUpdateHost(
                                DiscoveredHost(
                                    hostId = id,
                                    hostName = si.serviceName,
                                    address = ip,
                                    controlPort = si.port,
                                    videoPort = ProtocolConstants.VIDEO_UDP_PORT,
                                    tlsFingerprintSha256 = fp,
                                    virtualDisplayAvailable = true,
                                    supportsHevc = true,
                                    isUsb = false
                                )
                            )
                        }
                    })
                }
                override fun onServiceLost(serviceInfo: NsdServiceInfo) {}
                override fun onDiscoveryStopped(serviceType: String) {}
                override fun onStartDiscoveryFailed(serviceType: String, errorCode: Int) {}
                override fun onStopDiscoveryFailed(serviceType: String, errorCode: Int) {}
            }
            nsdListener = listener
            mgr.discoverServices(ProtocolConstants.MDNS_SERVICE_TYPE, NsdManager.PROTOCOL_DNS_SD, listener)
        }
    }

    fun stopNsdDiscovery() {
        runCatching {
            nsdListener?.let { nsdManager?.stopServiceDiscovery(it) }
        }
        nsdListener = null
        runCatching {
            if (multicastLock?.isHeld == true) multicastLock?.release()
        }
        multicastLock = null
    }

    suspend fun scanOnce(clientId: String) = withContext(Dispatchers.IO) {
        // 1. Probe USB ADB tunnel on 127.0.0.1:38601
        val usbAvailable = runCatching {
            Socket().use { s ->
                s.connect(InetSocketAddress("127.0.0.1", ProtocolConstants.CONTROL_TCP_PORT), 200)
                true
            }
        }.getOrDefault(false)

        if (usbAvailable) {
            addOrUpdateHost(
                DiscoveredHost(
                    hostId = "usb-adb-local",
                    hostName = "Windows PC (USB Cable)",
                    address = "127.0.0.1",
                    controlPort = ProtocolConstants.CONTROL_TCP_PORT,
                    videoPort = ProtocolConstants.VIDEO_UDP_PORT,
                    tlsFingerprintSha256 = "",
                    virtualDisplayAvailable = true,
                    supportsHevc = true,
                    isUsb = true
                )
            )
        } else {
            synchronized(discoveredMap) {
                if (discoveredMap.remove("usb-adb-local") != null) {
                    _hosts.value = discoveredMap.values.toList()
                }
            }
        }

        // 2. UDP broadcast probe on 255.255.255.255:38600
        runCatching {
            DatagramSocket().use { sock ->
                sock.broadcast = true
                sock.soTimeout = 700
                val json = JSONObject().apply {
                    put("protocolVersion", ProtocolConstants.PROTOCOL_VERSION)
                    put("clientId", clientId)
                    put("nonce", UUID.randomUUID().toString().take(8))
                }.toString().toByteArray(Charsets.UTF_8)

                val probe = ByteBuffer.allocate(4 + json.size).order(ByteOrder.LITTLE_ENDIAN)
                    .putInt(ProtocolConstants.DISCOVERY_MAGIC)
                    .put(json)
                    .array()

                val broadcastAddr = InetAddress.getByName("255.255.255.255")
                sock.send(DatagramPacket(probe, probe.size, broadcastAddr, ProtocolConstants.DISCOVERY_UDP_PORT))

                val recvBuf = ByteArray(4096)
                val deadline = System.currentTimeMillis() + 900L
                while (System.currentTimeMillis() < deadline) {
                    val pkt = DatagramPacket(recvBuf, recvBuf.size)
                    try {
                        sock.receive(pkt)
                        val host = DiscoveredHost.fromAnnouncementBytes(
                            pkt.data.copyOf(pkt.length),
                            pkt.address.hostAddress ?: ""
                        )
                        if (host != null) addOrUpdateHost(host)
                    } catch (_: Exception) {
                        break
                    }
                }
            }
        }
    }

    private fun addOrUpdateHost(host: DiscoveredHost) {
        synchronized(discoveredMap) {
            discoveredMap[host.hostId] = host
            _hosts.value = discoveredMap.values.toList()
        }
    }
}

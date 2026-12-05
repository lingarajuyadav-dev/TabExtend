package com.tabextend.client.ui

import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Computer
import androidx.compose.material.icons.filled.DisplaySettings
import androidx.compose.material.icons.filled.Refresh
import androidx.compose.material.icons.filled.Settings
import androidx.compose.material.icons.filled.Usb
import androidx.compose.material.icons.filled.Wifi
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Button
import androidx.compose.material3.Card
import androidx.compose.material3.CardDefaults
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TopAppBar
import androidx.compose.material3.TopAppBarDefaults
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.tabextend.client.data.ClientSettings
import com.tabextend.client.network.SessionState
import com.tabextend.client.protocol.DiscoveredHost
import com.tabextend.client.protocol.ProtocolConstants

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun MainScreen(
    hosts: List<DiscoveredHost>,
    settings: ClientSettings,
    sessionState: SessionState,
    onRefreshHosts: () -> Unit,
    onConnectHost: (DiscoveredHost) -> Unit,
    onOpenSettings: () -> Unit
) {
    var showManualIpDialog by remember { mutableStateOf(false) }
    var manualIp by remember(settings.lastHostIp) { mutableStateOf(settings.lastHostIp.ifBlank { "192.168.1." }) }

    Scaffold(
        topBar = {
            TopAppBar(
                colors = TopAppBarDefaults.topAppBarColors(containerColor = Color(0xFF0F172A)),
                title = {
                    Row(verticalAlignment = Alignment.CenterVertically) {
                        Box(
                            modifier = Modifier
                                .size(36.dp)
                                .clip(RoundedCornerShape(10.dp))
                                .background(Color(0xFF2563EB)),
                            contentAlignment = Alignment.Center
                        ) {
                            Icon(Icons.Default.DisplaySettings, contentDescription = null, tint = Color.White)
                        }
                        Spacer(Modifier.width(12.dp))
                        Column {
                            Text("TabExtend", fontWeight = FontWeight.Bold, fontSize = 20.sp)
                            Text("Extended Windows Display", fontSize = 12.sp, color = Color(0xFF94A3B8))
                        }
                    }
                },
                actions = {
                    IconButton(onClick = onRefreshHosts) {
                        Icon(Icons.Default.Refresh, contentDescription = "Scan Hosts")
                    }
                    IconButton(onClick = onOpenSettings) {
                        Icon(Icons.Default.Settings, contentDescription = "Settings")
                    }
                }
            )
        }
    ) { padding ->
        Column(
            modifier = Modifier
                .fillMaxSize()
                .padding(padding)
                .padding(20.dp)
        ) {
            // Status & Quick profile bar
            Card(
                colors = CardDefaults.cardColors(containerColor = Color(0xFF1E293B)),
                modifier = Modifier.fillMaxWidth()
            ) {
                Row(
                    modifier = Modifier
                        .fillMaxWidth()
                        .padding(16.dp),
                    horizontalArrangement = Arrangement.SpaceBetween,
                    verticalAlignment = Alignment.CenterVertically
                ) {
                    Column {
                        Text(
                            text = "${settings.resolution.width} × ${settings.resolution.height} @ ${settings.targetFps} Hz",
                            fontWeight = FontWeight.SemiBold,
                            fontSize = 16.sp
                        )
                        Text(
                            text = "${settings.codec.name} • ${settings.bitrateMbps} Mbps • ${settings.touchMode.label}",
                            color = Color(0xFF94A3B8),
                            fontSize = 13.sp
                        )
                    }
                    Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                        OutlinedButton(onClick = { showManualIpDialog = true }) {
                            Text("Manual IP")
                        }
                        OutlinedButton(onClick = onRefreshHosts) {
                            Text("Scan")
                        }
                    }
                }
            }

            if (sessionState is SessionState.Error) {
                Spacer(Modifier.height(12.dp))
                Card(colors = CardDefaults.cardColors(containerColor = Color(0xFF7F1D1D))) {
                    Text(
                        text = "Connection error: ${sessionState.message}",
                        color = Color(0xFFFECACA),
                        modifier = Modifier.padding(14.dp)
                    )
                }
            }

            Spacer(Modifier.height(18.dp))
            Text("Available Windows Hosts", fontWeight = FontWeight.SemiBold, fontSize = 16.sp)
            Spacer(Modifier.height(10.dp))

            if (hosts.isEmpty()) {
                Card(
                    colors = CardDefaults.cardColors(containerColor = Color(0xFF1E293B)),
                    modifier = Modifier.fillMaxWidth()
                ) {
                    Column(
                        modifier = Modifier
                            .fillMaxWidth()
                            .padding(28.dp),
                        horizontalAlignment = Alignment.CenterHorizontally
                    ) {
                        Icon(Icons.Default.Computer, contentDescription = null, modifier = Modifier.size(44.dp), tint = Color(0xFF64748B))
                        Spacer(Modifier.height(10.dp))
                        Text("No Windows hosts discovered yet", fontWeight = FontWeight.Medium)
                        Text(
                            "Ensure TabExtend Host is running on your Windows PC on the same Wi-Fi, or connect via USB cable.",
                            color = Color(0xFF94A3B8),
                            fontSize = 13.sp
                        )
                    }
                }
            } else {
                LazyColumn(verticalArrangement = Arrangement.spacedBy(10.dp)) {
                    items(hosts, key = { it.hostId }) { host ->
                        HostCard(host = host, onConnect = { onConnectHost(host) })
                    }
                }
            }
        }
    }

    if (showManualIpDialog) {
        AlertDialog(
            onDismissRequest = { showManualIpDialog = false },
            title = { Text("Connect by IP Address") },
            text = {
                Column {
                    Text("Enter your Windows laptop's LAN IP (or 127.0.0.1 for ADB USB):")
                    Spacer(Modifier.height(8.dp))
                    OutlinedTextField(
                        value = manualIp,
                        onValueChange = { manualIp = it },
                        singleLine = true,
                        label = { Text("IP Address") }
                    )
                }
            },
            confirmButton = {
                Button(onClick = {
                    val trimmed = manualIp.trim()
                    showManualIpDialog = false
                    if (trimmed.isNotEmpty()) {
                        onConnectHost(
                            DiscoveredHost(
                                hostId = "manual-$trimmed",
                                hostName = trimmed,
                                address = trimmed,
                                controlPort = ProtocolConstants.CONTROL_TCP_PORT,
                                videoPort = ProtocolConstants.VIDEO_UDP_PORT,
                                tlsFingerprintSha256 = "",
                                virtualDisplayAvailable = true,
                                supportsHevc = true,
                                isUsb = trimmed == "127.0.0.1"
                            )
                        )
                    }
                }) {
                    Text("Connect")
                }
            },
            dismissButton = {
                TextButton(onClick = { showManualIpDialog = false }) {
                    Text("Cancel")
                }
            }
        )
    }
}

@Composable
private fun HostCard(host: DiscoveredHost, onConnect: () -> Unit) {
    Card(
        colors = CardDefaults.cardColors(containerColor = Color(0xFF1E293B)),
        modifier = Modifier.fillMaxWidth()
    ) {
        Row(
            modifier = Modifier
                .fillMaxWidth()
                .padding(16.dp),
            verticalAlignment = Alignment.CenterVertically,
            horizontalArrangement = Arrangement.SpaceBetween
        ) {
            Row(verticalAlignment = Alignment.CenterVertically) {
                Icon(
                    imageVector = if (host.isUsb) Icons.Default.Usb else Icons.Default.Wifi,
                    contentDescription = null,
                    tint = if (host.isUsb) Color(0xFF38BDF8) else Color(0xFF4ADE80),
                    modifier = Modifier.size(28.dp)
                )
                Spacer(Modifier.width(14.dp))
                Column {
                    Text(host.hostName, fontWeight = FontWeight.SemiBold, fontSize = 16.sp)
                    Text(
                        text = if (host.isUsb) "USB Cable • Low Latency" else "${host.address}:${host.controlPort} • Wi-Fi",
                        color = Color(0xFF94A3B8),
                        fontSize = 13.sp
                    )
                }
            }
            Button(onClick = onConnect) {
                Text("Extend Display")
            }
        }
    }
}

package com.tabextend.client.ui

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.FilterChip
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Slider
import androidx.compose.material3.Switch
import androidx.compose.material3.Text
import androidx.compose.material3.TopAppBar
import androidx.compose.material3.TopAppBarDefaults
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.tabextend.client.data.ClientSettings
import com.tabextend.client.data.ConnectionPreference
import com.tabextend.client.data.ResolutionPreset
import com.tabextend.client.data.TouchInputMode
import com.tabextend.client.protocol.VideoCodecType
import kotlin.math.roundToInt

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun SettingsScreen(
    settings: ClientSettings,
    onUpdate: ((ClientSettings) -> ClientSettings) -> Unit,
    onBack: () -> Unit
) {
    Scaffold(
        topBar = {
            TopAppBar(
                colors = TopAppBarDefaults.topAppBarColors(containerColor = Color(0xFF0F172A)),
                title = { Text("Display & Input Settings") },
                navigationIcon = {
                    IconButton(onClick = onBack) {
                        Icon(Icons.AutoMirrored.Filled.ArrowBack, contentDescription = "Back")
                    }
                }
            )
        }
    ) { padding ->
        Column(
            modifier = Modifier
                .fillMaxSize()
                .padding(padding)
                .verticalScroll(rememberScrollState())
                .padding(20.dp),
            verticalArrangement = Arrangement.spacedBy(14.dp)
        ) {
            SectionTitle("Resolution (Galaxy Tab S7+ 16:10)")
            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                ResolutionPreset.entries.forEach { preset ->
                    FilterChip(
                        selected = settings.resolution == preset,
                        onClick = { onUpdate { it.copy(resolution = preset) } },
                        label = { Text("${preset.width}×${preset.height}") }
                    )
                }
            }

            SectionTitle("Refresh Rate")
            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                listOf(30, 45, 60).forEach { fps ->
                    FilterChip(
                        selected = settings.targetFps == fps,
                        onClick = { onUpdate { it.copy(targetFps = fps) } },
                        label = { Text("$fps FPS") }
                    )
                }
            }

            SectionTitle("Video Codec & Bitrate")
            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                VideoCodecType.entries.forEach { codec ->
                    FilterChip(
                        selected = settings.codec == codec,
                        onClick = { onUpdate { it.copy(codec = codec) } },
                        label = { Text(codec.name) }
                    )
                }
            }
            Text("Target Bitrate: ${settings.bitrateMbps} Mbps", color = Color(0xFFCBD5E1))
            Slider(
                value = settings.bitrateMbps.toFloat(),
                onValueChange = { v -> onUpdate { it.copy(bitrateMbps = v.roundToInt()) } },
                valueRange = 4f..40f
            )
            SettingToggle("Adaptive Bitrate (ABR)", settings.adaptiveBitrate) { v ->
                onUpdate { it.copy(adaptiveBitrate = v) }
            }

            HorizontalDivider(color = Color(0xFF334155))
            SectionTitle("Connectivity")
            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                ConnectionPreference.entries.forEach { mode ->
                    FilterChip(
                        selected = settings.connectionPreference == mode,
                        onClick = { onUpdate { it.copy(connectionPreference = mode) } },
                        label = { Text(mode.name) }
                    )
                }
            }
            SettingToggle("Auto-Reconnect on Drop", settings.autoReconnect) { v ->
                onUpdate { it.copy(autoReconnect = v) }
            }

            HorizontalDivider(color = Color(0xFF334155))
            SectionTitle("Touchscreen & Samsung S Pen")
            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                TouchInputMode.entries.forEach { tm ->
                    FilterChip(
                        selected = settings.touchMode == tm,
                        onClick = { onUpdate { it.copy(touchMode = tm) } },
                        label = { Text(tm.label) }
                    )
                }
            }
            SettingToggle("S Pen Pressure Sensitivity", settings.sPenPressure) { v ->
                onUpdate { it.copy(sPenPressure = v) }
            }
            SettingToggle("S Pen Hover Cursor", settings.sPenHover) { v ->
                onUpdate { it.copy(sPenHover = v) }
            }
            Spacer(Modifier.height(16.dp))
        }
    }
}

@Composable
private fun SectionTitle(title: String) {
    Text(title, fontWeight = FontWeight.SemiBold, fontSize = 15.sp, color = Color(0xFF38BDF8))
}

@Composable
private fun SettingToggle(label: String, checked: Boolean, onCheckedChange: (Boolean) -> Unit) {
    Row(
        modifier = Modifier.fillMaxWidth(),
        horizontalArrangement = Arrangement.SpaceBetween,
        verticalAlignment = Alignment.CenterVertically
    ) {
        Text(label, fontSize = 15.sp)
        Switch(checked = checked, onCheckedChange = onCheckedChange)
    }
}

package com.tabextend.client.data

import android.content.Context
import androidx.datastore.preferences.core.booleanPreferencesKey
import androidx.datastore.preferences.core.edit
import androidx.datastore.preferences.core.intPreferencesKey
import androidx.datastore.preferences.core.stringPreferencesKey
import androidx.datastore.preferences.preferencesDataStore
import androidx.security.crypto.EncryptedSharedPreferences
import androidx.security.crypto.MasterKey
import com.tabextend.client.protocol.VideoCodecType
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.map
import java.util.UUID

private val Context.dataStore by preferencesDataStore(name = "tabextend_settings")

enum class ResolutionPreset(val label: String, val width: Int, val height: Int) {
    HD_1280_800("1280 × 800 (Fast)", 1280, 800),
    WUXGA_1920_1200("1920 × 1200 (Recommended)", 1920, 1200),
    WQXGA_2560_1600("2560 × 1600 (Sharp)", 2560, 1600),
    NATIVE_2800_1752("2800 × 1752 (Native Tab S7+)", 2800, 1752)
}

enum class ConnectionPreference(val label: String) {
    AUTO("Auto (USB if plugged, else Wi-Fi)"),
    WIFI("Wi-Fi LAN"),
    USB("USB Cable (No Internet)")
}

enum class TouchInputMode(val label: String) {
    MULTI_TOUCH("Windows Multi-Touch"),
    TOUCH_MOUSE("Touch Mouse (Tap = Click, 2-Finger Scroll)")
}

data class ClientSettings(
    val resolution: ResolutionPreset = ResolutionPreset.WUXGA_1920_1200,
    val targetFps: Int = 60,
    val codec: VideoCodecType = VideoCodecType.H264,
    val bitrateMbps: Int = 14,
    val adaptiveBitrate: Boolean = true,
    val connectionPreference: ConnectionPreference = ConnectionPreference.AUTO,
    val touchMode: TouchInputMode = TouchInputMode.TOUCH_MOUSE,
    val sPenPressure: Boolean = true,
    val sPenHover: Boolean = true,
    val autoReconnect: Boolean = true,
    val lastHostIp: String = ""
)

class SettingsRepository(private val context: Context) {
    private object Keys {
        val RESOLUTION = stringPreferencesKey("resolution")
        val FPS = intPreferencesKey("fps")
        val CODEC = stringPreferencesKey("codec")
        val BITRATE_MBPS = intPreferencesKey("bitrate_mbps")
        val ABR = booleanPreferencesKey("adaptive_bitrate")
        val CONN_PREF = stringPreferencesKey("connection_pref")
        val TOUCH_MODE = stringPreferencesKey("touch_mode")
        val SPEN_PRESSURE = booleanPreferencesKey("spen_pressure")
        val SPEN_HOVER = booleanPreferencesKey("spen_hover")
        val AUTO_RECONNECT = booleanPreferencesKey("auto_reconnect")
        val LAST_HOST_IP = stringPreferencesKey("last_host_ip")
    }

    private val securePrefs by lazy {
        val masterKey = MasterKey.Builder(context)
            .setKeyScheme(MasterKey.KeyScheme.AES256_GCM)
            .build()
        EncryptedSharedPreferences.create(
            context,
            "tabextend_trusted_hosts",
            masterKey,
            EncryptedSharedPreferences.PrefKeyEncryptionScheme.AES256_SIV,
            EncryptedSharedPreferences.PrefValueEncryptionScheme.AES256_GCM
        )
    }

    val settingsFlow: Flow<ClientSettings> = context.dataStore.data.map { prefs ->
        ClientSettings(
            resolution = prefs[Keys.RESOLUTION]?.let { runCatching { ResolutionPreset.valueOf(it) }.getOrNull() }
                ?: ResolutionPreset.WUXGA_1920_1200,
            targetFps = prefs[Keys.FPS] ?: 60,
            codec = prefs[Keys.CODEC]?.let { runCatching { VideoCodecType.valueOf(it) }.getOrNull() }
                ?: VideoCodecType.H264,
            bitrateMbps = prefs[Keys.BITRATE_MBPS] ?: 14,
            adaptiveBitrate = prefs[Keys.ABR] ?: true,
            connectionPreference = prefs[Keys.CONN_PREF]?.let { runCatching { ConnectionPreference.valueOf(it) }.getOrNull() }
                ?: ConnectionPreference.AUTO,
            touchMode = prefs[Keys.TOUCH_MODE]?.let { runCatching { TouchInputMode.valueOf(it) }.getOrNull() }
                ?: TouchInputMode.TOUCH_MOUSE,
            sPenPressure = prefs[Keys.SPEN_PRESSURE] ?: true,
            sPenHover = prefs[Keys.SPEN_HOVER] ?: true,
            autoReconnect = prefs[Keys.AUTO_RECONNECT] ?: true,
            lastHostIp = prefs[Keys.LAST_HOST_IP] ?: ""
        )
    }

    suspend fun update(transform: (ClientSettings) -> ClientSettings) {
        context.dataStore.edit { prefs ->
            val current = ClientSettings(
                resolution = prefs[Keys.RESOLUTION]?.let { runCatching { ResolutionPreset.valueOf(it) }.getOrNull() }
                    ?: ResolutionPreset.WUXGA_1920_1200,
                targetFps = prefs[Keys.FPS] ?: 60,
                codec = prefs[Keys.CODEC]?.let { runCatching { VideoCodecType.valueOf(it) }.getOrNull() }
                    ?: VideoCodecType.H264,
                bitrateMbps = prefs[Keys.BITRATE_MBPS] ?: 14,
                adaptiveBitrate = prefs[Keys.ABR] ?: true,
                connectionPreference = prefs[Keys.CONN_PREF]?.let { runCatching { ConnectionPreference.valueOf(it) }.getOrNull() }
                    ?: ConnectionPreference.AUTO,
                touchMode = prefs[Keys.TOUCH_MODE]?.let { runCatching { TouchInputMode.valueOf(it) }.getOrNull() }
                    ?: TouchInputMode.TOUCH_MOUSE,
                sPenPressure = prefs[Keys.SPEN_PRESSURE] ?: true,
                sPenHover = prefs[Keys.SPEN_HOVER] ?: true,
                autoReconnect = prefs[Keys.AUTO_RECONNECT] ?: true,
                lastHostIp = prefs[Keys.LAST_HOST_IP] ?: ""
            )
            val updated = transform(current)
            prefs[Keys.RESOLUTION] = updated.resolution.name
            prefs[Keys.FPS] = updated.targetFps
            prefs[Keys.CODEC] = updated.codec.name
            prefs[Keys.BITRATE_MBPS] = updated.bitrateMbps
            prefs[Keys.ABR] = updated.adaptiveBitrate
            prefs[Keys.CONN_PREF] = updated.connectionPreference.name
            prefs[Keys.TOUCH_MODE] = updated.touchMode.name
            prefs[Keys.SPEN_PRESSURE] = updated.sPenPressure
            prefs[Keys.SPEN_HOVER] = updated.sPenHover
            prefs[Keys.AUTO_RECONNECT] = updated.autoReconnect
            prefs[Keys.LAST_HOST_IP] = updated.lastHostIp
        }
    }

    fun getOrCreateDeviceId(): String {
        val existing = securePrefs.getString("local_device_id", null)
        if (!existing.isNullOrBlank()) return existing
        val created = "tab-" + UUID.randomUUID().toString()
        securePrefs.edit().putString("local_device_id", created).apply()
        return created
    }

    fun getHostAuthToken(hostId: String): String? =
        securePrefs.getString("token_$hostId", null)

    fun saveHostTrust(hostId: String, authToken: String, tlsFingerprint: String) {
        securePrefs.edit()
            .putString("token_$hostId", authToken)
            .putString("fp_$hostId", tlsFingerprint)
            .apply()
    }

    fun getPinnedFingerprint(hostId: String): String? =
        securePrefs.getString("fp_$hostId", null)
}

package com.tabextend.client

import android.app.Application
import com.tabextend.client.data.SettingsRepository

class TabExtendApp : Application() {
    lateinit var settingsRepository: SettingsRepository
        private set

    override fun onCreate() {
        super.onCreate()
        settingsRepository = SettingsRepository(this)
    }
}

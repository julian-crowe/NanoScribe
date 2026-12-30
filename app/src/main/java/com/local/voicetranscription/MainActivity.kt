package com.local.voicetranscription

import android.Manifest
import android.accessibilityservice.AccessibilityServiceInfo
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.provider.Settings
import android.view.View
import android.view.accessibility.AccessibilityManager
import android.widget.AdapterView
import android.widget.ArrayAdapter
import android.widget.Spinner
import android.widget.TextView
import android.widget.Toast
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.app.AppCompatActivity
import androidx.core.content.ContextCompat
import com.google.android.material.button.MaterialButton
import com.local.voicetranscription.asr.LanguageOption
import com.local.voicetranscription.asr.ModelPackManager
import com.local.voicetranscription.asr.TinyAsrEngine
import com.local.voicetranscription.service.DictationAccessibilityService

class MainActivity : AppCompatActivity() {

    private lateinit var txtEngineStatus: TextView
    private lateinit var btnMicPermission: MaterialButton
    private lateinit var btnOverlayPermission: MaterialButton
    private lateinit var btnAccessibilityPermission: MaterialButton
    private lateinit var btnBatterySettings: MaterialButton
    private lateinit var spinnerLanguage: Spinner
    private lateinit var btnImportPack: MaterialButton
    private lateinit var btnRemovePack: MaterialButton
    private lateinit var txtDownloadModelsLink: TextView

    private lateinit var engine: TinyAsrEngine
    private var languageOptions: List<LanguageOption> = emptyList()
    private var updatingSpinner = false

    private val requestMicLauncher = registerForActivityResult(
        ActivityResultContracts.RequestMultiplePermissions()
    ) {
        refreshPermissionUi()
    }

    private val importPackLauncher = registerForActivityResult(
        ActivityResultContracts.OpenDocument()
    ) { uri ->
        if (uri == null) return@registerForActivityResult
        btnImportPack.isEnabled = false
        txtEngineStatus.text = "Importing & validating language pack…"
        engine.importPackAsync(uri) { ok, message ->
            btnImportPack.isEnabled = true
            Toast.makeText(this, message, Toast.LENGTH_LONG).show()
            refreshLanguageUi()
            updateStatusText(ok)
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_main)

        engine = TinyAsrEngine.getInstance(applicationContext)

        txtEngineStatus = findViewById(R.id.txtEngineStatus)
        btnMicPermission = findViewById(R.id.btnMicPermission)
        btnOverlayPermission = findViewById(R.id.btnOverlayPermission)
        btnAccessibilityPermission = findViewById(R.id.btnAccessibilityPermission)
        btnBatterySettings = findViewById(R.id.btnBatterySettings)
        spinnerLanguage = findViewById(R.id.spinnerLanguage)
        btnImportPack = findViewById(R.id.btnImportPack)
        btnRemovePack = findViewById(R.id.btnRemovePack)
        txtDownloadModelsLink = findViewById(R.id.txtDownloadModelsLink)

        btnMicPermission.setOnClickListener {
            val perms = mutableListOf(Manifest.permission.RECORD_AUDIO)
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU) {
                perms.add(Manifest.permission.POST_NOTIFICATIONS)
            }
            requestMicLauncher.launch(perms.toTypedArray())
        }

        btnOverlayPermission.setOnClickListener {
            val intent = Intent(
                Settings.ACTION_MANAGE_OVERLAY_PERMISSION,
                Uri.parse("package:$packageName")
            )
            startActivity(intent)
        }

        btnAccessibilityPermission.setOnClickListener {
            startActivity(Intent(Settings.ACTION_ACCESSIBILITY_SETTINGS))
        }

        btnBatterySettings.setOnClickListener {
            val intent = Intent(
                Settings.ACTION_APPLICATION_DETAILS_SETTINGS,
                Uri.parse("package:$packageName")
            )
            startActivity(intent)
        }

        btnImportPack.setOnClickListener {
            // System file picker works with zero INTERNET or storage permissions
            importPackLauncher.launch(arrayOf("*/*"))
        }

        btnRemovePack.setOnClickListener {
            val idx = spinnerLanguage.selectedItemPosition
            val opt = languageOptions.getOrNull(idx) ?: return@setOnClickListener
            if (opt.builtIn) return@setOnClickListener
            engine.removePackAsync(opt.packFileName) { removed ->
                if (removed) {
                    Toast.makeText(this, "Removed ${opt.packFileName}", Toast.LENGTH_SHORT).show()
                    refreshLanguageUi()
                    updateStatusText(true)
                }
            }
        }

        txtDownloadModelsLink.setOnClickListener {
            try {
                startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(ModelPackManager.MODELS_DOWNLOAD_URL)))
            } catch (_: Exception) {
                Toast.makeText(this, ModelPackManager.MODELS_DOWNLOAD_URL, Toast.LENGTH_LONG).show()
            }
        }

        spinnerLanguage.onItemSelectedListener = object : AdapterView.OnItemSelectedListener {
            override fun onItemSelected(parent: AdapterView<*>?, view: View?, position: Int, id: Long) {
                if (updatingSpinner) return
                val opt = languageOptions.getOrNull(position) ?: return
                btnRemovePack.visibility = if (opt.builtIn) View.GONE else View.VISIBLE
                val (curPack, curLang) = engine.packManager.getActiveSelection()
                if (curPack == opt.packFileName && curLang == opt.langCode) return

                txtEngineStatus.text = "Switching to ${opt.displayName()}…"
                engine.switchLanguageAsync(opt.packFileName, opt.langCode) { ok ->
                    updateStatusText(ok)
                }
            }

            override fun onNothingSelected(parent: AdapterView<*>?) {}
        }

        // Preload tinyasr model on launch so the first dictation is instant
        engine.warmUpAsync { ok ->
            refreshLanguageUi()
            updateStatusText(ok)
        }
    }

    override fun onResume() {
        super.onResume()
        refreshPermissionUi()
    }

    private fun updateStatusText(ok: Boolean) {
        val (_, lang) = engine.packManager.getActiveSelection()
        txtEngineStatus.text = if (ok) {
            "Android Speech To Text based on TinyASR • Ready ($lang)"
        } else {
            "Android Speech To Text based on TinyASR • Failed to load"
        }
    }

    private fun refreshLanguageUi() {
        updatingSpinner = true
        languageOptions = engine.packManager.getLanguageOptions()
        val labels = languageOptions.map { it.displayName() }
        val adapter = ArrayAdapter(this, android.R.layout.simple_spinner_item, labels).apply {
            setDropDownViewResource(android.R.layout.simple_spinner_dropdown_item)
        }
        spinnerLanguage.adapter = adapter

        val (activePack, activeLang) = engine.packManager.getActiveSelection()
        val selectedIndex = languageOptions.indexOfFirst {
            it.packFileName == activePack && it.langCode.equals(activeLang, ignoreCase = true)
        }.coerceAtLeast(0)

        spinnerLanguage.setSelection(selectedIndex, false)
        val currentOpt = languageOptions.getOrNull(selectedIndex)
        btnRemovePack.visibility = if (currentOpt != null && !currentOpt.builtIn) View.VISIBLE else View.GONE
        updatingSpinner = false
    }

    private fun refreshPermissionUi() {
        val micOk = ContextCompat.checkSelfPermission(
            this,
            Manifest.permission.RECORD_AUDIO
        ) == PackageManager.PERMISSION_GRANTED
        btnMicPermission.text = if (micOk) "✓ 1. Microphone Allowed" else "1. Allow Microphone"

        val a11yOk = isAccessibilityServiceEnabled()
        btnAccessibilityPermission.text = if (a11yOk) "✓ 2. Accessibility Service Enabled" else "2. Enable Accessibility Service"

        // Only reveal the fallback "Appear on top" step if the device blocked TYPE_ACCESSIBILITY_OVERLAY
        val needsFallbackOverlay = getSharedPreferences(
            DictationAccessibilityService.PREFS,
            Context.MODE_PRIVATE
        ).getBoolean(DictationAccessibilityService.KEY_NEEDS_SYSTEM_OVERLAY, false)

        if (needsFallbackOverlay) {
            btnOverlayPermission.visibility = View.VISIBLE
            val overlayOk = Settings.canDrawOverlays(this)
            btnOverlayPermission.text = if (overlayOk) {
                "✓ Fallback: Appear on Top Enabled"
            } else {
                "Fallback: Enable Appear on Top"
            }
        } else {
            btnOverlayPermission.visibility = View.GONE
        }
    }

    private fun isAccessibilityServiceEnabled(): Boolean {
        val am = getSystemService(Context.ACCESSIBILITY_SERVICE) as AccessibilityManager
        val enabled = am.getEnabledAccessibilityServiceList(AccessibilityServiceInfo.FEEDBACK_ALL_MASK)
        val targetClass = DictationAccessibilityService::class.java.name
        return enabled.any {
            it.resolveInfo.serviceInfo.packageName == packageName &&
                it.resolveInfo.serviceInfo.name == targetClass
        }
    }
}

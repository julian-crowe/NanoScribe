package com.local.voicetranscription

import android.Manifest
import android.accessibilityservice.AccessibilityServiceInfo
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.graphics.Color
import android.graphics.Typeface
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.provider.Settings
import android.text.Editable
import android.text.SpannableStringBuilder
import android.text.Spanned
import android.text.TextWatcher
import android.text.style.ForegroundColorSpan
import android.text.style.StyleSpan
import android.view.Gravity
import android.view.View
import android.view.ViewGroup
import android.view.accessibility.AccessibilityManager
import android.widget.AdapterView
import android.widget.ArrayAdapter
import android.widget.EditText
import android.widget.FrameLayout
import android.widget.Spinner
import android.widget.TextView
import android.widget.Toast
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.app.AppCompatActivity
import androidx.core.content.ContextCompat
import androidx.core.view.ViewCompat
import androidx.core.view.WindowInsetsCompat
import com.google.android.material.button.MaterialButton
import com.google.android.material.materialswitch.MaterialSwitch
import com.local.voicetranscription.asr.LanguageOption
import com.local.voicetranscription.asr.ModelPackManager
import com.local.voicetranscription.asr.TinyAsrEngine
import com.local.voicetranscription.polish.SmartPolishEngine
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
    private lateinit var switchLivePreview: MaterialSwitch

    private lateinit var switchEnhancedIntelligence: MaterialSwitch
    private lateinit var containerEnhancedOptions: View
    private lateinit var txtPolishModelStatus: TextView
    private lateinit var btnImportGguf: MaterialButton
    private lateinit var btnRemoveGguf: MaterialButton
    private lateinit var txtDownloadGgufLink: TextView
    private lateinit var editPersonalDictionary: EditText

    private lateinit var engine: TinyAsrEngine
    private lateinit var polishEngine: SmartPolishEngine
    private val uiHandler = Handler(Looper.getMainLooper())
    private var activeFlashBanner: View? = null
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

    private val importGgufLauncher = registerForActivityResult(
        ActivityResultContracts.OpenDocument()
    ) { uri ->
        if (uri == null) return@registerForActivityResult
        btnImportGguf.isEnabled = false
        txtPolishModelStatus.text = "Importing & validating .gguf AI model…"
        polishEngine.importGgufAsync(uri) { _, message ->
            btnImportGguf.isEnabled = true
            Toast.makeText(this, message, Toast.LENGTH_LONG).show()
            refreshPolishUi()
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_main)

        val scrollView = findViewById<android.widget.ScrollView>(R.id.mainScrollView)
        ViewCompat.setOnApplyWindowInsetsListener(scrollView) { v, insets ->
            val bars = insets.getInsets(WindowInsetsCompat.Type.systemBars() or WindowInsetsCompat.Type.ime())
            v.setPadding(bars.left, bars.top, bars.right, bars.bottom)
            insets
        }
        ViewCompat.requestApplyInsets(scrollView)

        engine = TinyAsrEngine.getInstance(applicationContext)
        polishEngine = SmartPolishEngine.getInstance(applicationContext)

        txtEngineStatus = findViewById(R.id.txtEngineStatus)
        btnMicPermission = findViewById(R.id.btnMicPermission)
        btnOverlayPermission = findViewById(R.id.btnOverlayPermission)
        btnAccessibilityPermission = findViewById(R.id.btnAccessibilityPermission)
        btnBatterySettings = findViewById(R.id.btnBatterySettings)
        spinnerLanguage = findViewById(R.id.spinnerLanguage)
        btnImportPack = findViewById(R.id.btnImportPack)
        btnRemovePack = findViewById(R.id.btnRemovePack)
        txtDownloadModelsLink = findViewById(R.id.txtDownloadModelsLink)
        switchLivePreview = findViewById(R.id.switchLivePreview)

        val livePrefs = getSharedPreferences(DictationAccessibilityService.PREFS, Context.MODE_PRIVATE)
        switchLivePreview.isChecked = livePrefs.getBoolean(DictationAccessibilityService.KEY_LIVE_PREVIEW, true)
        switchLivePreview.setOnCheckedChangeListener { _, isChecked ->
            livePrefs.edit().putBoolean(DictationAccessibilityService.KEY_LIVE_PREVIEW, isChecked).apply()
        }

        switchEnhancedIntelligence = findViewById(R.id.switchEnhancedIntelligence)
        containerEnhancedOptions = findViewById(R.id.containerEnhancedOptions)
        txtPolishModelStatus = findViewById(R.id.txtPolishModelStatus)
        btnImportGguf = findViewById(R.id.btnImportGguf)
        btnRemoveGguf = findViewById(R.id.btnRemoveGguf)
        txtDownloadGgufLink = findViewById(R.id.txtDownloadGgufLink)
        editPersonalDictionary = findViewById(R.id.editPersonalDictionary)

        // Allow inner multi-line scrolling inside the sandbox test box without the outer ScrollView stealing touch events
        val testEditText = findViewById<EditText>(R.id.testEditText)
        testEditText.setOnTouchListener { v, event ->
            if (v.canScrollVertically(1) || v.canScrollVertically(-1)) {
                v.parent.requestDisallowInterceptTouchEvent(true)
                if (event.actionMasked == android.view.MotionEvent.ACTION_UP ||
                    event.actionMasked == android.view.MotionEvent.ACTION_CANCEL
                ) {
                    v.parent.requestDisallowInterceptTouchEvent(false)
                }
            }
            false
        }

        // Initialize Enhanced Intelligent Processing state (OFF by default) without flashing toast on launch
        val initialEnhanced = polishEngine.isEnabled
        switchEnhancedIntelligence.isChecked = initialEnhanced
        containerEnhancedOptions.visibility = if (initialEnhanced) View.VISIBLE else View.GONE
        editPersonalDictionary.setText(polishEngine.customDictionaryWords)
        refreshPolishUi()

        switchEnhancedIntelligence.setOnCheckedChangeListener { _, isChecked ->
            polishEngine.isEnabled = isChecked
            containerEnhancedOptions.visibility = if (isChecked) View.VISIBLE else View.GONE
            refreshPolishUi()
            showEnhancedIntelligenceFlash(isChecked)
        }

        btnImportGguf.setOnClickListener {
            importGgufLauncher.launch(arrayOf("*/*"))
        }

        btnRemoveGguf.setOnClickListener {
            btnRemoveGguf.isEnabled = false
            polishEngine.removeGgufAsync {
                btnRemoveGguf.isEnabled = true
                Toast.makeText(this, "Removed AI polish model", Toast.LENGTH_SHORT).show()
                refreshPolishUi()
            }
        }

        txtDownloadGgufLink.setOnClickListener {
            try {
                startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(SmartPolishEngine.GGUF_DOWNLOAD_URL)))
            } catch (_: Exception) {
                Toast.makeText(this, SmartPolishEngine.GGUF_DOWNLOAD_URL, Toast.LENGTH_LONG).show()
            }
        }

        editPersonalDictionary.addTextChangedListener(object : TextWatcher {
            override fun beforeTextChanged(s: CharSequence?, start: Int, count: Int, after: Int) {}
            override fun onTextChanged(s: CharSequence?, start: Int, before: Int, count: Int) {}
            override fun afterTextChanged(s: Editable?) {
                polishEngine.customDictionaryWords = s?.toString() ?: ""
            }
        })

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

    private fun refreshPolishUi() {
        val ggufName = polishEngine.getImportedGgufFileName()
        if (ggufName != null) {
            val file = java.io.File(polishEngine.polishDir, ggufName)
            val sizeMb = file.length() / (1024L * 1024L)
            val header = "Enhanced AI Plus "
            val detail = "(Active • $ggufName • ${sizeMb} MB)"
            val span = SpannableStringBuilder(header + detail).apply {
                val plusStart = header.indexOf("Plus")
                setSpan(StyleSpan(Typeface.BOLD), 0, header.length, Spanned.SPAN_EXCLUSIVE_EXCLUSIVE)
                setSpan(
                    ForegroundColorSpan(Color.parseColor("#1EE3FF")),
                    plusStart,
                    plusStart + 4,
                    Spanned.SPAN_EXCLUSIVE_EXCLUSIVE
                )
                setSpan(
                    ForegroundColorSpan(Color.parseColor("#9FB4C4")),
                    header.length,
                    header.length + detail.length,
                    Spanned.SPAN_EXCLUSIVE_EXCLUSIVE
                )
            }
            txtPolishModelStatus.text = span
            btnImportGguf.isEnabled = false
            btnImportGguf.backgroundTintList = android.content.res.ColorStateList.valueOf(Color.parseColor("#2A3544"))
            btnImportGguf.setTextColor(Color.parseColor("#7A8C9E"))
            btnRemoveGguf.visibility = View.VISIBLE
        } else {
            val header = "Enhanced AI Plus "
            val detail = "(Inactive)"
            val span = SpannableStringBuilder(header + detail).apply {
                setSpan(StyleSpan(Typeface.BOLD), 0, header.length, Spanned.SPAN_EXCLUSIVE_EXCLUSIVE)
                setSpan(
                    ForegroundColorSpan(Color.parseColor("#9FB4C4")),
                    header.length,
                    header.length + detail.length,
                    Spanned.SPAN_EXCLUSIVE_EXCLUSIVE
                )
            }
            txtPolishModelStatus.text = span
            btnImportGguf.isEnabled = true
            btnImportGguf.backgroundTintList = android.content.res.ColorStateList.valueOf(Color.parseColor("#0097B8"))
            btnImportGguf.setTextColor(Color.parseColor("#FFFFFF"))
            btnRemoveGguf.visibility = View.GONE
        }
    }

    /**
     * Displays a crisp 1.8-second floating toast pill at the bottom of the screen with
     * guaranteed bold "ON" / "OFF" styling across all Android 13–15 / Samsung One UI devices.
     */
    private fun showEnhancedIntelligenceFlash(enabled: Boolean) {
        val root = findViewById<FrameLayout>(android.R.id.content) ?: return
        activeFlashBanner?.let {
            uiHandler.removeCallbacksAndMessages(it)
            root.removeView(it)
            activeFlashBanner = null
        }

        val density = resources.displayMetrics.density
        val prefix = "Enhanced Intelligence "
        val stateWord = if (enabled) "ON" else "OFF"
        val span = SpannableStringBuilder(prefix + stateWord).apply {
            setSpan(
                StyleSpan(Typeface.BOLD),
                prefix.length,
                prefix.length + stateWord.length,
                Spanned.SPAN_EXCLUSIVE_EXCLUSIVE
            )
            setSpan(
                ForegroundColorSpan(Color.parseColor(if (enabled) "#1EE3FF" else "#9FB4C4")),
                prefix.length,
                prefix.length + stateWord.length,
                Spanned.SPAN_EXCLUSIVE_EXCLUSIVE
            )
        }

        val pill = TextView(this).apply {
            text = span
            setTextColor(Color.parseColor("#EFF6FA"))
            textSize = 14.5f
            setBackgroundResource(R.drawable.bg_toast_pill)
            setPadding(
                (20 * density).toInt(),
                (11 * density).toInt(),
                (20 * density).toInt(),
                (11 * density).toInt()
            )
            elevation = 12f * density
            alpha = 0f
        }

        val lp = FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.WRAP_CONTENT,
            ViewGroup.LayoutParams.WRAP_CONTENT
        ).apply {
            gravity = Gravity.BOTTOM or Gravity.CENTER_HORIZONTAL
            bottomMargin = (44 * density).toInt()
        }

        root.addView(pill, lp)
        activeFlashBanner = pill
        pill.animate().alpha(1f).setDuration(150L).start()

        uiHandler.postAtTime({
            pill.animate().alpha(0f).setDuration(240L).withEndAction {
                root.removeView(pill)
                if (activeFlashBanner === pill) {
                    activeFlashBanner = null
                }
            }.start()
        }, pill, android.os.SystemClock.uptimeMillis() + 1700L)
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

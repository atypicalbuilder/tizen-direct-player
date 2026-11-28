package org.dudi.direct.check

import android.Manifest
import android.app.Activity
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Intent
import android.content.pm.PackageManager
import android.graphics.Color
import android.graphics.Typeface
import android.os.Bundle
import android.speech.RecognitionListener
import android.speech.RecognizerIntent
import android.speech.SpeechRecognizer
import android.text.InputType
import android.view.Gravity
import android.widget.Button
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.ScrollView
import android.widget.TextView
import android.widget.Toast
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.launch

/**
 * Phase-0 check for the phone companion: what this phone offers (Gemini Nano version and features, offline speech,
 * AppFunctions) and whether it can find, wake and open the TV app. Results can be copied or shared.
 */
class MainActivity : Activity() {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main)
    private val report = StringBuilder()
    private lateinit var output: TextView
    private lateinit var host: EditText
    private lateinit var mac: EditText
    private lateinit var appId: EditText
    private var recognizer: SpeechRecognizer? = null

    private val ink = Color.parseColor("#0B0E14")
    private val panel = Color.parseColor("#1E2530")
    private val amber = Color.parseColor("#FFB23E")

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        val prefs = getSharedPreferences("tv", MODE_PRIVATE)
        val column = LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(dp(16), dp(32), dp(16), dp(32))
            setBackgroundColor(ink)
        }
        column.addView(TextView(this).apply {
            text = "Direct · phone check"
            textSize = 24f
            setTypeface(typeface, Typeface.BOLD)
            setTextColor(Color.WHITE)
        })
        column.addView(TextView(this).apply {
            text = "Checks what this phone offers for the phone companion. Run all, then Copy or Share the report."
            setTextColor(Color.parseColor("#A9B1BD"))
            setPadding(0, dp(4), 0, dp(12))
        })
        host = field(column, "TV address", prefs.getString("host", null) ?: BuildConfig.TV_HOST)
        mac = field(column, "TV MAC (for wake)", prefs.getString("mac", null) ?: BuildConfig.TV_MAC)
        appId = field(column, "TV app ID", prefs.getString("appId", null) ?: BuildConfig.TV_APP_ID)

        button(column, "Run all checks", primary = true) { runAll() }
        button(column, "Download Gemini Nano (if offered)") { run("Download") { Checks.downloadNano { log(it) } } }
        button(column, "Ask Nano a question") { run("Ask Nano") { Checks.askNano().forEach(::log) } }
        button(column, "Test function calling (Nano 4)") { run("Function calling") { Checks.functionCalling().forEach(::log) } }
        button(column, "Speak a request (offline speech test)") { listen() }
        button(column, "Find the TV") { run("TV search") { Checks.findTvs().forEach(::log) } }
        button(column, "TV info") { save(); run("TV info") { Checks.tvInfo(host.text.toString().trim()).forEach(::log) } }
        button(column, "Wake the TV") {
            save(); run("Wake") { Checks.wakeTv(host.text.toString().trim(), mac.text.toString().trim()) { log(it) } }
        }
        button(column, "Open Direct on the TV") {
            save(); run("Open app") { Checks.openApp(host.text.toString().trim(), appId.text.toString().trim()).forEach(::log) }
        }
        val row = LinearLayout(this).apply { orientation = LinearLayout.HORIZONTAL }
        button(row, "Copy report", weight = 1f) { copy() }
        button(row, "Share report", weight = 1f) { share() }
        column.addView(row)

        output = TextView(this).apply {
            typeface = Typeface.MONOSPACE
            textSize = 12f
            setTextColor(Color.WHITE)
            setBackgroundColor(panel)
            setPadding(dp(12), dp(12), dp(12), dp(12))
            setTextIsSelectable(true)
        }
        column.addView(output, LinearLayout.LayoutParams(-1, -2).apply { topMargin = dp(12) })
        setContentView(ScrollView(this).apply { setBackgroundColor(ink); addView(column) })
    }

    override fun onDestroy() {
        recognizer?.destroy()
        scope.cancel()
        super.onDestroy()
    }

    /** One section after another, so the report reads in order. */
    private fun runAll() {
        save()
        report.clear()
        output.text = ""
        scope.launch {
            section("Device") { Checks.device(this@MainActivity).forEach(::log) }
            section("Gemini Nano") { Checks.nano().forEach(::log) }
            section("Function calling") { Checks.functionCalling().forEach(::log) }
            section("Speech") { Checks.speech(this@MainActivity).forEach(::log) }
            section("AppFunctions") { Checks.appFunctions(this@MainActivity).forEach(::log) }
            section("TV") {
                Checks.findTvs().forEach(::log)
                Checks.tvInfo(host.text.toString().trim()).forEach(::log)
            }
            log("— Done —")
        }
    }

    private fun run(name: String, block: suspend () -> Unit) {
        scope.launch { section(name, block) }
    }

    private suspend fun section(name: String, block: suspend () -> Unit) {
        log("— $name —")
        try {
            block()
        } catch (e: Throwable) {
            log("$name failed: ${e.javaClass.simpleName}: ${e.message}")
        }
    }

    private fun log(line: String) {
        runOnUiThread {
            report.append(line).append('\n')
            output.text = report
        }
    }

    // ---- Speech test: one request through the on-device recognizer ----

    private fun listen() {
        if (checkSelfPermission(Manifest.permission.RECORD_AUDIO) != PackageManager.PERMISSION_GRANTED) {
            requestPermissions(arrayOf(Manifest.permission.RECORD_AUDIO), 1)
            return
        }
        log("— Speech test —")
        recognizer?.destroy()
        val onDevice = SpeechRecognizer.isOnDeviceRecognitionAvailable(this)
        val r = if (onDevice) SpeechRecognizer.createOnDeviceSpeechRecognizer(this) else SpeechRecognizer.createSpeechRecognizer(this)
        recognizer = r
        log(if (onDevice) "Using the on-device recognizer. Say e.g. \"resume Invincible\"." else "On-device recognizer missing; using the standard one.")
        var endedAt = 0L
        r.setRecognitionListener(object : RecognitionListener {
            override fun onReadyForSpeech(params: Bundle?) = log("Listening…")
            override fun onBeginningOfSpeech() {}
            override fun onRmsChanged(rmsdB: Float) {}
            override fun onBufferReceived(buffer: ByteArray?) {}
            override fun onEndOfSpeech() { endedAt = System.currentTimeMillis() }
            override fun onError(error: Int) = log("Speech error $error")
            override fun onPartialResults(partialResults: Bundle?) {}
            override fun onEvent(eventType: Int, params: Bundle?) {}
            override fun onResults(results: Bundle?) {
                val heard = results?.getStringArrayList(SpeechRecognizer.RESULTS_RECOGNITION).orEmpty()
                val ms = if (endedAt > 0) System.currentTimeMillis() - endedAt else -1
                log("Heard: ${heard.take(3).joinToString(" | ") { "\"$it\"" }} ($ms ms after you stopped)")
            }
        })
        r.startListening(Intent(RecognizerIntent.ACTION_RECOGNIZE_SPEECH)
            .putExtra(RecognizerIntent.EXTRA_LANGUAGE_MODEL, RecognizerIntent.LANGUAGE_MODEL_FREE_FORM)
            .putExtra(RecognizerIntent.EXTRA_LANGUAGE, "en-US")
            .putExtra(RecognizerIntent.EXTRA_MAX_RESULTS, 3))
    }

    override fun onRequestPermissionsResult(requestCode: Int, permissions: Array<out String>, grantResults: IntArray) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults)
        if (grantResults.firstOrNull() == PackageManager.PERMISSION_GRANTED) listen() else log("Microphone permission denied")
    }

    // ---- UI helpers ----

    private fun save() {
        getSharedPreferences("tv", MODE_PRIVATE).edit()
            .putString("host", host.text.toString().trim())
            .putString("mac", mac.text.toString().trim())
            .putString("appId", appId.text.toString().trim())
            .apply()
    }

    private fun copy() {
        (getSystemService(CLIPBOARD_SERVICE) as ClipboardManager).setPrimaryClip(ClipData.newPlainText("Direct check", report))
        Toast.makeText(this, "Report copied", Toast.LENGTH_SHORT).show()
    }

    private fun share() {
        startActivity(Intent.createChooser(Intent(Intent.ACTION_SEND).setType("text/plain")
            .putExtra(Intent.EXTRA_TEXT, report.toString()), "Share report"))
    }

    private fun field(parent: LinearLayout, hint: String, value: String): EditText {
        val view = EditText(this).apply {
            this.hint = hint
            setText(value)
            setTextColor(Color.WHITE)
            setHintTextColor(Color.parseColor("#7E8794"))
            inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS
            isSingleLine = true
        }
        parent.addView(TextView(this).apply { text = hint; setTextColor(Color.parseColor("#A9B1BD")); textSize = 12f })
        parent.addView(view)
        return view
    }

    private fun button(parent: LinearLayout, label: String, primary: Boolean = false, weight: Float = 0f, onClick: () -> Unit) {
        val view = Button(this).apply {
            text = label
            isAllCaps = false
            gravity = Gravity.CENTER
            setTextColor(if (primary) ink else Color.WHITE)
            setBackgroundColor(if (primary) amber else panel)
            setOnClickListener { onClick() }
        }
        val params = if (weight > 0) LinearLayout.LayoutParams(0, -2, weight).apply { marginEnd = dp(8) }
        else LinearLayout.LayoutParams(-1, -2)
        params.topMargin = dp(8)
        parent.addView(view, params)
    }

    private fun dp(value: Int) = (value * resources.displayMetrics.density).toInt()
}

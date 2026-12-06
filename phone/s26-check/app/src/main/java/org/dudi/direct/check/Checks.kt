package org.dudi.direct.check

import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.os.Build
import android.speech.RecognitionSupport
import android.speech.RecognitionSupportCallback
import android.speech.RecognizerIntent
import android.speech.SpeechRecognizer
import androidx.appfunctions.AppFunctionManager
import com.google.mlkit.genai.common.DownloadStatus
import com.google.mlkit.genai.common.FeatureStatus
import com.google.mlkit.genai.prompt.Feature
import com.google.mlkit.genai.prompt.Generation
import com.google.mlkit.genai.prompt.GenerativeModel
import com.google.mlkit.genai.prompt.ModelPreference
import com.google.mlkit.genai.prompt.ModelReleaseStage
import com.google.mlkit.genai.prompt.SystemInstruction
import com.google.mlkit.genai.prompt.TextPart
import com.google.mlkit.genai.prompt.generateContentRequest
import com.google.mlkit.genai.prompt.generationConfig
import com.google.mlkit.genai.prompt.modelConfig
import com.google.mlkit.genai.schema.tools.FunctionDeclaration
import com.google.mlkit.genai.schema.tools.FunctionSchema
import com.google.mlkit.genai.schema.tools.FunctionType
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.suspendCancellableCoroutine
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeoutOrNull
import org.json.JSONObject
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.HttpURLConnection
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.URL
import java.util.concurrent.Executors
import kotlin.coroutines.resume

/** The checks, each returning report lines. Every failure is reported, never thrown. */
object Checks {

    // ---- Device and system apps ----

    fun device(context: Context): List<String> {
        val oneUi = runCatching { Build.VERSION::class.java.getField("SEM_PLATFORM_INT").getInt(null) }.getOrNull()
        val lines = mutableListOf(
            "Phone: ${Build.MANUFACTURER} ${Build.MODEL} (${Build.DEVICE})",
            "Android: ${Build.VERSION.RELEASE} (API ${Build.VERSION.SDK_INT}), security patch ${Build.VERSION.SECURITY_PATCH}",
            "One UI platform code: ${oneUi ?: "not reported"}",
        )
        for ((name, pkg) in listOf(
            "AICore (runs Gemini Nano)" to "com.google.android.aicore",
            "Gemini app" to "com.google.android.apps.bard",
            "Google app" to "com.google.android.googlequicksearchbox",
            "Android System Intelligence" to "com.google.android.as",
        )) {
            lines += "$name: " + try {
                val info = context.packageManager.getPackageInfo(pkg, 0)
                "installed, version ${info.versionName}"
            } catch (_: PackageManager.NameNotFoundException) {
                "not installed"
            }
        }
        return lines
    }

    // ---- Gemini Nano (ML Kit GenAI Prompt API) ----

    private fun client(stage: Int?, preference: Int?): GenerativeModel =
        if (stage == null) Generation.getClient()
        else Generation.getClient(generationConfig {
            modelConfig = modelConfig {
                releaseStage = stage
                if (preference != null) this.preference = preference
            }
        })

    private val configs = listOf(
        Triple("default", null as Int?, null as Int?),
        Triple("stable + fast", ModelReleaseStage.STABLE, ModelPreference.FAST),
        Triple("stable + full", ModelReleaseStage.STABLE, ModelPreference.FULL),
        Triple("preview + fast (Nano 4 Fast)", ModelReleaseStage.PREVIEW, ModelPreference.FAST),
        Triple("preview + full", ModelReleaseStage.PREVIEW, ModelPreference.FULL),
    )

    private fun statusName(status: Int) = when (status) {
        FeatureStatus.UNAVAILABLE -> "UNAVAILABLE"
        FeatureStatus.DOWNLOADABLE -> "DOWNLOADABLE (model not on the phone yet)"
        FeatureStatus.DOWNLOADING -> "DOWNLOADING"
        FeatureStatus.AVAILABLE -> "AVAILABLE"
        else -> "status $status"
    }

    private fun featureName(feature: Int) = when (feature) {
        Feature.SYSTEM_PROMPT -> "system prompt"
        Feature.THINKING_MODE -> "thinking mode"
        Feature.PREFIX_CACHING -> "prefix caching"
        Feature.STRUCTURED_OUTPUT -> "structured output"
        Feature.FUNCTION_CALLING -> "FUNCTION CALLING"
        else -> "feature $feature"
    }

    suspend fun nano(): List<String> {
        val lines = mutableListOf<String>()
        for ((label, stage, preference) in configs) {
            lines += "Nano [$label]:"
            val model = try {
                client(stage, preference)
            } catch (e: Throwable) {
                lines += "  client: ${e.describe()}"
                continue
            }
            try {
                val status = model.checkStatus()
                lines += "  status: ${statusName(status)}"
                if (status != FeatureStatus.UNAVAILABLE) {
                    lines += "  base model: " + runCatching { model.getBaseModelName() }.fold({ it }, { it.describe() })
                    lines += "  features: " + runCatching { model.getAvailableFeatures() }
                        .fold({ list -> if (list.isEmpty()) "none" else list.joinToString { featureName(it) } }, { it.describe() })
                    lines += "  token limit: " + runCatching { model.getTokenLimit().toString() }.getOrElse { it.describe() }
                }
            } catch (e: Throwable) {
                lines += "  ${e.describe()}"
            } finally {
                runCatching { model.close() }
            }
        }
        return lines
    }

    /** Downloads the default and the preview-fast models if the phone offers them. */
    suspend fun downloadNano(progress: (String) -> Unit) {
        for ((label, stage, preference) in listOf(configs[0], configs[3])) {
            val model = runCatching { client(stage, preference) }.getOrElse { progress("$label: ${it.describe()}"); continue }
            try {
                if (model.checkStatus() != FeatureStatus.DOWNLOADABLE) {
                    progress("$label: ${statusName(model.checkStatus())}, nothing to download")
                    continue
                }
                model.download().collect { status ->
                    when (status) {
                        is DownloadStatus.DownloadStarted -> progress("$label: download started")
                        is DownloadStatus.DownloadProgress -> progress("$label: ${status.totalBytesDownloaded / (1024 * 1024)} MB")
                        is DownloadStatus.DownloadCompleted -> progress("$label: download complete")
                        is DownloadStatus.DownloadFailed -> progress("$label: download failed: ${status.e.describe()}")
                    }
                }
            } catch (e: Throwable) {
                progress("$label: ${e.describe()}")
            } finally {
                runCatching { model.close() }
            }
        }
    }

    /** A one-line prompt, timed, on the default model. */
    suspend fun askNano(): List<String> {
        val model = runCatching { client(null, null) }.getOrElse { return listOf("Ask Nano: ${it.describe()}") }
        return try {
            val start = System.nanoTime()
            val response = model.generateContent(
                "A viewer said: \"resume invincible\". Answer with only the TV show title they mean, spelled correctly."
            )
            val ms = (System.nanoTime() - start) / 1_000_000
            listOf("Ask Nano (default model): \"${response.candidates.firstOrNull()?.text?.trim()}\" in $ms ms")
        } catch (e: Throwable) {
            listOf("Ask Nano: ${e.describe()}")
        } finally {
            runCatching { model.close() }
        }
    }

    private val tools = listOf(
        FunctionDeclaration(
            name = "play_episode",
            description = "Plays an episode of a TV show on the living-room TV.",
            parameters = FunctionSchema(
                type = FunctionType.OBJECT,
                properties = mapOf(
                    "title" to FunctionSchema(type = FunctionType.STRING, description = "The show's title"),
                    "season" to FunctionSchema(type = FunctionType.INTEGER, description = "Season number"),
                    "episode" to FunctionSchema(type = FunctionType.INTEGER, description = "Episode number"),
                ),
                required = listOf("title"),
            ),
        ),
        FunctionDeclaration(
            name = "resume",
            description = "Resumes a show where the viewer stopped, or the last show watched when no title is given.",
            parameters = FunctionSchema(
                type = FunctionType.OBJECT,
                properties = mapOf("title" to FunctionSchema(type = FunctionType.STRING, description = "The show's title")),
                required = emptyList(),
            ),
        ),
    )

    /** Real function calling (needs Gemini Nano 4), on each config whose features list it. */
    suspend fun functionCalling(): List<String> {
        val lines = mutableListOf<String>()
        for ((label, stage, preference) in configs) {
            val model = runCatching { client(stage, preference) }.getOrNull() ?: continue
            try {
                if (model.checkStatus() != FeatureStatus.AVAILABLE) continue
                val features = runCatching { model.getAvailableFeatures() }.getOrDefault(emptyList())
                if (Feature.FUNCTION_CALLING !in features) {
                    lines += "Function calling [$label]: not offered"
                    continue
                }
                for (said in listOf("play invinsible season 3 episode 4", "resume watching")) {
                    val request = generateContentRequest(
                        SystemInstruction("You control a TV app. Call exactly one tool for the viewer's request."),
                        TextPart(said),
                    ) {
                        setTools(tools)
                        temperature = 0f
                    }
                    val start = System.nanoTime()
                    val response = model.generateContent(request)
                    val ms = (System.nanoTime() - start) / 1_000_000
                    val calls = response.candidates.firstOrNull()?.functionCalls.orEmpty()
                    lines += "Function calling [$label] \"$said\": " +
                        (if (calls.isEmpty()) "no call (text: ${response.candidates.firstOrNull()?.text})"
                        else calls.joinToString { "${it.name}(${it.arguments})" }) + " in $ms ms"
                }
            } catch (e: Throwable) {
                lines += "Function calling [$label]: ${e.describe()}"
            } finally {
                runCatching { model.close() }
            }
        }
        if (lines.isEmpty()) lines += "Function calling: no available model offers it"
        return lines
    }

    // ---- Speech ----

    suspend fun speech(context: Context): List<String> {
        val lines = mutableListOf(
            "Speech recognition available: ${SpeechRecognizer.isRecognitionAvailable(context)}",
            "On-device recognition available: ${SpeechRecognizer.isOnDeviceRecognitionAvailable(context)}",
        )
        if (Build.VERSION.SDK_INT < 33) return lines
        for (language in listOf("en-US", "he-IL")) {
            lines += "On-device support for $language: " + withContext(Dispatchers.Main) {
                withTimeoutOrNull(5000) { recognitionSupport(context, language) } ?: "no answer in 5 s"
            }
        }
        return lines
    }

    private suspend fun recognitionSupport(context: Context, language: String): String =
        suspendCancellableCoroutine { done ->
            val recognizer = try {
                SpeechRecognizer.createOnDeviceSpeechRecognizer(context)
            } catch (e: Throwable) {
                done.resume(e.describe()); return@suspendCancellableCoroutine
            }
            val intent = Intent(RecognizerIntent.ACTION_RECOGNIZE_SPEECH)
                .putExtra(RecognizerIntent.EXTRA_LANGUAGE_MODEL, RecognizerIntent.LANGUAGE_MODEL_FREE_FORM)
                .putExtra(RecognizerIntent.EXTRA_LANGUAGE, language)
            recognizer.checkRecognitionSupport(intent, Executors.newSingleThreadExecutor(), object : RecognitionSupportCallback {
                override fun onSupportResult(support: RecognitionSupport) {
                    val installed = language in support.installedOnDeviceLanguages
                    val pending = language in support.pendingOnDeviceLanguages
                    val supported = language in support.supportedOnDeviceLanguages
                    done.resume(when {
                        installed -> "installed (works offline)"
                        pending -> "downloading"
                        supported -> "supported, not downloaded yet"
                        language in support.onlineLanguages -> "online only"
                        else -> "not supported"
                    })
                    recognizer.destroy()
                }

                override fun onError(error: Int) {
                    done.resume("error $error")
                    recognizer.destroy()
                }
            })
        }

    // ---- AppFunctions ----

    fun appFunctions(context: Context): List<String> {
        val manager = runCatching { AppFunctionManager.getInstance(context) }.getOrNull()
        return listOf(
            "AppFunctions on this phone: " + if (manager != null) "supported" else "not supported",
            "To test from the Mac: adb shell cmd app_function list-app-functions --package ${context.packageName}",
        )
    }

    // ---- TV ----

    /** Finds Samsung TVs with an SSDP search (no address needed). */
    suspend fun findTvs(): List<String> = withContext(Dispatchers.IO) {
        val found = linkedSetOf<String>()
        try {
            DatagramSocket().use { socket ->
                socket.soTimeout = 800
                val search = ("M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 2\r\n" +
                    "ST: urn:samsung.com:device:RemoteControlReceiver:1\r\n\r\n").toByteArray()
                val target = InetSocketAddress("239.255.255.250", 1900)
                repeat(2) { socket.send(DatagramPacket(search, search.size, target)) }
                val buffer = ByteArray(2048)
                val until = System.currentTimeMillis() + 3000
                while (System.currentTimeMillis() < until) {
                    val packet = DatagramPacket(buffer, buffer.size)
                    try {
                        socket.receive(packet)
                        found += packet.address.hostAddress ?: continue
                    } catch (_: java.net.SocketTimeoutException) {
                    }
                }
            }
        } catch (e: Throwable) {
            return@withContext listOf("TV search: ${e.describe()}")
        }
        if (found.isEmpty()) listOf("TV search: no Samsung TV answered (it may be off)")
        else found.map { "Samsung TV answering at $it" }
    }

    /** Samsung's own API on port 8001: name, model, MAC, power state. */
    suspend fun tvInfo(host: String): List<String> = withContext(Dispatchers.IO) {
        if (host.isBlank()) return@withContext listOf("TV info: no TV address")
        try {
            val start = System.nanoTime()
            val body = http("GET", "http://$host:8001/api/v2/")
            val ms = (System.nanoTime() - start) / 1_000_000
            val device = JSONObject(body).optJSONObject("device")
            listOf(
                "TV at $host answered in $ms ms",
                "  name: ${device?.optString("name")}, model: ${device?.optString("modelName")}",
                "  MAC (Wi-Fi field): ${device?.optString("wifiMac")}, network: ${device?.optString("networkType")}",
                "  power state: ${device?.optString("PowerState").orEmpty().ifEmpty { "not reported" }}",
            )
        } catch (e: Throwable) {
            listOf("TV at $host: no answer (${e.describe()})")
        }
    }

    /** Wake-on-LAN, then waits for port 8001 and reports how long the TV took. */
    suspend fun wakeTv(host: String, mac: String, progress: (String) -> Unit) = withContext(Dispatchers.IO) {
        val bytes = mac.split(':', '-').mapNotNull { it.toIntOrNull(16)?.toByte() }
        if (bytes.size != 6) {
            progress("Wake: MAC address missing or malformed")
            return@withContext
        }
        val packet = ByteArray(6) { 0xFF.toByte() } + List(16) { bytes }.flatten()
        try {
            DatagramSocket().use { socket ->
                socket.broadcast = true
                for (port in listOf(9, 7)) {
                    socket.send(DatagramPacket(packet, packet.size, InetAddress.getByName("255.255.255.255"), port))
                    if (host.isNotBlank()) socket.send(DatagramPacket(packet, packet.size, InetAddress.getByName(host), port))
                }
            }
            progress("Wake: magic packet sent")
        } catch (e: Throwable) {
            progress("Wake: ${e.describe()}")
            return@withContext
        }
        if (host.isBlank()) return@withContext
        val start = System.currentTimeMillis()
        while (System.currentTimeMillis() - start < 60_000) {
            if (runCatching { http("GET", "http://$host:8001/api/v2/", timeoutMs = 1500) }.isSuccess) {
                progress("Wake: TV API up after ${(System.currentTimeMillis() - start) / 1000.0} s")
                return@withContext
            }
            Thread.sleep(1000)
        }
        progress("Wake: no TV API after 60 s")
    }

    /** Asks the TV to open an installed app by its Tizen app ID. */
    suspend fun openApp(host: String, appId: String): List<String> = withContext(Dispatchers.IO) {
        if (host.isBlank() || appId.isBlank()) return@withContext listOf("Open app: TV address or app ID missing")
        val results = mutableListOf<String>()
        for (method in listOf("POST", "PUT")) {
            try {
                val start = System.nanoTime()
                val body = http(method, "http://$host:8001/api/v2/applications/$appId")
                results += "Open app ($method): OK in ${(System.nanoTime() - start) / 1_000_000} ms ${body.take(120)}"
                break
            } catch (e: Throwable) {
                results += "Open app ($method): ${e.describe()}"
            }
        }
        results += try {
            "App state: " + http("GET", "http://$host:8001/api/v2/applications/$appId").take(200)
        } catch (e: Throwable) {
            "App state: ${e.describe()}"
        }
        results
    }

    private fun http(method: String, url: String, timeoutMs: Int = 4000): String {
        val connection = URL(url).openConnection() as HttpURLConnection
        connection.requestMethod = method
        connection.connectTimeout = timeoutMs
        connection.readTimeout = timeoutMs
        if (method == "POST" || method == "PUT") {
            connection.doOutput = true
            connection.outputStream.use { }
        }
        val code = connection.responseCode
        val stream = if (code in 200..299) connection.inputStream else connection.errorStream
        val text = stream?.bufferedReader()?.use { it.readText() }.orEmpty()
        connection.disconnect()
        if (code !in 200..299) throw IllegalStateException("HTTP $code ${text.take(120)}")
        return text
    }

    fun Throwable.describe(): String = "${javaClass.simpleName}: ${message ?: "(no message)"}"
}

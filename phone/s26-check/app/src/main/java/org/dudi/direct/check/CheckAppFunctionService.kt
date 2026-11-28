package org.dudi.direct.check

import android.os.Build
import androidx.annotation.RequiresApi
import androidx.appfunctions.AppFunctionDeclaration
import androidx.appfunctions.AppFunctionSerializable
import androidx.appfunctions.AppFunctionService
import androidx.appfunctions.AppFunctionServiceEntryPoint
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.launch

/**
 * AppFunctions, to check whether AI agents (and adb) can see and call this app, and to run the Gemini Nano checks in
 * the background without opening the app:
 *   adb shell cmd app_function list-app-functions --package org.dudi.direct.check
 *   adb shell cmd app_function execute-app-function --package org.dudi.direct.check \
 *       --function 'org.dudi.direct.check.BaseCheckAppFunctionService#ping' --parameters '{"params":{"message":"hi"}}'
 */
@RequiresApi(36)
@AppFunctionServiceEntryPoint(serviceName = "CheckAppFunctionService", appFunctionXmlFileName = "check_app_function_service")
abstract class BaseCheckAppFunctionService : AppFunctionService() {
    /**
     * Replies with the given message and the phone model, to confirm that an assistant can reach the Direct check app.
     *
     * @param params What to send back.
     * @return The reply.
     */
    @AppFunctionDeclaration(isDescribedByKDoc = true)
    suspend fun ping(params: PingParams): PingResult = PingResult("pong: ${params.message} (${Build.MODEL})")

    /**
     * Reports Gemini Nano's status, model and features on this phone, and the progress of a download started here.
     *
     * @return The report.
     */
    @AppFunctionDeclaration(isDescribedByKDoc = true)
    suspend fun nanoStatus(): CheckReport =
        CheckReport((Checks.nano() + "Download started here: ${NanoDownload.progress}").joinToString("\n"))

    /**
     * Starts downloading Gemini Nano if the phone offers it; returns at once. Follow it with nanoStatus.
     *
     * @return Whether a download was started.
     */
    @AppFunctionDeclaration(isDescribedByKDoc = true)
    suspend fun downloadNano(): CheckReport = CheckReport(NanoDownload.start())

    /**
     * Asks Gemini Nano a short question about a viewer's request and times the answer.
     *
     * @return The answer and how long it took.
     */
    @AppFunctionDeclaration(isDescribedByKDoc = true)
    suspend fun askNano(): CheckReport = CheckReport(Checks.askNano().joinToString("\n"))

    /**
     * Runs the function-calling test: two viewer requests against two TV tools, on each Nano model that offers it.
     *
     * @return The calls Nano made and how long each took.
     */
    @AppFunctionDeclaration(isDescribedByKDoc = true)
    suspend fun functionCallingTest(): CheckReport = CheckReport(Checks.functionCalling().joinToString("\n"))

    /**
     * Reads the TV's name, model, MAC and power state from Samsung's own API on the home network.
     *
     * @return The TV's details, or why it didn't answer.
     */
    @AppFunctionDeclaration(isDescribedByKDoc = true)
    suspend fun tvInfo(): CheckReport = CheckReport(Checks.tvInfo(BuildConfig.TV_HOST).joinToString("\n"))

    /**
     * Wakes the TV with Wake-on-LAN and reports how long its network took to come up.
     *
     * @return What happened, with timings.
     */
    @AppFunctionDeclaration(isDescribedByKDoc = true)
    suspend fun wakeTv(): CheckReport {
        val lines = mutableListOf<String>()
        Checks.wakeTv(BuildConfig.TV_HOST, BuildConfig.TV_MAC) { lines += it }
        return CheckReport(lines.joinToString("\n"))
    }

    /**
     * Asks the TV to open the Direct app and reports the TV's answer.
     *
     * @return What happened, with timings.
     */
    @AppFunctionDeclaration(isDescribedByKDoc = true)
    suspend fun openDirect(): CheckReport = CheckReport(Checks.openApp(BuildConfig.TV_HOST, BuildConfig.TV_APP_ID).joinToString("\n"))
}

/** A download that outlives the call that started it (it runs in the app's process). */
object NanoDownload {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
    @Volatile var progress: String = "none"
        private set
    @Volatile private var running = false

    fun start(): String {
        if (running) return "already downloading: $progress"
        running = true
        progress = "starting"
        scope.launch {
            try {
                Checks.downloadNano { progress = it }
            } finally {
                running = false
            }
        }
        return "download started"
    }
}

/**
 * A ping request.
 *
 * @property message Any short text; it comes back in the reply.
 */
@AppFunctionSerializable(isDescribedByKDoc = true)
data class PingParams(val message: String)

/**
 * A ping reply.
 *
 * @property reply The message sent back, with the phone model.
 */
@AppFunctionSerializable(isDescribedByKDoc = true)
data class PingResult(val reply: String)

/**
 * A check's report.
 *
 * @property text The report lines.
 */
@AppFunctionSerializable(isDescribedByKDoc = true)
data class CheckReport(val text: String)

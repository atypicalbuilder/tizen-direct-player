package org.dudi.direct.check

import android.os.Build
import androidx.annotation.RequiresApi
import androidx.appfunctions.AppFunctionDeclaration
import androidx.appfunctions.AppFunctionSerializable
import androidx.appfunctions.AppFunctionService
import androidx.appfunctions.AppFunctionServiceEntryPoint

/**
 * One AppFunction, to check whether AI agents (and adb) can see and call this app:
 *   adb shell cmd app_function list-app-functions --package org.dudi.direct.check
 *   adb shell cmd app_function execute-app-function --package org.dudi.direct.check \
 *       --function <id from the list> --parameters '{"params":{"message":"hi"}}'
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

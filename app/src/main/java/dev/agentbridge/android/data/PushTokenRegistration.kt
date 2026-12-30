package dev.agentbridge.android.data

import android.content.Context
import android.util.Log
import org.json.JSONException
import java.io.IOException
import java.security.GeneralSecurityException
import java.util.concurrent.Executors

object PushTokenRegistration {
    private const val PREFERENCES_NAME = "relay_settings"
    private const val RELAY_URL_KEY = "relay_url"
    private val executor = Executors.newSingleThreadExecutor()

    fun register(
        context: Context,
        pushToken: String,
        onRegistered: (() -> Unit)? = null,
        onFailure: ((String) -> Unit)? = null
    ) {
        val appContext = context.applicationContext
        val relayUrl = appContext.getSharedPreferences(PREFERENCES_NAME, Context.MODE_PRIVATE)
            .getString(RELAY_URL_KEY, null)
        if (relayUrl.isNullOrBlank()) {
            Log.i(TAG, "Push token is not registered because the device is not paired.")
            return
        }

        val accessToken = try {
            SecureTokenStore(appContext).read()
        } catch (exception: GeneralSecurityException) {
            reportFailure(
                "The saved relay session could not be opened for push registration.",
                exception,
                onFailure
            )
            return
        } catch (exception: IllegalArgumentException) {
            reportFailure(
                "The saved relay session is invalid for push registration.",
                exception,
                onFailure
            )
            return
        }
        if (accessToken.isNullOrBlank()) {
            Log.i(TAG, "Push token is not registered because the device is not paired.")
            return
        }

        executor.execute {
            try {
                CommunicatorApi(relayUrl, accessToken).registerPushToken(pushToken)
                onRegistered?.invoke()
            } catch (exception: IOException) {
                reportFailure(
                    exception.message ?: "Could not register the Android push token.",
                    exception,
                    onFailure
                )
            } catch (exception: JSONException) {
                reportFailure(
                    "The relay returned an invalid push-token registration response.",
                    exception,
                    onFailure
                )
            } catch (exception: IllegalArgumentException) {
                reportFailure(
                    exception.message ?: "The relay URL is invalid.",
                    exception,
                    onFailure
                )
            }
        }
    }

    private fun reportFailure(
        message: String,
        exception: Exception,
        onFailure: ((String) -> Unit)?
    ) {
        Log.e(TAG, message, exception)
        onFailure?.invoke(message)
    }

    private const val TAG = "PushTokenRegistration"
}
